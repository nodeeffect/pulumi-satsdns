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

let Records (xs: list<string>) =
    xs |> Seq.map PropertyValue |> ImmutableArray.CreateRange |> PropertyValue

let props =
    empty
        .Add("zone", PropertyValue("example.org"))
        .Add("type", PropertyValue("A"))
        .Add("name", PropertyValue("www"))
        .Add("records", Records [ "192.0.2.1"; "192.0.2.2" ])

let key = "example.org/www/A"
let expected = Queue<HttpMethod * HttpStatusCode * string>()
let mutable sentBody = String.Empty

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

let provider = new SatsDnsProvider(HttpClient(handler))
let Run (task: Task<'Result>) = task.GetAwaiter().GetResult()

let Result condition message =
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

provider.Configure(configure, ct) |> Run |> ignore<ConfigureResponse>

let Check props =
    provider.Check(CheckRequest(urn, empty, props, ImmutableArray.Empty), ct) |> Run

let inputs = (Check props).Inputs.ToImmutableDictionary()
Result (inputs.["ttl"] = PropertyValue(3600.)) "Missing TTL default"

Result
    ((Check (inputs.SetItem("name", PropertyValue("@")).SetItem("type", PropertyValue("NS")))).Failures.Count > 0)
    "Apex NS should be protected"

let Create preview =
    provider.Create(CreateRequest(urn, inputs, TimeSpan.Zero, preview), ct) |> Run

let Update ttl preview =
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
    |> Run

let Read () =
    provider.Read(ReadRequest(urn, key, inputs, inputs), ct) |> Run

let Diff news =
    provider.Diff(DiffRequest(urn, key, inputs, news, ImmutableArray.Empty, inputs), ct)
    |> Run

Result
    ((Diff (inputs.SetItem("records", Records [ "192.0.2.2"; "192.0.2.1" ]))).Changes = Nullable(false))
    "Order should not matter"

Result ((Diff (inputs.SetItem("ttl", PropertyValue(60.)))).Replaces.Count = 0) "Do not replace on TTL change"

Result
    ((Diff (inputs.SetItem("name", PropertyValue("api")))).Replaces
     |> Seq.contains "name")
    "Rename should replace"

Create true |> ignore<CreateResponse>
Update 60 true |> ignore<UpdateResponse>
let Enqueue meth code body = expected.Enqueue(meth, code, body)
Enqueue HttpMethod.Get HttpStatusCode.OK """{"rrsets":[]}"""
Enqueue HttpMethod.Put HttpStatusCode.OK "{}"
Result ((Create false).Id = key) "Unexpected ID"
let payload = JsonDocument.Parse(sentBody).RootElement

Result
    (payload.GetProperty("records").GetArrayLength() = 2
     && payload.GetProperty("ttl").GetInt32() = 3600)
    "Incorrect PUT payload"

let live =
    """{"rrsets":[{"name":"www.example.org.","type":"A","ttl":120,"records":["192.0.2.3"]}]}"""

Enqueue HttpMethod.Get HttpStatusCode.OK live
Result ((Read ()).Properties.["ttl"] = PropertyValue(120.)) "Refresh did not expose drift"
Enqueue HttpMethod.Get HttpStatusCode.OK live

try
    Create false |> ignore<CreateResponse>
    failwith "Create overwrote an existing RRset"
with ex when ex.Message.Contains("Import it") ->
    ()

Enqueue HttpMethod.Put HttpStatusCode.OK "{}"
Update 60 false |> ignore<UpdateResponse>
Result (JsonDocument.Parse(sentBody).RootElement.GetProperty("ttl").GetInt32() = 60) "Incorrect update payload"
Enqueue HttpMethod.Delete HttpStatusCode.NotFound "{}"
provider.Delete(DeleteRequest(urn, key, inputs, TimeSpan.Zero, inputs), ct).GetAwaiter().GetResult()
Enqueue HttpMethod.Get HttpStatusCode.OK """{"rrsets":[]}"""
Result (String.IsNullOrEmpty((Read ()).Id)) "Missing resource should disappear on refresh"
Enqueue HttpMethod.Get HttpStatusCode.Forbidden "{}"

try
    Read () |> ignore<ReadResponse>
    failwith "403 treated as absent"
with :? HttpRequestException ->
    ()

Result (expected.Count = 0) "Unused HTTP expectations"
printfn "RecordSet lifecycle tests passed"
