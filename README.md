# pulumi-satsdns

A native F# Pulumi provider and generated .NET SDK for DNS records in an **existing SatsDNS hosted zone**. It does not buy domains, pay invoices, or create zones. The separate `DomainNameservers` resource manages registrar delegation with a domain-management token. Use the **zone management token** (`jdz_…`), not the domain registration token (`jdd_…`). See the [SatsDNS record API](https://satsdns.com/docs#records) and [OpenAPI specification](https://api.satsdns.com/openapi.yaml).

## Install

Requires the .NET 8 SDK/runtime and Pulumi CLI (CI uses 3.201.0). From a clone, install the source plugin and build the SDK:

```sh
version=$(cat sdk/dotnet/version.txt)
git archive --format=tar.gz -o /tmp/pulumi-satsdns.tar.gz HEAD
pulumi plugin install resource satsdns "$version" --file /tmp/pulumi-satsdns.tar.gz
dotnet build sdk/dotnet -c Release -p:PackageOutputPath="$PWD/artifacts"
```

From a consuming .NET project, run `dotnet add package Pulumi.SatsDns --version 0.1.0 --source /absolute/path/to/pulumi-satsdns/artifacts` (or add a project reference to `sdk/dotnet/Pulumi.SatsDns.csproj`). Release assets provide the same plugin archive and NuGet package. No GitHub organization or package feed is hard-coded.

## Configure and use

In the consuming stack, run `pulumi config set --secret satsdns:zoneToken` and enter the token at the prompt. The default provider uses that token. Use an explicit `Pulumi.SatsDns.Provider` with a secret `ZoneToken` input for each additional zone token.

```csharp
using Pulumi;
using Pulumi.SatsDns;

return await Deployment.RunAsync(() =>
{
    _ = new RecordSet("www", new RecordSetArgs
    {
        Zone = "example.org",
        Name = "www",
        Type = "A",
        Ttl = 300,
        Records = { "93.184.216.34" }, // substitute your real endpoint
    });
});
```

One resource owns the **entire RRset** at `(zone, name, type)`, including all its values. Use a lowercase ASCII zone, `@` for the apex or a relative owner name, and an uppercase type. TTL defaults to 3600 seconds (60–86400); `records` contains 1–100 strings in SatsDNS RDATA format. SOA, apex NS and DNSSEC-managed sets cannot be managed with this provider. SatsDNS enforces additional record-type and delegation rules.

- Changing TTL or values updates the RRset in place. Changing its identity requires replacement. Removing the resource deletes only that RRset, never its zone or domain.
- Create checks for an existing set and refuses to overwrite it. Import it instead: `pulumi import satsdns:index:RecordSet www example.org/www/A`. Don't declare two resources with the same ID or edit the same set concurrently; SatsDNS PUT is an upsert, not an atomic create-if-absent.
- Run `pulumi refresh` or `pulumi preview --refresh` to detect out-of-band edits. Reordering values alone does not trigger an update. A normal preview never writes DNS.

To manage registrar delegation declaratively, use a `DomainNameservers` resource
with an explicit provider configured with the secret `domainToken` instead of
`zoneToken`. Supply the existing `Domain` and desired `Nameservers` and make it
depend on the destination records. The resource reads live delegation on
diff/refresh, changes it only when needed, refuses a switch with active/pending
DNSSEC, and leaves delegation alone on destroy. Use normal Pulumi diff mode
(not legacy diff).

For an initial cutover that accepts DNS downtime, `WithdrawDsOnCreate = true`
allows the resource to withdraw the old DS before it changes nameservers. It
waits for SatsDNS to clear DNSSEC, not for recursive DS caches to expire. It
does not publish a new DS. An unchanged delegation or a later update never
withdraws DNSSEC.

The lower-level `SatsDnsDomainApi` provides `Get`, `SetNameservers`, and
`WithdrawDs` for a registered domain. `SatsDnsApi.List` lists user-managed RRsets
for copying to another DNS host, refusing unexpected service-managed records.

## Develop and release

```sh
dotnet build
dotnet fsi tests/RecordSet.fsx
pulumi package get-schema .
```

The tests use a mock HTTP handler. `schema.json` is embedded in the provider; `sdk/dotnet/version.txt` sets the plugin and SDK version. After a schema change, generate into a temporary directory and copy `dotnet/` back into `sdk/dotnet/` (keep `version.txt`):

```sh
out=$(mktemp -d)
pulumi package gen-sdk --language dotnet --out "$out" .
cp -R "$out/dotnet/." sdk/dotnet/
```

CI builds and tests the provider, verifies that the checked-in SDK matches the plugin schema, and packages both. Push a tag equal to the contents of `sdk/dotnet/version.txt` (e.g. `0.1.0`, without `v`) to create a GitHub release. No DNS token is needed by CI.
