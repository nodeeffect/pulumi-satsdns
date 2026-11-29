namespace Pulumi.SatsDns

open System
open System.Collections.Immutable
open System.IO
open System.Net.Http
open System.Net.Http.Headers
open System.Reflection
open System.Threading.Tasks
open Pulumi.Experimental
open Pulumi.Experimental.Provider

type private Props = ImmutableDictionary<string, PropertyValue>

module private State =
    let resource = "satsdns:index:RecordSet"
    let identities = [| "zone"; "name"; "type" |]
    let keys = Array.append identities [| "ttl"; "records" |]

    let text (v: PropertyValue) =
        match v.TryGetString() with
        | true, s -> s
        | _ -> invalidArg "value" "Expected a string."

    let strings (v: PropertyValue) =
        match v.TryGetArray() with
        | true, vs -> vs |> Seq.map text |> Seq.toArray
        | _ -> invalidArg "records" "Expected an array of strings."

    let key (p: Props) =
        Dns.checkKey
            {
                Zone = text p.["zone"]
                Name = text p.["name"]
                Type = text p.["type"]
            }

    let data (p: Props) =
        {
            Ttl = int (snd (p.["ttl"].TryGetNumber()))
            Values = strings p.["records"]
        }

    let props k d =
        Props.Empty
            .Add("zone", PropertyValue(k.Zone))
            .Add("name", PropertyValue(k.Name))
            .Add("type", PropertyValue(k.Type))
            .Add("ttl", PropertyValue(float d.Ttl))
            .Add("records", PropertyValue(ImmutableArray.CreateRange(d.Values |> Seq.map PropertyValue)))

    let lookup (p: Props) k =
        match p.TryGetValue k with
        | true, v -> Some v
        | _ -> None

    let changes oldProps newProps =
        keys
        |> Array.filter (fun k ->
            match lookup oldProps k, lookup newProps k with
            | Some a, Some b when k = "records" && a <> b ->
                try
                    Array.sort (strings a) <> Array.sort (strings b)
                with :? ArgumentException ->
                    true
            | a, b -> a <> b)

    let embedded file =
        let asm = Assembly.GetExecutingAssembly()
        use stream = asm.GetManifestResourceStream("satsdns." + file)
        use reader = new StreamReader(stream)
        reader.ReadToEnd().Trim()

    let validate (p: Props) =
        [|
            for k in keys do
                match lookup p k with
                | None -> yield CheckFailure(k, "Required input.")
                | Some v when v.IsComputed -> ()
                | Some v ->
                    let ok =
                        match k with
                        | "ttl" ->
                            let good, n = v.TryGetNumber() in good && n = Math.Truncate(n) && n >= 60. && n <= 86400.
                        | "records" ->
                            let good, a = v.TryGetArray()

                            good
                            && a.Length >= 1
                            && a.Length <= 100
                            && a |> Seq.forall (fun r -> r.IsComputed || (r.TryGetString() |> fst))
                        | _ ->
                            let good, s = v.TryGetString()

                            good
                            && (match k with
                                | "zone" -> Dns.validZone s
                                | "name" -> Dns.validName s
                                | _ -> Array.contains s Dns.types)

                    if not ok then
                        yield CheckFailure(k, $"Invalid {k}; see RecordSet input documentation.")
            if
                identities
                |> Array.forall (fun k ->
                    lookup p k
                    |> Option.exists (fun v -> not v.IsComputed && fst (v.TryGetString())))
            then
                try
                    key p |> ignore
                with :? ArgumentException as ex ->
                    yield CheckFailure("name", ex.Message)
        |]

type SatsDnsProvider(client: HttpClient) =
    inherit Provider()
    let api = SatsDnsApi(client)
    new(_host: IEngine) = new SatsDnsProvider(new HttpClient())
    static member val Version = State.embedded "version.txt"

    interface IDisposable with
        member _.Dispose() = client.Dispose()

    override _.GetSchema(_, _) =
        Task.FromResult(
            GetSchemaResponse(Schema = (State.embedded "schema.json").Replace("__VERSION__", SatsDnsProvider.Version))
        )

    override _.CheckConfig(r, _) =
        let failures =
            match State.lookup r.NewInputs "zoneToken" with
            | Some v when
                v.IsComputed
                || (fst (v.TryGetString()) && not (String.IsNullOrWhiteSpace(State.text v)))
                ->
                [||]
            | _ ->
                [|
                    CheckFailure("zoneToken", "Supply a SatsDNS zone management token (jdz_...) as a secret.")
                |]

        Task.FromResult(CheckResponse(Inputs = r.NewInputs, Failures = failures))

    override _.DiffConfig(r, _) =
        Task.FromResult(
            DiffResponse(Changes = (State.lookup r.OldInputs "zoneToken" <> State.lookup r.NewInputs "zoneToken"))
        )

    override _.Configure(r, _) =
        let token = State.text r.Args.["zoneToken"]
        client.DefaultRequestHeaders.Authorization <- AuthenticationHeaderValue("Bearer", token)
        Task.FromResult(ConfigureResponse(SupportsPreview = true))

    override _.Check(r, _) =
        let inputs =
            if r.NewInputs.ContainsKey "ttl" then
                r.NewInputs
            else
                r.NewInputs.Add("ttl", PropertyValue(3600.))

        Task.FromResult(CheckResponse(Inputs = inputs, Failures = State.validate inputs))

    override _.Diff(r, _) =
        let changed = State.changes r.OldState r.NewInputs

        Task.FromResult(
            DiffResponse(
                Changes = (changed.Length > 0),
                Replaces = (changed |> Array.filter (fun k -> Array.contains k State.identities))
            )
        )

    override _.Create(r, ct) =
        task {
            if r.Preview then
                return CreateResponse(Properties = r.Properties)
            else
                let key = State.key r.Properties
                let! existing = api.Read(key, ct)

                if existing.IsSome then
                    failwithf "RRset already exists. Import it using ID %s." (Dns.id key)

                do! api.Write(key, State.data r.Properties, ct)
                return CreateResponse(Id = Dns.id key, Properties = r.Properties)
        }

    override _.Update(r, ct) =
        task {
            if not r.Preview then
                let key = Dns.parseId r.Id

                if key <> State.key r.News then
                    failwith "Changing an RRset identity requires replacement."

                do! api.Write(key, State.data r.News, ct)

            return UpdateResponse(Properties = r.News)
        }

    override _.Read(r, ct) =
        task {
            let key = Dns.parseId r.Id
            let! found = api.Read(key, ct)

            match found with
            | None -> return ReadResponse(Id = "")
            | Some data -> let p = State.props key data in return ReadResponse(Id = r.Id, Inputs = p, Properties = p)
        }

    override _.Delete(r, ct) =
        api.Delete(Dns.parseId r.Id, ct) :> Task
