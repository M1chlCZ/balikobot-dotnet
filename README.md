# Balikobot

Balikobot is a .NET client for the Balíkobot shipping API v2. It uses only the
base class library and covers branches, packages, labels, batch labels,
streaming label downloads, tracking, tracking webhooks, pickup orders and
account capabilities.

## Install

```sh
dotnet add package Balikobot
```

The package requires .NET 10 or later. The client accepts the `http` scheme
only for a loopback test server. Every other base URL must use `https`.

## Quick start

Create a client with your API user and API key. The client sends the
credentials as HTTP Basic authentication. Then add a package, get a label URL
and read the tracking status.

```csharp
using Balikobot;
using Balikobot.Codes;

using var client = new BalikobotClient(new BalikobotConfig
{
    User = "api-user",
    ApiKey = "api-key",
    Timeout = TimeSpan.FromSeconds(15),
});

var result = await client.AddPackageAsync(CarrierCode.PPL, new AddPackageRequest
{
    Eid = "order-2026-000123-S1",
    ServiceType = "1",
    RecName = "Example Recipient",
    RecStreet = "Example 1",
    RecCity = "Praha",
    RecZip = "11000",
    RecCountry = CountryCode.CZ,
    RecPhone = "+420777000000",
    WeightKg = 1.5,
    LengthCm = 30,
    WidthCm = 20,
    HeightCm = 10,
    Price = 1000,
    CodCurrency = CurrencyCode.CZK,
});

var labelUrl = await client.LabelsAsync(CarrierCode.PPL, result.PackageId);
Console.WriteLine(labelUrl);

var status = await client.TrackStatusAsync(CarrierCode.PPL, result.CarrierId);
Console.WriteLine(status.StatusText);
```

## Methods

| Method | Endpoint | Purpose |
| --- | --- | --- |
| `BranchesAsync` | `GET /{carrier}/branches/...` | Lists the branches of a service and country |
| `AddPackageAsync` | `POST /{carrier}/add` | Creates one package. ADD is idempotent on `Eid` |
| `OverviewAsync` | `GET /{carrier}/overview` | Lists the packages that ORDER has not closed |
| `LabelsAsync` | `POST /{carrier}/labels` | Gets a fresh label URL for one package |
| `OrderViewLabelsAsync` | `GET /{carrier}/orderview/{order_id}` | Gets the label URL of a closed order |
| `DownloadLabelAsync` | `GET` the label URL | Downloads the label body |
| `DownloadLabelToAsync` | `GET` the label URL | Streams the label body into a destination stream |
| `DownloadBatchLabelsAsync` | `POST /{carrier}/labels` | Gets and downloads the labels of one or more packages |
| `DownloadBatchLabelsToAsync` | `POST /{carrier}/labels` | Gets and streams the labels of one or more packages |
| `TrackStatusAsync` | `POST /{carrier}/trackstatus` | Reads the tracking status of one package |
| `OrderBatchAsync` | `POST /{carrier}/order` | Hands one package to the carrier batch |
| `DropPackageAsync` | `POST /{carrier}/drop` | Removes one package before ORDER |
| `OrderPickupAsync` | `POST /{carrier}/orderpickup` | Books one physical collection |
| `WhoAmIAsync` | `GET /info/whoami` | Reads the account and carrier data |
| `ActivatedServicesAsync` | `GET /{carrier}/activatedservices` | Lists the activated services |
| `CountriesAsync` | `GET /{carrier}/countries4service` | Lists the destination countries |
| `CodAsync` | `GET /{carrier}/cod4services` | Lists the cash-on-delivery destinations |
| `CarrierCapabilitiesAsync` | `GET` the discovery endpoints | Discovers the contracted carriers and services |
| `ResolveBranchId` | none | Chooses the branch id or the branch zip for an ADD request |
| `ParseTrackingNotifications` | none | Parses a tracking webhook body into typed notifications |

## Codes

Carrier, currency and country values are typed, not plain strings. The
`Balikobot.Codes` namespace holds three types:

| Type | Format | Common constants |
| --- | --- | --- |
| `CarrierCode` | `^[a-z0-9]{2,32}$` | `DSV`, `PPL`, `DPD`, `DPDCZ`, `DPDSK`, `GEIS`, `GLS`, `INTIME`, `CP`, `CESKAPOSTA`, `BALIKOVNA`, `ZASILKOVNA`, `SP`, `ULOZENKA` |
| `CurrencyCode` | ISO 4217 `^[A-Z]{3}$` | `CZK`, `EUR`, `USD`, `GBP`, `PLN`, `HUF`, `RON`, `BGN`, `HRK`, `CHF`, `NOK`, `SEK`, `DKK` |
| `CountryCode` | ISO 3166-1 alpha-2 `^[A-Z]{2}$` | EU member states plus `GB`, `CH`, `NO`, `IS`, `LI`, `UA`, `RS`, `BA`, `ME`, `MK`, `AL`, `TR`, `US`, `CA` |

