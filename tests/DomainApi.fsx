#!/usr/bin/env -S dotnet fsi
#r "../bin/Debug/net8.0/pulumi-satsdns.dll"
open System
open System.Net
open System.Net.Http
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Pulumi.SatsDns

let calls = ResizeArray<string>()
let handler =
    { new HttpMessageHandler() with
        override _.SendAsync(req, _) =
            task {
                calls.Add(req.Method.Method + " " + req.RequestUri.AbsoluteUri)
                if req.Headers.Authorization.ToString() <> "Bearer domain-token" then
                    failwith "Wrong domain token"
                if req.Method = HttpMethod.Put then
                    let! json = req.Content.ReadAsStringAsync()
                    use doc = JsonDocument.Parse json
                    let ns = doc.RootElement.GetProperty("nameservers")
                    if ns.GetArrayLength() <> 2 then failwith "Wrong nameservers"
                let content =
                    if req.Method = HttpMethod.Get then
                        """{"nameservers":["ns1.satsdns.com","ns2.satsdns.com"],"dnssec":{"state":null}}"""
                    else "{}"
                return new HttpResponseMessage(HttpStatusCode.OK, Content = new StringContent(content))
            } }
let client = new HttpClient(handler)
client.DefaultRequestHeaders.Authorization <- Headers.AuthenticationHeaderValue("Bearer", "domain-token")
let api = SatsDnsDomainApi(client)
let ns, state = api.Get("example.org", CancellationToken.None).Result
if ns <> [| "ns1.satsdns.com"; "ns2.satsdns.com" |] || not (isNull state) then failwith "Wrong status"
api.SetNameservers("example.org", [| "one.ns.cloudflare.com"; "two.ns.cloudflare.com" |], CancellationToken.None).Wait()
api.WithdrawDs("example.org", CancellationToken.None).Wait()
if
    calls.Count <> 3
    || calls.[1] <> "PUT https://api.satsdns.com/v1/domains/example.org/nameservers"
    || calls.[2] <> "DELETE https://api.satsdns.com/v1/domains/example.org/dnssec"
then
    failwithf "Unexpected requests: %A" calls
let recordHandler =
    { new HttpMessageHandler() with
        override _.SendAsync(req, _) =
            task {
                if req.RequestUri.AbsoluteUri <> "https://api.satsdns.com/v1/zones/example.org/records" then
                    failwith "Wrong zone URL"
                return new HttpResponseMessage(HttpStatusCode.OK, Content = new StringContent("""{"rrsets":[{"name":"example.org.","type":"SOA","managed":true},{"name":"www.example.org.","type":"CNAME","ttl":300,"records":["blue.example.org."]}]}"""))
            } }
let recordClient = new HttpClient(recordHandler)
let rrsets = SatsDnsApi(recordClient).List("example.org", CancellationToken.None).Result
if rrsets <> [| "www.example.org", "CNAME", 300, Array.singleton "blue.example.org." |] then
    failwith "List did not preserve user RRsets"
printfn "Domain and zone API tests passed"
