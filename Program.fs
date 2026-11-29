open System.Threading
open Pulumi.Experimental.Provider
open Pulumi.SatsDns

[<EntryPoint>]
let main args =
    Provider
        .Serve(args, SatsDnsProvider.Version, (fun host -> new SatsDnsProvider(host)), CancellationToken.None)
        .GetAwaiter()
        .GetResult()

    0