Every type has `Parse`, `TryParse` and `IsValid`. `Parse` and `TryParse` trim
whitespace and normalize the case. They accept any well-formed code, so custom
carriers, currencies and countries work:

```csharp
var custom = CarrierCode.Parse("MyCarrier99");
var result = await client.AddPackageAsync(custom, request);
```

The types keep the wire values compile-time safe. A call that expects a
`CarrierCode` rejects a bare string. A mistyped constant fails the build. The
JSON form stays a plain string, so the wire contract does not change.

ADD still accepts only `CurrencyCode.CZK` and `CurrencyCode.EUR` as
`CodCurrency`. The carriers require one of those two values. The client rejects
other well-formed currency codes before the request.

### DSV replaces DB Schenker

Balíkobot retires `/dbschenker/*` on 2027-09-18. The `/dsv/*` URL set has the
same attributes and behavior. `CarrierCode.DSV` is the new code;
`CarrierCode.DBSCHENKER` is a deprecated alias, and
`CarrierCode.Parse("dbschenker")` normalizes to `dsv`.

### Pošta bez hranic from 2027-01-01

- Use `BranchesAsync` for pickup points; deleted places disappear within
  hours.
- `ResolveBranchId` returns the real branch ID for Česká pošta service `10`
  (Balík na poštu). Its other services and Slovenská pošta keep the branch ZIP.
- Unsupported service, country, COD and add-on combinations are rejected by
  the provider. Use `ActivatedServicesAsync`, `CountriesAsync` and
  `BranchesAsync` for the current offer instead of caching it permanently.
- A pickup point must be in the recipient country.

### ZIPCODES retired on 2027-02-01

The client does not implement the `ZIPCODES` method. Balíkobot retires it for
all carriers on 2027-02-01, so do not add a call to
`/{carrier}/zipcodes/...`. Pickup points and their postal codes come from
`BranchesAsync`.

## Errors

The client reports every failure with a `BalikobotException`. The `Error`
property holds a `BalikobotError` value. Test the value with a `switch`
statement or an `if` statement.

| `BalikobotError` | Meaning | Action |
| --- | --- | --- |
| `InvalidRequest` | The arguments are not valid. The client sent no request. | Correct the input. Do not retry. |
| `Rejected` | The provider refused the data permanently. | Correct the data. Do not retry. |
| `Unavailable` | The provider is unavailable, or the request never left the client. | Retry later. |
| `NotFound` | The carrier has no tracking data yet. | Poll again later. |
| `Ambiguous` | A mutating call can have reached the provider. | Reconcile with `OverviewAsync`. Then retry. |
| `CarrierOutage` | The carrier reported an error for the `eid` during `AddPackageAsync`, so the package may exist. | Reconcile with `OverviewAsync`. Then retry. |
| `InvalidResponse` | The answer violates the protocol. | Inspect the provider. Do not retry blindly. |
| `Write` | The destination stream failed during a streaming label download. | Inspect the destination. The stream owns the partial output. |
| `Config` | The client configuration is not valid. | Correct the configuration. |
| `InvalidCode` | A typed code value is malformed. | Correct the code. |

A JSON endpoint answer can carry a `Retry-After` header. The `Unavailable`
exception then holds the delay in the `RetryAfter` property. The property is
`null` when the provider sent no header.

```csharp
catch (BalikobotException exception)
    when (exception.Error == BalikobotError.Unavailable && exception.RetryAfter is { } retryAfter)
{
    await Task.Delay(retryAfter);
}
```

The client never retries a request. The caller controls the retry policy.

## Response limits

The client reads every JSON body with a hard limit of 8 MiB. Set
`BalikobotConfig.MaxResponseBytes` to change the limit. Label and batch label
downloads use a fixed limit of 4 MiB. The streaming methods apply the same
label limit while the body arrives. The client refuses redirects and checks
the response `Content-Type` before it decodes the body.

## Custom HTTP client

Set `BalikobotConfig.HttpClient` to use a client that the caller owns. The
library never disposes an injected client. It cannot clone the instance, so the
caller must configure it before use:

- Set `AllowAutoRedirect` to `false` on the handler. An injected client must
  refuse redirects, because a redirect can send the credentials to another
  origin.
- Set `HttpClient.Timeout` on the client. `BalikobotConfig.Timeout` applies
  only to the client that the library creates.

