namespace Pulumi.SatsDns

open System
open System.Net
open System.Net.Http
open System.Net.Http.Json
open System.Text.Json
open System.Threading
open System.Text.RegularExpressions

/// One resource owns one complete (zone, relative owner, type) RRset.
type RecordKey =
    {
        Zone: string
        Name: string
        Type: string
    }

type RecordData = { Ttl: int; Values: string array }

module Dns =
    let types =
        [|
            "A"
            "AAAA"
            "CNAME"
            "TXT"
            "MX"
            "SRV"
            "CAA"
            "HTTPS"
            "SVCB"
            "TLSA"
            "NS"
            "DS"
        |]

    let labels pattern (s: string) =
        not (String.IsNullOrEmpty s)
        && s.Length <= 253
        && s.Split('.') |> Array.forall (fun label -> Regex.IsMatch(label, pattern))

    let validZone = labels @"\A[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?\z"

    let validName (name: string) =
        name = "@"
        || name = "*"
        || labels
            @"\A[a-z0-9_](?:[a-z0-9_-]{0,61}[a-z0-9_])?\z"
            (if name.StartsWith("*.") then name.Substring(2) else name)

    let checkKey k =
        if not (validZone k.Zone && validName k.Name && Array.contains k.Type types) then
            invalidArg "id" "Invalid zone, relative record name or type."

        if k.Name = k.Zone || k.Name.EndsWith("." + k.Zone) then
            invalidArg "name" "Use a relative record name, or @ for the apex."

        if k.Name = "@" && List.contains k.Type [ "CNAME"; "NS"; "DS" ] then
            invalidArg "type" "This type cannot be managed at the apex."

        k

    let id k =
        String.concat "/" [ k.Zone; k.Name; k.Type ]

    let parseId (s: string) =
        match s.Split('/') with
        | [| z; n; t |] -> checkKey { Zone = z; Name = n; Type = t }
        | _ -> invalidArg "id" "Expected zone/name/type, e.g. example.org/www/A."

/// The caller supplies the authenticated HTTP client. Never logs headers or DNS data.
type SatsDnsApi(client: HttpClient) =
    let url k =
        Dns.checkKey k |> ignore
        "https://api.satsdns.com/v1/zones/" + Uri.EscapeDataString(k.Zone) + "/records"

    let item k =
        url k + "/" + Uri.EscapeDataString(k.Name) + "/" + k.Type

    member _.Read(k, ct: CancellationToken) =
        task {
            use! response =
                client.GetAsync(url k + "?name=" + Uri.EscapeDataString(k.Name) + "&type=" + k.Type, ct)

            if response.StatusCode = HttpStatusCode.NotFound then
                return None
            else
                response.EnsureSuccessStatusCode() |> ignore
                use! stream = response.Content.ReadAsStreamAsync(ct)
                use! doc = JsonDocument.ParseAsync(stream, cancellationToken = ct)
                let sets = doc.RootElement.GetProperty("rrsets")
                let fqdn = if k.Name = "@" then k.Zone else k.Name + "." + k.Zone

                return
                    sets.EnumerateArray()
                    |> Seq.tryPick (fun row ->
                        let name = row.GetProperty("name").GetString().TrimEnd('.').ToLowerInvariant()

                        if
                            (name = k.Name || name = fqdn || (name = "" && k.Name = "@"))
                            && row.GetProperty("type").GetString() = k.Type
                        then
                            match row.TryGetProperty("managed") with
                            | true, m when m.ValueKind = JsonValueKind.True ->
                                failwith "Refusing to manage a service-managed RRset."
                            | _ ->
                                Some
                                    {
                                        Ttl = row.GetProperty("ttl").GetInt32()
                                        Values =
                                            [| for r in row.GetProperty("records").EnumerateArray() -> r.GetString() |]
                                    }
                        else
                            None)
        }

    member _.Write(k, data, ct: CancellationToken) =
        task {
            use content =
                JsonContent.Create
                    {|
                        ttl = data.Ttl
                        records = data.Values
                    |}

            use! response = client.PutAsync(item k, content, ct)
            response.EnsureSuccessStatusCode() |> ignore
        }

    member _.Delete(k, ct: CancellationToken) =
        task {
            use! response = client.DeleteAsync(item k, ct)

            if response.StatusCode <> HttpStatusCode.NotFound then
                response.EnsureSuccessStatusCode() |> ignore
        }
