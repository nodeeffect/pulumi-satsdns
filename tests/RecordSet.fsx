#!/usr/bin/env -S dotnet fsi

// Run after `dotnet build`. No credentials, network requests or live records needed.
#r "nuget: Pulumi, 3.88.0"
#r "../bin/Debug/net8.0/pulumi-satsdns.dll"

open System
open System.Collections.Generic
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
let urn = Urn("urn:pulumi:test::test::satsdns:index:RecordSet::www")
let empty = ImmutableDictionary<string, PropertyValue>.Empty

let records (xs: string list) =
    xs |> Seq.map PropertyValue |> ImmutableArray.CreateRange |> PropertyValue

let props =
    empty
        .Add("zone", PropertyValue("example.org"))
        .Add("type", PropertyValue("A"))
        .Add("name", PropertyValue("www"))
        .Add("records", records [ "192.0.2.1"; "192.0.2.2" ])

let key = "example.org/www/A"
let expected = Queue<HttpMethod * HttpStatusCode * string>()
let mutable sentBody = ""

let handler =
    { new HttpMessageHandler() with
        override _.SendAsync(req, ct) =
            task {
                let meth, status, body = expected.Dequeue()

                if
                    meth <> req.Method
                    || req.Headers.Authorization.ToString() <> "Bearer test-token"
                then
                    failwith "Unexpected request or auth"

                let path =
                    "https://api.satsdns.com/v1/zones/example.org/records"
                    + (if meth = HttpMethod.Get then
                           "?name=www&type=A"
                       else
                           "/www/A")

                if req.RequestUri.AbsoluteUri <> path then
                    failwithf "Unexpected path %O" req.RequestUri

                if not (isNull req.Content) then
                    let! content = req.Content.ReadAsStringAsync(ct)
                    sentBody <- content

                return new HttpResponseMessage(status, Content = new StringContent(body))
            }
    }

let provider = new SatsDnsProvider(new HttpClient(handler))
let run (task: Task<'T>) = task.GetAwaiter().GetResult()

let result condition message =
    if not condition then
        failwith message

let configure =
    ConfigureRequest(
        ImmutableDictionary.Empty,
        empty.Add("zoneToken", PropertyValue("test-token")),
        false,
        false,
        false,
        false
    )

provider.Configure(configure, ct) |> run |> ignore

let check p =
    provider.Check(CheckRequest(urn, empty, p, ImmutableArray.Empty), ct) |> run

let inputs = (check props).Inputs.ToImmutableDictionary()
result (inputs.["ttl"] = PropertyValue(3600.)) "Missing TTL default"

result
    ((check (inputs.SetItem("name", PropertyValue("@")).SetItem("type", PropertyValue("NS")))).Failures.Count > 0)
    "Apex NS should be protected"

let create preview =
    provider.Create(CreateRequest(urn, inputs, TimeSpan.Zero, preview), ct) |> run

let update ttl preview =
    provider.Update(
        UpdateRequest(
            urn,
            key,
            inputs,
            inputs.SetItem("ttl", PropertyValue(float ttl)),
            TimeSpan.Zero,
            ImmutableArray.Empty,
            preview,
            inputs
        ),
        ct
    )
    |> run

let read () =
    provider.Read(ReadRequest(urn, key, inputs, inputs), ct) |> run

let diff news =
    provider.Diff(DiffRequest(urn, key, inputs, news, ImmutableArray.Empty, inputs), ct)
    |> run

result
    ((diff (inputs.SetItem("records", records [ "192.0.2.2"; "192.0.2.1" ]))).Changes = Nullable(false))
    "Order should not matter"

result ((diff (inputs.SetItem("ttl", PropertyValue(60.)))).Replaces.Count = 0) "Do not replace on TTL change"

result
    ((diff (inputs.SetItem("name", PropertyValue("api")))).Replaces
     |> Seq.contains "name")
    "Rename should replace"

create true |> ignore
update 60 true |> ignore
let enqueue meth code body = expected.Enqueue(meth, code, body)
enqueue HttpMethod.Get HttpStatusCode.OK """{"rrsets":[]}"""
enqueue HttpMethod.Put HttpStatusCode.OK "{}"
result ((create false).Id = key) "Unexpected ID"
let payload = JsonDocument.Parse(sentBody).RootElement

result
    (payload.GetProperty("records").GetArrayLength() = 2
     && payload.GetProperty("ttl").GetInt32() = 3600)
    "Incorrect PUT payload"

let live =
    """{"rrsets":[{"name":"www.example.org.","type":"A","ttl":120,"records":["192.0.2.3"]}]}"""

enqueue HttpMethod.Get HttpStatusCode.OK live
result ((read ()).Properties.["ttl"] = PropertyValue(120.)) "Refresh did not expose drift"
enqueue HttpMethod.Get HttpStatusCode.OK live

try
    create false |> ignore
    failwith "Create overwrote an existing RRset"
with ex when ex.Message.Contains("Import it") ->
    ()

enqueue HttpMethod.Put HttpStatusCode.OK "{}"
update 60 false |> ignore
result (JsonDocument.Parse(sentBody).RootElement.GetProperty("ttl").GetInt32() = 60) "Incorrect update payload"
enqueue HttpMethod.Delete HttpStatusCode.NotFound "{}"
provider.Delete(DeleteRequest(urn, key, inputs, TimeSpan.Zero, inputs), ct).GetAwaiter().GetResult()
enqueue HttpMethod.Get HttpStatusCode.OK """{"rrsets":[]}"""
result (String.IsNullOrEmpty((read ()).Id)) "Missing resource should disappear on refresh"
enqueue HttpMethod.Get HttpStatusCode.Forbidden "{}"

try
    read () |> ignore
    failwith "403 treated as absent"
with :? HttpRequestException ->
    ()

result (expected.Count = 0) "Unused HTTP expectations"
printfn "RecordSet lifecycle tests passed"
