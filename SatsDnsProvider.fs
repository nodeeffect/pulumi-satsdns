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

type RecordSetProvider(client: HttpClient) =
    inherit Provider()
    let api = SatsDnsApi(client)

    interface IDisposable with
        member _.Dispose() = client.Dispose()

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

/// A domain provider is configured separately from a hosted-zone provider: never
/// send the registrar credential when a RecordSet resource was requested.
type SatsDnsProvider(client: HttpClient) =
    inherit Provider()
    let records = new RecordSetProvider(client)
    let registrar = SatsDnsDomainApi(client)
    let mutable domainProvider = false

    let isDomain kind =
        kind = "satsdns:index:DomainNameservers"

    let checkCredential kind =
        if isDomain kind <> domainProvider then
            failwith "Wrong provider token for SatsDNS resource type."

    let normalize (ns: string array) =
        ns |> Array.map (fun s -> s.TrimEnd('.').ToLowerInvariant()) |> Array.sort

    let apply creating (p: Props) ct =
        task {
            let domain = State.text p.["domain"]
            let desired = normalize (State.strings p.["nameservers"])
            let! live, dnssec = registrar.Get(domain, ct)

            if normalize live <> desired then
                if not (String.IsNullOrEmpty dnssec) then
                    let withdrawDs =
                        State.lookup p "withdrawDsOnCreate"
                        |> Option.exists (fun v -> v.TryGetBool() = (true, true))

                    if not (creating && withdrawDs) then
                        failwith "Cannot change delegation with active or pending DNSSEC."

                    do! registrar.WithdrawDs(domain, ct)

                    // Wait for the registrar to clear DNSSEC, not for recursive DS caches.
                    let! _, initialState = registrar.Get(domain, ct)
                    let mutable state = initialState
                    let mutable attempts = 24

                    while attempts > 0 && not (String.IsNullOrEmpty state) do
                        do! Task.Delay(TimeSpan.FromSeconds(5.), ct)
                        let! _, currentState = registrar.Get(domain, ct)
                        state <- currentState
                        attempts <- attempts - 1

                    if not (String.IsNullOrEmpty state) then
                        failwith "SatsDNS still reports DNSSEC after DS withdrawal; nameservers were not changed."

                do! registrar.SetNameservers(domain, desired, ct)
        }

    new(_host: IEngine) = new SatsDnsProvider(new HttpClient())
    static member val Version = State.embedded "version.txt"

    interface IDisposable with
        member _.Dispose() = (records :> IDisposable).Dispose()

    override _.GetSchema(_, _) =
        Task.FromResult(
            GetSchemaResponse(Schema = (State.embedded "schema.json").Replace("__VERSION__", SatsDnsProvider.Version))
        )

    override _.CheckConfig(r, _) =
        let failures =
            match State.lookup r.NewInputs "zoneToken", State.lookup r.NewInputs "domainToken" with
            | Some v, None
            | None, Some v when
                v.IsComputed
                || (fst (v.TryGetString()) && not (String.IsNullOrWhiteSpace(State.text v)))
                ->
                [||]
            | _ ->
                [|
                    CheckFailure(
                        "zoneToken",
                        "Supply exactly one secret: zoneToken for RRsets or domainToken for delegation."
                    )
                |]

        Task.FromResult(CheckResponse(Inputs = r.NewInputs, Failures = failures))

    override _.DiffConfig(r, _) =
        let changed =
            [ "zoneToken"; "domainToken" ]
            |> List.exists (fun k -> State.lookup r.OldInputs k <> State.lookup r.NewInputs k)

        Task.FromResult(DiffResponse(Changes = changed))

    override _.Configure(r, _) =
        domainProvider <- r.Args.ContainsKey "domainToken"
        let key = if domainProvider then "domainToken" else "zoneToken"
        client.DefaultRequestHeaders.Authorization <- AuthenticationHeaderValue("Bearer", State.text r.Args.[key])
        Task.FromResult(ConfigureResponse(SupportsPreview = true))

    override _.Check(r, ct) =
        if not (isDomain r.Type) then
            records.Check(r, ct)
        else
            let failures =
                [|
                    match State.lookup r.NewInputs "domain" with
                    | Some v when v.IsComputed || (fst (v.TryGetString()) && Dns.validZone (State.text v)) -> ()
                    | _ -> yield CheckFailure("domain", "Expected a registered domain.")
                    match State.lookup r.NewInputs "nameservers" with
                    | Some v when v.IsComputed -> ()
                    | Some v ->
                        let ok, values = v.TryGetArray()

                        if
                            not ok
                            || values.Length < 2
                            || values.Length > 13
                            || not (
                                values
                                |> Seq.forall (fun n ->
                                    n.IsComputed
                                    || (fst (n.TryGetString())
                                        && Dns.validZone ((State.text n).TrimEnd('.').ToLowerInvariant())))
                            )
                        then
                            yield CheckFailure("nameservers", "Expected 2 to 13 nameserver hostnames.")
                    | None -> yield CheckFailure("nameservers", "Required input.")
                    match State.lookup r.NewInputs "withdrawDsOnCreate" with
                    | Some v when not v.IsComputed && not (fst (v.TryGetBool())) ->
                        yield CheckFailure("withdrawDsOnCreate", "Expected a boolean.")
                    | _ -> ()
                |]

            Task.FromResult(CheckResponse(Inputs = r.NewInputs, Failures = failures))

    override _.Diff(r, ct) =
        if not (isDomain r.Type) then
            records.Diff(r, ct)
        else
            task {
                checkCredential r.Type
                let! live, _ = registrar.Get(r.Id, ct)
                let domain = r.NewInputs.["domain"]
                let ns = r.NewInputs.["nameservers"]
                let replace = not domain.IsComputed && State.text domain <> r.Id
                let known, items = ns.TryGetArray()

                let changed =
                    replace
                    || not known
                    || (items |> Seq.exists (fun n -> n.IsComputed))
                    || normalize live <> normalize (State.strings ns)

                return DiffResponse(Changes = changed, Replaces = (if replace then [| "domain" |] else [||]))
            }

    override _.Create(r, ct) =
        checkCredential r.Type

        if not (isDomain r.Type) then
            records.Create(r, ct)
        else
            task {
                if r.Preview then
                    return CreateResponse(Properties = r.Properties)
                else
                    do! apply true r.Properties ct
                    return CreateResponse(Id = State.text r.Properties.["domain"], Properties = r.Properties)
            }

    override _.Update(r, ct) =
        checkCredential r.Type

        if not (isDomain r.Type) then
            records.Update(r, ct)
        else
            task {
                if not r.Preview then
                    do! apply false r.News ct

                return UpdateResponse(Properties = r.News)
            }

    override _.Read(r, ct) =
        checkCredential r.Type

        if not (isDomain r.Type) then
            records.Read(r, ct)
        else
            task {
                let! live, _ = registrar.Get(r.Id, ct)

                let current =
                    Props.Empty
                        .Add("domain", PropertyValue(r.Id))
                        .Add("nameservers", PropertyValue(ImmutableArray.CreateRange(live |> Seq.map PropertyValue)))

                let p =
                    match State.lookup r.Inputs "withdrawDsOnCreate" with
                    | Some v -> current.Add("withdrawDsOnCreate", v)
                    | None -> current

                return ReadResponse(Id = r.Id, Inputs = p, Properties = p)
            }

    override _.Delete(r, ct) =
        if isDomain r.Type then
            Task.CompletedTask
        else
            checkCredential r.Type
            records.Delete(r, ct)