The library uses the injected client as it is. The response limit and the label
checks stay active.

## Account mode

Set `BalikobotConfig.LiveAccount` to `true` or `false` to verify the account
before each mutating call. The client calls WHOAMI and compares the
`live_account` flag. A mismatch blocks the write before the client sends it. A
successful result stays valid for five minutes. A `null` value skips the check.

## Label hosts

The client accepts label URLs only from the Balíkobot label hosts, or from the
base URL origin for a loopback test server. The default allowlist accepts every
`https` URL on `balikobot.cz` or a subdomain. Set `BalikobotConfig.LabelHosts`
to replace the default allowlist with other hosts. A leading dot selects a
subdomain suffix match. It does not match the bare domain.

## Batch labels

`DownloadBatchLabelsAsync` requests fresh labels for one or more packages and
downloads the label body in one step. A single package id returns a PDF or ZPL
body; several package ids return a ZIP archive. The method uses the label host
allowlist and the fixed 4 MiB label limit, and it accepts 1 to 1000 package ids
per request.

```csharp
var labels = await client.DownloadBatchLabelsAsync(CarrierCode.PPL, [result.PackageId, secondPackageId]);
await File.WriteAllBytesAsync(labels.MediaType == "application/zip" ? "labels.zip" : "label.pdf", labels.Bytes);
```

## Streaming labels

`DownloadLabelToAsync` and `DownloadBatchLabelsToAsync` stream a label body into
a destination stream instead of returning a byte array. They keep every safety
property of the buffered calls: the label host allowlist, the declared media
type, the PDF, ZPL and ZIP magic prefix check and the fixed 4 MiB label limit.
The host allowlist and the prefix check run before the first byte reaches the
destination, and the body stops at the limit while it is streamed.

```csharp
await using var file = File.Create("label.pdf");
var download = await client.DownloadLabelToAsync(labelUrl, file);
Console.WriteLine($"{download.Filename} ({download.MediaType})");
```

The methods return a `LabelDownload` with the body file name and the declared
media type. The file name comes from the `Content-Disposition` header, from the
last path segment of the label URL or from the media type, and it never
contains a path separator or a control character.

A rejected host or prefix writes nothing. A cap violation or a mid-stream
failure can leave partial output, so use `DownloadLabelAsync` or
`DownloadBatchLabelsAsync` when the output must be all-or-nothing. A failure of
the destination is reported as a `BalikobotException` with
`BalikobotError.Write`; its `InnerException` holds the destination failure.

## Tracking webhooks

`ParseTrackingNotifications` turns the body of a Balíkobot tracking webhook
into typed notifications. It accepts a single JSON object or an array of
objects. Every entry must identify the package through `package_id`, `eid` or
`carrier_id` and carry a decimal `status_id` or `status_id_v2` together with a
status description in `name` or `status_text`. A malformed body or a missing
required field throws a `BalikobotException` with `BalikobotError.InvalidResponse`.

```csharp
var notifications = BalikobotClient.ParseTrackingNotifications(body);
foreach (var notification in notifications)
{
    Console.WriteLine($"{notification.CarrierId}: {notification.StatusId} {notification.StatusText}");
}
```

## Parity notes

The library follows the Go reference client with a few accepted differences:

- Cancellation propagates as `OperationCanceledException`. The library does not
  wrap it in a `BalikobotException`.
- JSON property matching is case-sensitive.
- The transport uses the platform defaults. It sets no connection attempt cap
  and no minimum TLS version.
- The test suite is minimal. The tests cover the mapping rules with local HTTP
  servers. They do not cover every provider answer.

## Releasing

The package publishes with NuGet Trusted Publishing. The repository stores no
API key.

One-time setup on nuget.org:

1. Sign in to nuget.org.
2. Open Trusted Publishing.
3. Add a policy with these values:
   - Package owner: your account
   - Repository owner: `M1chlCZ`
   - Repository: `balikobot-dotnet`
   - Workflow file: `publish.yml`
   - Environment: empty

One-time setup in GitHub:

1. Open the repository settings.
2. Select Secrets and variables, then Actions, then the Variables tab.
3. Add the repository variable `NUGET_USER` with your nuget.org username.

To publish a release:

1. Create a GitHub release with a tag, for example `v0.1.0`.
2. The `publish` workflow builds, tests, packs, and pushes the package.

You can also run the `publish` workflow manually from the Actions tab.

## Development

Run the checks from the repository root:

```sh
dotnet build -c Release -warnaserror
dotnet test -c Release
```

The tests use local HTTP servers. They use no real credentials and no external
network.

## License

MIT. See [LICENSE](LICENSE).
