#!/usr/bin/env -S dotnet fsi
#r "nuget: Pulumi, 3.88.0"
#r "../bin/Debug/net8.0/pulumi-satsdns.dll"

open System
open System.Collections.Immutable
open System.Net
open System.Net.Http
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Pulumi
open Pulumi.Experimental
open Pulumi.Experimental.Provider
open Pulumi.SatsDns

let ct = CancellationToken.None
let domain = "example.org"
let wanted = [| "a.ns.cloudflare.com"; "b.ns.cloudflare.com" |]
let mutable live = [| "ns1.somewhere.example"; "ns2.somewhere.example" |]
let mutable dnssec: string = null
let mutable writes = 0
let mutable withdrawals = 0
let mutable failWithdrawal = false

let handler =
    { new HttpMessageHandler() with
        override _.SendAsync(req, _) =
            task {
                if req.Headers.Authorization.ToString() <> "Bearer test-domain" then
                    failwith "Unexpected token"

                let path = "/v1/domains/" + domain

                match req.Method.Method, req.RequestUri.AbsolutePath with
                | "GET", p when p = path -> ()
                | "DELETE", p when p = path + "/dnssec" ->
                    withdrawals <- withdrawals + 1

                    if not failWithdrawal then
                        dnssec <- null
                | "PUT", p when p = path + "/nameservers" ->
                    if not (String.IsNullOrEmpty dnssec) then
                        failwith "Cannot change nameservers before DS withdrawal"

                    let! body = req.Content.ReadAsStringAsync()
                    use doc = JsonDocument.Parse body

                    live <-
                        [|
                            for ns in doc.RootElement.GetProperty("nameservers").EnumerateArray() -> ns.GetString()
                        |]

                    writes <- writes + 1
                | _ -> failwith "Unexpected request"

                let status =
                    JsonSerializer.Serialize
                        {|
                            nameservers = live
                            dnssec = {| state = dnssec |}
                        |}

                let statusCode =
                    if req.Method = HttpMethod.Delete && failWithdrawal then
                        HttpStatusCode.Conflict
                    else
                        HttpStatusCode.OK

                return new HttpResponseMessage(statusCode, Content = new StringContent(status))
            }
    }

let AwaitResult (taskInst: Task<'T>) = taskInst.GetAwaiter().GetResult()

let Assert (yes: bool) (message: string) =
    if not yes then
        failwith message

let provider = new SatsDnsProvider(new HttpClient(handler))
let urn = Urn("urn:pulumi:test::test::satsdns:index:DomainNameservers::delegation")
let empty = ImmutableDictionary<string, PropertyValue>.Empty

let props =
    empty
        .Add("domain", PropertyValue(domain))
        .Add("nameservers", PropertyValue(ImmutableArray.CreateRange(wanted |> Array.map PropertyValue)))

let DoConfigure() =
    provider.Configure(
        ConfigureRequest(
            ImmutableDictionary.Empty,
            empty.Add("domainToken", PropertyValue("test-domain")),
            false,
            false,
            false,
            false
        ),
        ct
    )
    |> AwaitResult
    |> ignore<ConfigureResponse>

let DoCreate inputs preview =
    provider.Create(CreateRequest(urn, inputs, TimeSpan.Zero, preview), ct) |> AwaitResult

let DoDiff () =
    provider.Diff(DiffRequest(urn, domain, props, props, ImmutableArray.Empty, props), ct)
    |> AwaitResult

let DoUpdate inputs preview =
    provider.Update(UpdateRequest(urn, domain, props, inputs, TimeSpan.Zero, ImmutableArray.Empty, preview, props), ct)
    |> AwaitResult
    |> ignore

DoConfigure()
let cutover = props.Add("withdrawDsOnCreate", PropertyValue(true))
dnssec <- "pushed"
DoCreate cutover true |> ignore<CreateResponse>
DoUpdate cutover true
Assert (writes = 0 && withdrawals = 0) "Preview wrote to registrar"
dnssec <- null
Assert ((DoCreate props false).Id = domain && writes = 1 && live = wanted) "First deploy did not adopt delegation"
live <- [| "B.NS.CLOUDFLARE.COM."; wanted.[0] |]
Assert (not (DoDiff ()).Changes.Value) "Case/order/trailing dot caused a spurious diff"
DoUpdate cutover false
Assert (writes = 1) "No-op wrote delegation"
live <- [| "unexpected.example.org"; "wrong.example.org" |]
Assert ((DoDiff ()).Changes.Value) "Unchanged checkpoint masked live drift"
let refreshed = provider.Read(ReadRequest(urn, domain, props, props), ct) |> AwaitResult
Assert (refreshed.Properties.["nameservers"] <> props.["nameservers"]) "Refresh did not read live nameservers"
dnssec <- "pushed"

let refused =
    try
        DoUpdate cutover false
        false
    with ex ->
        ex.Message.Contains("DNSSEC")

Assert (refused && writes = 1 && withdrawals = 0) "Signed domain was redelegated on update"

let refusedCreate =
    try
        DoCreate props false |> ignore<CreateResponse>
        false
    with ex ->
        ex.Message.Contains("DNSSEC")

Assert (refusedCreate && writes = 1 && withdrawals = 0) "Withdrew DS without opt-in"

failWithdrawal <- true

let failed =
    try
        DoCreate cutover false |> ignore<CreateResponse>
        false
    with :? HttpRequestException ->
        true

Assert (failed && writes = 1 && withdrawals = 1) "Changed delegation despite DS withdrawal failure"

failWithdrawal <- false
Assert ((DoCreate cutover false).Id = domain && writes = 2 && withdrawals = 2 && live = wanted) "Did not withdraw DS and switch"
dnssec <- "pushed"
DoCreate cutover false |> ignore<CreateResponse>
Assert (writes = 2 && withdrawals = 2) "Unchanged delegation withdrew the DS"

live <- [| "unexpected.example.org"; "wrong.example.org" |]
dnssec <- null
DoUpdate cutover false
Assert (writes = 3 && live = wanted) "Did not repair drift"
provider.Delete(DeleteRequest(urn, domain, props, TimeSpan.Zero, props), ct).GetAwaiter().GetResult()
Assert (writes = 3 && withdrawals = 2 && live = wanted) "Destroy altered delegation"
printfn "DomainNameservers lifecycle tests passed"
