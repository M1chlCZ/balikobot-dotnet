using System.Net;
using System.Text;
using System.Text.Json;
using Balikobot.Codes;

namespace Balikobot;

/// <summary>A Balíkobot API v2 client. Every method is safe for concurrent use except <see cref="Dispose"/>.</summary>
public sealed class BalikobotClient : IDisposable
{
    private const int UserLimit = 100;
    private const int ApiKeyLimit = 4096;
    private const int MaxResponseBytesLimit = 1 << 30;
    private static readonly char[] HostSeparators = ['/', '\\', '@', '?', '#'];
    private static readonly TimeSpan AccountModeCacheTtl = TimeSpan.FromMinutes(5);

    private readonly bool _ownsHttpClient;
    private readonly SemaphoreSlim _accountModeLock = new(1, 1);
    private long _accountVerifiedAtTicks;
    private bool _disposed;

    /// <summary>Initializes a client from the configuration.</summary>
    /// <param name="config">The client configuration.</param>
    /// <exception cref="BalikobotException">The configuration is invalid.</exception>
    public BalikobotClient(BalikobotConfig config)
    {
        var user = (config.User ?? string.Empty).Trim();
        if (user.Length == 0 || Encoding.UTF8.GetByteCount(user) > UserLimit)
        {
            throw new BalikobotException(
                BalikobotError.Config,
                "balikobot: invalid configuration: user is required and limited to 100 bytes");
        }

        if (config.ApiKey is null ||
            config.ApiKey.Length == 0 ||
            Encoding.UTF8.GetByteCount(config.ApiKey) > ApiKeyLimit)
        {
            throw new BalikobotException(
                BalikobotError.Config,
                "balikobot: invalid configuration: API key is required and limited to 4096 bytes");
        }

        if (config.Timeout < TimeSpan.Zero)
        {
            throw new BalikobotException(
                BalikobotError.Config,
                "balikobot: invalid configuration: timeout must not be negative");
        }

        if (config.MaxResponseBytes < 0 || config.MaxResponseBytes > MaxResponseBytesLimit)
        {
            throw new BalikobotException(
                BalikobotError.Config,
                "balikobot: invalid configuration: response limit must be between 0 and 1073741824 bytes");
        }

        var (baseUrl, origin, loopback) = Wire.ResolveBaseUrl(config.BaseUrl);
        var labelHosts = NormalizeLabelHosts(config.LabelHosts);
        var timeout = config.Timeout == TimeSpan.Zero ? BalikobotConfig.DefaultTimeout : config.Timeout;

        if (config.HttpClient is { } injected)
        {
            Transport = injected;
        }
        else
        {
            Transport = new HttpClient(
                new HttpClientHandler
                {
                    AllowAutoRedirect = false,
                    AutomaticDecompression = DecompressionMethods.All,
                },
                disposeHandler: true)
            {
                Timeout = timeout,
            };
            _ownsHttpClient = true;
        }

        BaseUrl = baseUrl;
        Origin = origin;
        Loopback = loopback;
        MaxResponseBytes = config.MaxResponseBytes == 0
            ? BalikobotConfig.DefaultMaxResponseBytes
            : config.MaxResponseBytes;
        LabelHosts = labelHosts;
        LiveAccount = config.LiveAccount;
        Authorization = "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes(user + ":" + config.ApiKey));
    }

    internal HttpClient Transport { get; }

    internal string BaseUrl { get; }

    internal string Authorization { get; }

    internal string Origin { get; }

    internal bool Loopback { get; }

    internal int MaxResponseBytes { get; }

    internal IReadOnlyList<string> LabelHosts { get; }

    internal bool? LiveAccount { get; }

    /// <summary>Releases the owned HTTP client. A caller-owned client is left untouched.</summary>
    /// <remarks>
    /// The method disposes only the client that this instance created. The client from
    /// <see cref="BalikobotConfig.HttpClient"/> belongs to the caller; this method never disposes it.
    /// After this call the instance must not be used again: a request that needs the disposed owned
    /// transport throws <see cref="ObjectDisposedException"/>.
    /// </remarks>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (_ownsHttpClient)
        {
            Transport.Dispose();
        }
    }

    /// <summary>Gets the branches of one carrier service in one country.</summary>
    /// <param name="carrier">The carrier code.</param>
    /// <param name="service">The carrier service code, 1 to 16 ASCII letters or digits.</param>
    /// <param name="country">The country code.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The branches offered by the carrier, filtered to the requested country when the route needs it.</returns>
    /// <exception cref="BalikobotException">
    /// The request is invalid (<see cref="BalikobotError.InvalidRequest"/>), the provider is
    /// temporarily unavailable (<see cref="BalikobotError.Unavailable"/>), or the provider answer
    /// violates the protocol (<see cref="BalikobotError.InvalidResponse"/>).
    /// </exception>
    public async Task<IReadOnlyList<Branch>> BranchesAsync(
        CarrierCode carrier,
        string service,
        CountryCode country,
        CancellationToken cancellationToken = default)
    {
        if (carrier.Value is not { } carrierCode ||
            !CarrierCode.IsValid(carrierCode) ||
            service is null ||
            !ShipmentWire.ValidService(service) ||
            country.Value is not { } countryCode ||
            !CountryCode.IsValid(countryCode))
        {
            throw new BalikobotException(BalikobotError.InvalidRequest, "balikobot: invalid request");
        }

        var (path, filterCountry) = BranchWire.BranchesPath(carrier, service, country);

        RawResponse response;
        try
        {
            response = await Wire.RequestAsync(this, HttpMethod.Get, path, null, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (RequestFailureException)
        {
            throw new BalikobotException(BalikobotError.Unavailable, "balikobot: temporarily unavailable");
        }

        if (response.Status == 429 || response.Status >= 500)
        {
            throw new BalikobotException(BalikobotError.Unavailable, "balikobot: temporarily unavailable");
        }

        if (response.Status != 200 ||
            !Wire.IsJson(response) ||
            !BranchWire.TryDecode(response.Body, out var status, out var decoded))
        {
            throw new BalikobotException(BalikobotError.InvalidResponse, "balikobot: invalid provider response");
        }

        if (status is 426 or 503)
        {
            throw new BalikobotException(BalikobotError.Unavailable, "balikobot: temporarily unavailable");
        }

        if (status != 200)
        {
            throw new BalikobotException(BalikobotError.InvalidResponse, "balikobot: invalid provider response");
        }

        var branches = new List<Branch>(decoded.Count);
        foreach (var branch in decoded)
        {
            if (filterCountry && branch.Country.Value is { Length: > 0 } && branch.Country != country)
            {
                continue;
            }

            branches.Add(branch);
        }

        return branches;
    }

    /// <summary>Derives the branch id that ADD expects from a stored branch of a carrier. Česká pošta service 10 (Balík na poštu) requires the real branch id since 2027-01-01; its other services and Slovenská pošta use the branch ZIP without spaces. The Uloženka CP_NP service does the same. PPL strips the KM prefix, and every other carrier uses the stored branch id unchanged.</summary>
    /// <param name="carrier">The carrier code.</param>
    /// <param name="service">The carrier service code.</param>
    /// <param name="branchId">The stored branch identifier.</param>
    /// <param name="branchZip">The stored branch postal code.</param>
    /// <returns>The branch id for the ADD request.</returns>
    public static string ResolveBranchId(CarrierCode carrier, string service, string branchId, string branchZip)
    {
        var id = branchId ?? string.Empty;
        var zip = branchZip ?? string.Empty;
        if (carrier == CarrierCode.CP)
        {
            return service == "10"
                ? id
                : zip.Replace(" ", string.Empty, StringComparison.Ordinal);
        }

        if (carrier == CarrierCode.SP)
        {
            return zip.Replace(" ", string.Empty, StringComparison.Ordinal);
        }

        if (carrier == CarrierCode.ULOZENKA)
        {
            return service == "CP_NP"
                ? zip.Replace(" ", string.Empty, StringComparison.Ordinal)
                : id;
        }

        if (carrier == CarrierCode.PPL)
        {
            return id.StartsWith("KM", StringComparison.Ordinal) ? id[2..] : id;
        }

        return id;
    }

    /// <summary>Parses the JSON body of a Balíkobot tracking webhook and returns one notification per status change. The body can be a single notification object or an array of objects; an empty array returns an empty result. Every entry must identify the package through <c>package_id</c>, <c>eid</c> or <c>carrier_id</c> and carry a decimal <c>status_id</c> or <c>status_id_v2</c> together with a status description in <c>name</c> or <c>status_text</c>.</summary>
    /// <param name="body">The raw webhook body.</param>
    /// <returns>The parsed notifications, in body order.</returns>
    /// <exception cref="BalikobotException">
    /// The body is empty, malformed or misses a required field, or the array holds more than
    /// 1000 entries (<see cref="BalikobotError.InvalidResponse"/>).
    /// </exception>
    public static IReadOnlyList<TrackingNotification> ParseTrackingNotifications(byte[] body)
    {
        if (!WebhookWire.TryParseNotifications(body, out var notifications))
        {
            throw ShipmentWire.Error(BalikobotError.InvalidResponse);
        }

        return notifications;
    }

    /// <summary>Adds one package with the ADD method. ADD is idempotent on the external reference: a repeated request with an already stored EID returns status 208 together with the original record.</summary>
    /// <param name="carrier">The carrier code.</param>
    /// <param name="request">The package to add.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The accepted package record.</returns>
    /// <exception cref="BalikobotException">
    /// The request is invalid (<see cref="BalikobotError.InvalidRequest"/>), the provider permanently
    /// rejected the data (<see cref="BalikobotError.Rejected"/>), the provider is temporarily unavailable
    /// (<see cref="BalikobotError.Unavailable"/>), the provider answer violates the protocol
    /// (<see cref="BalikobotError.InvalidResponse"/>), or the request outcome is unknown
    /// (<see cref="BalikobotError.Ambiguous"/>).
    /// </exception>
    public async Task<AddPackageResult> AddPackageAsync(
        CarrierCode carrier,
        AddPackageRequest request,
        CancellationToken cancellationToken = default)
    {
        if (carrier.Value is not { } carrierCode ||
            !CarrierCode.IsValid(carrierCode) ||
            !ShipmentWire.ValidAddRequest(request))
        {
            throw ShipmentWire.Error(BalikobotError.InvalidRequest);
        }

        var normalized = request with
        {
            RecName = EmptyToNull(request.RecName),
            RecFirm = EmptyToNull(request.RecFirm),
            RecPhone = EmptyToNull(request.RecPhone),
            RecEmail = EmptyToNull(request.RecEmail),
            BranchId = EmptyToNull(request.BranchId),
        };

        RawResponse response;
        try
        {
            response = await Wire.RequestAsync(
                this,
                HttpMethod.Post,
                "/" + carrierCode + "/add",
                new { packages = new[] { normalized } },
                cancellationToken,
                readErrorBody: true).ConfigureAwait(false);
        }
        catch (RequestFailureException exception)
        {
            throw ShipmentWire.Error(exception.Kind is RequestFailureKind.ConnectionRefusedOrDns
                or RequestFailureKind.AccountUnverified
                ? BalikobotError.Unavailable
                : BalikobotError.Ambiguous);
        }

        var json = Wire.IsJson(response);
        var statusError = response.Status switch
        {
            429 => ShipmentWire.Unavailable(Wire.RetryAfter(response)),
            >= 500 => ShipmentWire.Error(BalikobotError.Unavailable),
            not 200 => ShipmentWire.Error(response.Status is >= 200 and < 300
                ? BalikobotError.Ambiguous
                : response.Status is >= 400 and < 500
                    ? BalikobotError.Rejected
                    : BalikobotError.InvalidResponse),
            _ when !json => ShipmentWire.Error(BalikobotError.Ambiguous),
            _ => null,
        };
        if (statusError is not null)
        {
            if (response.Status is < 400 or >= 600 || !json)
            {
                throw statusError;
            }

            if (ShipmentWire.TryDecodeAddOutage(response.Body, request.Eid))
            {
                throw ShipmentWire.Error(BalikobotError.CarrierOutage);
            }

            throw statusError;
        }

        AddPackageResult? result = null;
        BalikobotException? decodeError = null;
        try
        {
            result = DecodeAddPackage(response.Body, request.Eid);
        }
        catch (BalikobotException exception)
        {
            decodeError = exception;
        }

        if (result is not null)
        {
            return result;
        }

        if (ShipmentWire.TryDecodeAddOutage(response.Body, request.Eid))
        {
            throw ShipmentWire.Error(BalikobotError.CarrierOutage);
        }

        throw decodeError!;
    }

    private AddPackageResult DecodeAddPackage(byte[] body, string requestEid)
    {
        if (!ShipmentWire.TryDecodeAdd(body, out var status, out var packages) ||
            status is null)
        {
            throw ShipmentWire.Error(BalikobotError.Ambiguous);
        }

        if (ShipmentWire.TopLevelStatusError(status.Value) is { } topError)
        {
            throw ShipmentWire.Error(topError == BalikobotError.InvalidResponse
                ? BalikobotError.Ambiguous
                : topError);
        }

        if (packages.Count != 1 || packages[0].Eid != requestEid)
        {
            throw ShipmentWire.Error(BalikobotError.Ambiguous);
        }

        var entry = packages[0];
        if (entry.Status is null)
        {
            throw ShipmentWire.Error(BalikobotError.Ambiguous);
        }

        switch (entry.Status.Value)
        {
            case 200 or 208:
                if (entry.PackageId is null ||
                    entry.CarrierId.Length == 0 ||
                    !ShipmentWire.ValidField(entry.CarrierId, ShipmentWire.IdentifierLimit) ||
                    !Wire.ValidLabelUrl(this, entry.LabelUrl))
                {
                    throw ShipmentWire.Error(BalikobotError.Ambiguous);
                }

                return new AddPackageResult
                {
                    PackageId = entry.PackageId,
                    CarrierId = entry.CarrierId,
                    LabelUrl = entry.LabelUrl,
                };
            case 426 or 503:
                throw ShipmentWire.Error(BalikobotError.Unavailable);
            case 400 or 403 or 404 or 405 or 406 or 409 or 413 or 423 or 501:
                throw ShipmentWire.Error(BalikobotError.Rejected);
            default:
                throw ShipmentWire.Error(BalikobotError.Ambiguous);
        }
    }

    /// <summary>Lists the packages of a carrier that have not been closed by ORDER yet.</summary>
    /// <param name="carrier">The carrier code.</param>
    /// <param name="matchEid">The external reference whose integrity is required for reconciliation. The client skips a malformed entry with a different EID, while a malformed matching entry fails the call.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The open packages of the carrier.</returns>
    /// <exception cref="BalikobotException">
    /// The request is invalid (<see cref="BalikobotError.InvalidRequest"/>), the provider permanently
    /// rejected the request (<see cref="BalikobotError.Rejected"/>), the provider is temporarily
    /// unavailable (<see cref="BalikobotError.Unavailable"/>), the provider answer violates the protocol
    /// (<see cref="BalikobotError.InvalidResponse"/>), or the request outcome is unknown
    /// (<see cref="BalikobotError.Ambiguous"/>).
    /// </exception>
    public async Task<IReadOnlyList<OverviewPackage>> OverviewAsync(
        CarrierCode carrier,
        string matchEid,
        CancellationToken cancellationToken = default)
    {
        if (carrier.Value is not { } carrierCode || !CarrierCode.IsValid(carrierCode))
        {
            throw ShipmentWire.Error(BalikobotError.InvalidRequest);
        }

        RawResponse response;
        try
        {
            response = await Wire.RequestAsync(
                this,
                HttpMethod.Get,
                "/" + carrierCode + "/overview",
                null,
                cancellationToken).ConfigureAwait(false);
        }
        catch (RequestFailureException exception)
        {
            throw ShipmentWire.Error(exception.Kind is RequestFailureKind.ConnectionRefusedOrDns
                or RequestFailureKind.AccountUnverified
                ? BalikobotError.Unavailable
                : BalikobotError.Ambiguous);
        }

        if (response.Status == 429)
        {
            throw ShipmentWire.Unavailable(Wire.RetryAfter(response));
        }

        if (response.Status >= 500)
        {
            throw ShipmentWire.Error(BalikobotError.Unavailable);
        }

        if (response.Status != 200 ||
            !Wire.IsJson(response) ||
            !ShipmentWire.TryDecodeOverview(
                response.Body,
                out var status,
                out var hasPackages,
                out var packages))
        {
            throw ShipmentWire.Error(response.Status is >= 400 and < 500
                ? BalikobotError.Rejected
                : BalikobotError.InvalidResponse);
        }

        if (status is { } value && ShipmentWire.TopLevelStatusError(value) is { } topError)
        {
            throw ShipmentWire.Error(topError);
        }

        if (!hasPackages)
        {
            throw ShipmentWire.Error(BalikobotError.InvalidResponse);
        }

        var result = new List<OverviewPackage>(packages.Count);
        foreach (var entry in packages)
        {
            if (entry.Eid.Length > 0 &&
                entry.PackageId is not null &&
                entry.CarrierId.Length > 0 &&
                ShipmentWire.ValidField(entry.CarrierId, ShipmentWire.IdentifierLimit) &&
                Wire.ValidLabelUrl(this, entry.LabelUrl))
            {
                result.Add(new OverviewPackage
                {
                    Eid = entry.Eid,
                    PackageId = entry.PackageId,
                    CarrierId = entry.CarrierId,
                    LabelUrl = entry.LabelUrl,
                });
                continue;
            }

            if (entry.Eid == matchEid)
            {
                throw ShipmentWire.Error(BalikobotError.InvalidResponse);
            }
        }

        return result;
    }

    /// <summary>Asks for a fresh aggregate label URL of one package that has not entered ORDER yet.</summary>
    /// <param name="carrier">The carrier code.</param>
    /// <param name="packageId">The Balíkobot package reference.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The provider label URL.</returns>
    /// <exception cref="BalikobotException">
    /// The request is invalid (<see cref="BalikobotError.InvalidRequest"/>), the provider permanently
    /// rejected the request (<see cref="BalikobotError.Rejected"/>), the provider is temporarily
    /// unavailable (<see cref="BalikobotError.Unavailable"/>), or the provider answer violates the
    /// protocol (<see cref="BalikobotError.InvalidResponse"/>).
    /// </exception>
    public async Task<string> LabelsAsync(
        CarrierCode carrier,
        string packageId,
        CancellationToken cancellationToken = default)
    {
        if (carrier.Value is not { } carrierCode ||
            !CarrierCode.IsValid(carrierCode) ||
            packageId is null ||
            !ShipmentWire.ValidPackageId(packageId))
        {
            throw ShipmentWire.Error(BalikobotError.InvalidRequest);
        }

        RawResponse response;
        try
        {
            response = await Wire.RequestAsync(
                this,
                HttpMethod.Post,
                "/" + carrierCode + "/labels",
                new { package_ids = new[] { packageId } },
                cancellationToken).ConfigureAwait(false);
        }
        catch (RequestFailureException)
        {
            throw ShipmentWire.Error(BalikobotError.Unavailable);
        }

        if (ShipmentWire.LabelLookupStatus(response) is { } statusError)
        {
            throw statusError;
        }

        if (!ShipmentWire.TryDecodeLabels(response.Body, out var status, out var labelUrl) || status is null)
        {
            throw ShipmentWire.Error(BalikobotError.InvalidResponse);
        }

        if (ShipmentWire.TopLevelStatusError(status.Value) is { } topError)
        {
            throw ShipmentWire.Error(topError);
        }

        if (!Wire.ValidLabelUrl(this, labelUrl))
        {
            throw ShipmentWire.Error(BalikobotError.InvalidResponse);
        }

        return labelUrl;
    }

    /// <summary>Retrieves the label URL of an already closed ORDER. The client accepts the URL only when the response confirms both the requested order id and the membership of the requested package id.</summary>
    /// <param name="carrier">The carrier code.</param>
    /// <param name="orderId">The ORDER reference.</param>
    /// <param name="packageId">The Balíkobot package reference.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The provider label URL.</returns>
    /// <exception cref="BalikobotException">
    /// The request is invalid (<see cref="BalikobotError.InvalidRequest"/>), the provider permanently
    /// rejected the request (<see cref="BalikobotError.Rejected"/>), the provider is temporarily
    /// unavailable (<see cref="BalikobotError.Unavailable"/>), or the provider answer violates the
    /// protocol (<see cref="BalikobotError.InvalidResponse"/>).
    /// </exception>
    public async Task<string> OrderViewLabelsAsync(
        CarrierCode carrier,
        string orderId,
        string packageId,
        CancellationToken cancellationToken = default)
    {
        if (carrier.Value is not { } carrierCode ||
            !CarrierCode.IsValid(carrierCode) ||
            orderId is null ||
            !ShipmentWire.ValidPackageId(orderId) ||
            packageId is null ||
            !ShipmentWire.ValidPackageId(packageId))
        {
            throw ShipmentWire.Error(BalikobotError.InvalidRequest);
        }

        RawResponse response;
        try
        {
            response = await Wire.RequestAsync(
                this,
                HttpMethod.Get,
                "/" + carrierCode + "/orderview/" + Uri.EscapeDataString(orderId),
                null,
                cancellationToken).ConfigureAwait(false);
        }
        catch (RequestFailureException)
        {
            throw ShipmentWire.Error(BalikobotError.Unavailable);
        }

        if (ShipmentWire.LabelLookupStatus(response) is { } statusError)
        {
            throw statusError;
        }

        if (!ShipmentWire.TryDecodeOrderView(
                response.Body,
                out var status,
                out var responseOrderId,
                out var packageIds,
                out var labelUrl))
        {
            throw ShipmentWire.Error(BalikobotError.InvalidResponse);
        }

        if (status is { } value && ShipmentWire.TopLevelStatusError(value) is { } topError)
        {
            throw ShipmentWire.Error(topError);
        }

        if (responseOrderId != orderId ||
            !packageIds.Contains(packageId, StringComparer.Ordinal) ||
            !Wire.ValidLabelUrl(this, labelUrl))
        {
            throw ShipmentWire.Error(BalikobotError.InvalidResponse);
        }

        return labelUrl;
    }

    /// <summary>Fetches a provider label URL server to server. The client reads the body once with a hard byte limit and validates it against the declared label media type.</summary>
    /// <param name="labelUrl">The provider label URL.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The downloaded label.</returns>
    /// <exception cref="BalikobotException">
    /// The request is invalid (<see cref="BalikobotError.InvalidRequest"/>), the provider permanently
    /// rejected the request (<see cref="BalikobotError.Rejected"/>), the provider is temporarily
    /// unavailable (<see cref="BalikobotError.Unavailable"/>), or the provider answer violates the
    /// protocol (<see cref="BalikobotError.InvalidResponse"/>).
    /// </exception>
    public async Task<DownloadedLabel> DownloadLabelAsync(
        string labelUrl,
        CancellationToken cancellationToken = default)
    {
        if (labelUrl is null || !Wire.ValidLabelUrl(this, labelUrl))
        {
            throw ShipmentWire.Error(BalikobotError.InvalidRequest);
        }

        return await ShipmentWire.DownloadLabelAsync(this, labelUrl, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Streams the body of a provider label URL into a destination stream and returns the file name and the declared media type of the body.</summary>
    /// <remarks>
    /// The label URL must pass the label host allowlist before the client sends the request. The body
    /// must declare a PDF or ZPL media type and start with the matching magic prefix, which the client
    /// validates before the first byte reaches the destination. The body stops at the fixed 4 MiB label
    /// limit. A rejected host, media type or prefix writes nothing. A cap violation or a mid-stream
    /// failure can leave partial output, so use <see cref="DownloadLabelAsync"/> when the output must be
    /// all-or-nothing. A destination failure is reported as <see cref="BalikobotError.Write"/>.
    /// </remarks>
    /// <param name="labelUrl">The provider label URL.</param>
    /// <param name="destination">The writable stream that receives the body.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The file name and the declared media type of the streamed label.</returns>
    /// <exception cref="BalikobotException">
    /// The request is invalid (<see cref="BalikobotError.InvalidRequest"/>), the provider permanently
    /// rejected the request (<see cref="BalikobotError.Rejected"/>), the provider is temporarily
    /// unavailable (<see cref="BalikobotError.Unavailable"/>), the provider answer violates the protocol
    /// (<see cref="BalikobotError.InvalidResponse"/>), or the destination failed
    /// (<see cref="BalikobotError.Write"/>).
    /// </exception>
    public async Task<LabelDownload> DownloadLabelToAsync(
        string labelUrl,
        Stream destination,
        CancellationToken cancellationToken = default)
    {
        if (labelUrl is null ||
            destination is null ||
            !destination.CanWrite ||
            !Wire.ValidLabelUrl(this, labelUrl))
        {
            throw ShipmentWire.Error(BalikobotError.InvalidRequest);
        }

        return await ShipmentWire
            .StreamLabelAsync(this, labelUrl, false, destination, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>Requests fresh labels of one or more packages that have not entered ORDER yet and downloads them in one step. A single package id returns a PDF or ZPL body; several package ids return a ZIP archive. The client accepts 1 to 1000 package ids per request and applies the label host allowlist and the fixed 4 MiB label limit.</summary>
    /// <param name="carrier">The carrier code.</param>
    /// <param name="packageIds">The Balíkobot package references, 1 to 1000 entries.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The downloaded label or archive.</returns>
    /// <exception cref="BalikobotException">
    /// The request is invalid (<see cref="BalikobotError.InvalidRequest"/>), the provider permanently
    /// rejected the request (<see cref="BalikobotError.Rejected"/>), the provider is temporarily
    /// unavailable (<see cref="BalikobotError.Unavailable"/>), or the provider answer violates the
    /// protocol (<see cref="BalikobotError.InvalidResponse"/>).
    /// </exception>
    public async Task<DownloadedLabel> DownloadBatchLabelsAsync(
        CarrierCode carrier,
        IReadOnlyList<string> packageIds,
        CancellationToken cancellationToken = default)
    {
        var labelUrl = await RequestBatchLabelUrlAsync(carrier, packageIds, cancellationToken)
            .ConfigureAwait(false);
        return await ShipmentWire
            .FetchLabelAsync(this, labelUrl, packageIds.Count > 1, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>Requests fresh labels of one or more packages that have not entered ORDER yet and streams them into a destination stream. A single package id returns a PDF or ZPL body; several package ids return a ZIP archive. The client accepts 1 to 1000 package ids per request and applies the label host allowlist, the magic prefix check and the fixed 4 MiB label limit.</summary>
    /// <remarks>
    /// The label host allowlist and the magic prefix check run before the first byte reaches the
    /// destination, and the body stops at the fixed 4 MiB label limit. A rejected host, media type or
    /// prefix writes nothing. A cap violation or a mid-stream failure can leave partial output, so use
    /// <see cref="DownloadBatchLabelsAsync"/> when the output must be all-or-nothing. A destination
    /// failure is reported as <see cref="BalikobotError.Write"/>.
    /// </remarks>
    /// <param name="carrier">The carrier code.</param>
    /// <param name="packageIds">The Balíkobot package references, 1 to 1000 entries.</param>
    /// <param name="destination">The writable stream that receives the body.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The file name and the declared media type of the streamed label or archive.</returns>
    /// <exception cref="BalikobotException">
    /// The request is invalid (<see cref="BalikobotError.InvalidRequest"/>), the provider permanently
    /// rejected the request (<see cref="BalikobotError.Rejected"/>), the provider is temporarily
    /// unavailable (<see cref="BalikobotError.Unavailable"/>), the provider answer violates the protocol
    /// (<see cref="BalikobotError.InvalidResponse"/>), or the destination failed
    /// (<see cref="BalikobotError.Write"/>).
    /// </exception>
    public async Task<LabelDownload> DownloadBatchLabelsToAsync(
        CarrierCode carrier,
        IReadOnlyList<string> packageIds,
        Stream destination,
        CancellationToken cancellationToken = default)
    {
        if (destination is null || !destination.CanWrite)
        {
            throw ShipmentWire.Error(BalikobotError.InvalidRequest);
        }

        var labelUrl = await RequestBatchLabelUrlAsync(carrier, packageIds, cancellationToken)
            .ConfigureAwait(false);
        return await ShipmentWire
            .StreamLabelAsync(this, labelUrl, packageIds.Count > 1, destination, cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task<string> RequestBatchLabelUrlAsync(
        CarrierCode carrier,
        IReadOnlyList<string> packageIds,
        CancellationToken cancellationToken)
    {
        if (carrier.Value is not { } carrierCode ||
            !CarrierCode.IsValid(carrierCode) ||
            packageIds is null ||
            packageIds.Count is < 1 or > ShipmentWire.LabelsPackageLimit)
        {
            throw ShipmentWire.Error(BalikobotError.InvalidRequest);
        }

        foreach (var packageId in packageIds)
        {
            if (packageId is null || !ShipmentWire.ValidPackageId(packageId))
            {
                throw ShipmentWire.Error(BalikobotError.InvalidRequest);
            }
        }

        RawResponse response;
        try
        {
            response = await Wire.RequestAsync(
                this,
                HttpMethod.Post,
                "/" + carrierCode + "/labels",
                new { package_ids = packageIds },
                cancellationToken).ConfigureAwait(false);
        }
        catch (RequestFailureException)
        {
            throw ShipmentWire.Error(BalikobotError.Unavailable);
        }

        if (ShipmentWire.LabelLookupStatus(response) is { } statusError)
        {
            throw statusError;
        }

        if (!ShipmentWire.TryDecodeLabels(response.Body, out var status, out var labelUrl) || status is null)
        {
            throw ShipmentWire.Error(BalikobotError.InvalidResponse);
        }

        if (ShipmentWire.TopLevelStatusError(status.Value) is { } topError)
        {
            throw ShipmentWire.Error(topError);
        }

        if (!Wire.ValidLabelUrl(this, labelUrl))
        {
            throw ShipmentWire.Error(BalikobotError.InvalidResponse);
        }

        return labelUrl;
    }

    /// <summary>Gets the latest provider tracking status of one package. The call is read-only, so transport failures are safe to retry.</summary>
    /// <param name="carrier">The carrier code.</param>
    /// <param name="carrierId">The carrier tracking number.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The raw provider status.</returns>
    /// <exception cref="BalikobotException">
    /// The request is invalid (<see cref="BalikobotError.InvalidRequest"/>), the provider has no tracking
    /// data yet (<see cref="BalikobotError.NotFound"/>), the provider permanently rejected the request
    /// (<see cref="BalikobotError.Rejected"/>), the provider is temporarily unavailable
    /// (<see cref="BalikobotError.Unavailable"/>), or the provider answer violates the protocol
    /// (<see cref="BalikobotError.InvalidResponse"/>).
    /// </exception>
    public async Task<TrackStatusResult> TrackStatusAsync(
        CarrierCode carrier,
        string carrierId,
        CancellationToken cancellationToken = default)
    {
        if (carrier.Value is not { } carrierCode ||
            !CarrierCode.IsValid(carrierCode) ||
            carrierId is null ||
            !ShipmentWire.ValidPackageId(carrierId))
        {
            throw ShipmentWire.Error(BalikobotError.InvalidRequest);
        }

        RawResponse response;
        try
        {
            response = await Wire.RequestAsync(
                this,
                HttpMethod.Post,
                "/" + carrierCode + "/trackstatus",
                new { carrier_ids = new[] { carrierId } },
                cancellationToken).ConfigureAwait(false);
        }
        catch (RequestFailureException)
        {
            throw ShipmentWire.Error(BalikobotError.Unavailable);
        }

        if (TrackingWire.TrackHttpStatus(response) is { } statusError)
        {
            throw statusError;
        }

        if (!TrackingWire.TryDecodeTrackStatus(response.Body, out var status, out var packages))
        {
            throw ShipmentWire.Error(BalikobotError.InvalidResponse);
        }

        if (status is { } topStatus)
        {
            switch (topStatus)
            {
                case 200:
                    break;
                case 426 or 503:
                    throw ShipmentWire.Error(BalikobotError.Unavailable);
                case 404:
                    throw ShipmentWire.Error(BalikobotError.NotFound);
                default:
                    throw ShipmentWire.Error(BalikobotError.InvalidResponse);
            }
        }

        if (packages.Count != 1 || packages[0].CarrierId != carrierId)
        {
            throw ShipmentWire.Error(BalikobotError.InvalidResponse);
        }

        var entry = packages[0];
        if (entry.Status is null && (status is null || entry.Name.Length == 0))
        {
            throw ShipmentWire.Error(BalikobotError.InvalidResponse);
        }

        var effectiveStatus = entry.Status;
        if (effectiveStatus is null)
        {
            effectiveStatus = status;
        }

        switch (effectiveStatus)
        {
            case 200:
                var id = entry.StatusIdV2.Set ? entry.StatusIdV2 : entry.StatusId;
                var description = entry.Name.Length > 0 ? entry.Name : entry.StatusText;
                if (!id.Set || description.Length == 0 ||
                    !ShipmentWire.ValidField(description, TrackingWire.DescriptionLimit))
                {
                    throw ShipmentWire.Error(BalikobotError.InvalidResponse);
                }

                return new TrackStatusResult { StatusId = id.Raw, StatusText = description };
            case 404:
                throw ShipmentWire.Error(BalikobotError.NotFound);
            case 426 or 503:
                throw ShipmentWire.Error(BalikobotError.Unavailable);
            case 400 or 403 or 405 or 406 or 409 or 413 or 423:
                throw ShipmentWire.Error(BalikobotError.Rejected);
            default:
                throw ShipmentWire.Error(BalikobotError.InvalidResponse);
        }
    }

    /// <summary>Hands one package over to the carrier batch with the ORDER method. ORDER is idempotent on package ids: a repeated closure of the same dataset returns status 208 with the original order id. An idempotent retry after an ambiguous answer replays the original record instead of closing the package twice.</summary>
    /// <param name="carrier">The carrier code.</param>
    /// <param name="packageId">The Balíkobot package reference.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The provider batch reference.</returns>
    /// <exception cref="BalikobotException">
    /// The request is invalid (<see cref="BalikobotError.InvalidRequest"/>), the provider permanently
    /// rejected the request (<see cref="BalikobotError.Rejected"/>), the provider is temporarily
    /// unavailable (<see cref="BalikobotError.Unavailable"/>), or the request outcome is unknown
    /// (<see cref="BalikobotError.Ambiguous"/>).
    /// </exception>
    public async Task<OrderResult> OrderBatchAsync(
        CarrierCode carrier,
        string packageId,
        CancellationToken cancellationToken = default)
    {
        if (carrier.Value is not { } carrierCode ||
            !CarrierCode.IsValid(carrierCode) ||
            packageId is null ||
            !ShipmentWire.ValidPackageId(packageId))
        {
            throw ShipmentWire.Error(BalikobotError.InvalidRequest);
        }

        RawResponse response;
        try
        {
            response = await Wire.RequestAsync(
                this,
                HttpMethod.Post,
                "/" + carrierCode + "/order",
                new { package_ids = new[] { packageId } },
                cancellationToken).ConfigureAwait(false);
        }
        catch (RequestFailureException exception)
        {
            throw ShipmentWire.Error(exception.Kind is RequestFailureKind.ConnectionRefusedOrDns
                or RequestFailureKind.AccountUnverified
                ? BalikobotError.Unavailable
                : BalikobotError.Ambiguous);
        }

        if (response.Status == 429)
        {
            throw ShipmentWire.Unavailable(Wire.RetryAfter(response));
        }

        if (response.Status >= 500)
        {
            throw ShipmentWire.Error(BalikobotError.Unavailable);
        }

        if (response.Status != 200 || !Wire.IsJson(response))
        {
            throw ShipmentWire.Error(response.Status is >= 200 and < 300
                ? BalikobotError.Ambiguous
                : response.Status is >= 400 and < 500
                    ? BalikobotError.Rejected
                    : BalikobotError.InvalidResponse);
        }

        if (!TrackingWire.TryDecodeOrder(response.Body, out var status, out var orderId) || status is null)
        {
            throw ShipmentWire.Error(BalikobotError.Ambiguous);
        }

        switch (status.Value)
        {
            case 200 or 208:
                if (!ShipmentWire.ValidPackageId(orderId))
                {
                    throw ShipmentWire.Error(BalikobotError.Ambiguous);
                }

                return new OrderResult { OrderId = orderId };
            case 426 or 503:
                throw ShipmentWire.Error(BalikobotError.Unavailable);
            case 400 or 402 or 403 or 404 or 405 or 406 or 409 or 413 or 423:
                throw ShipmentWire.Error(BalikobotError.Rejected);
            default:
                throw ShipmentWire.Error(BalikobotError.Ambiguous);
        }
    }

    /// <summary>Drops one package that has not entered ORDER with the DROP method. A body status 404 means the package is already gone and the call succeeds. The caller must reconcile an ambiguous DROP answer through OVERVIEW before any retry.</summary>
    /// <param name="carrier">The carrier code.</param>
    /// <param name="packageId">The Balíkobot package reference.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <exception cref="BalikobotException">
    /// The request is invalid (<see cref="BalikobotError.InvalidRequest"/>), the provider permanently
    /// rejected the request (<see cref="BalikobotError.Rejected"/>), the provider is temporarily
    /// unavailable (<see cref="BalikobotError.Unavailable"/>), or the request outcome is unknown
    /// (<see cref="BalikobotError.Ambiguous"/>).
    /// </exception>
    public async Task DropPackageAsync(
        CarrierCode carrier,
        string packageId,
        CancellationToken cancellationToken = default)
    {
        if (carrier.Value is not { } carrierCode ||
            !CarrierCode.IsValid(carrierCode) ||
            packageId is null ||
            !ShipmentWire.ValidPackageId(packageId))
        {
            throw ShipmentWire.Error(BalikobotError.InvalidRequest);
        }

        RawResponse response;
        try
        {
            response = await Wire.RequestAsync(
                this,
                HttpMethod.Post,
                "/" + carrierCode + "/drop",
                new { package_ids = new[] { packageId } },
                cancellationToken).ConfigureAwait(false);
        }
        catch (RequestFailureException exception)
        {
            throw ShipmentWire.Error(exception.Kind is RequestFailureKind.ConnectionRefusedOrDns
                or RequestFailureKind.AccountUnverified
                ? BalikobotError.Unavailable
                : BalikobotError.Ambiguous);
        }

        if (response.Status == 429)
        {
            throw ShipmentWire.Unavailable(Wire.RetryAfter(response));
        }

        if (response.Status >= 500)
        {
            throw ShipmentWire.Error(BalikobotError.Unavailable);
        }

        if (response.Status != 200 || !Wire.IsJson(response))
        {
            throw ShipmentWire.Error(response.Status is >= 200 and < 300
                ? BalikobotError.Ambiguous
                : response.Status is >= 400 and < 500
                    ? BalikobotError.Rejected
                    : BalikobotError.InvalidResponse);
        }

        if (!TrackingWire.TryDecodeDrop(response.Body, out var status) || status is null)
        {
            throw ShipmentWire.Error(BalikobotError.Ambiguous);
        }

        switch (status.Value)
        {
            case 200 or 404:
                return;
            case 426 or 503:
                throw ShipmentWire.Error(BalikobotError.Unavailable);
            case 400 or 402 or 403 or 405 or 406 or 409 or 413 or 423:
                throw ShipmentWire.Error(BalikobotError.Rejected);
            default:
                throw ShipmentWire.Error(BalikobotError.Ambiguous);
        }
    }

    /// <summary>Books one physical collection with the ORDERPICKUP method, separately from the shipment data handover that ORDER performs. The call performs exactly one HTTP attempt. DPD and DPDCZ take the collection address from the carrier configuration; PPL also defaults its contact information to that configuration.</summary>
    /// <param name="carrier">The carrier code: DPD, DPDCZ or PPL.</param>
    /// <param name="request">The collection booking.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The confirmed collection booking.</returns>
    /// <exception cref="BalikobotException">
    /// The carrier or the data was rejected locally (<see cref="BalikobotError.Rejected"/>), the provider
    /// permanently rejected the booking (<see cref="BalikobotError.Rejected"/>), or the request outcome is
    /// unknown (<see cref="BalikobotError.Ambiguous"/>).
    /// </exception>
    public async Task<PickupResult> OrderPickupAsync(
        CarrierCode carrier,
        PickupRequest request,
        CancellationToken cancellationToken = default)
    {
        if (!PickupWire.ValidPickupRequest(carrier, request))
        {
            throw ShipmentWire.Error(BalikobotError.Rejected);
        }

        RawResponse response;
        try
        {
            response = await Wire.RequestAsync(
                this,
                HttpMethod.Post,
                "/" + carrier.Value + "/orderpickup",
                PickupWire.RequestBody(carrier, request),
                cancellationToken).ConfigureAwait(false);
        }
        catch (RequestFailureException exception)
        {
            throw ShipmentWire.Error(exception.Kind == RequestFailureKind.AccountUnverified
                ? BalikobotError.Rejected
                : BalikobotError.Ambiguous);
        }

        if (response.Status != 200)
        {
            throw PickupWire.PickupStatusError(response.Status);
        }

        if (!Wire.IsJson(response) ||
            !PickupWire.TryDecode(response.Body, out var status, out var providerId, out var confirmed) ||
            status is null)
        {
            throw ShipmentWire.Error(BalikobotError.Ambiguous);
        }

        if (status.Value != 200)
        {
            throw PickupWire.PickupStatusError(status.Value);
        }

        if (carrier != CarrierCode.PPL)
        {
            return new PickupResult { ProviderId = string.Empty, Confirmed = true };
        }

        if (confirmed is null || !ShipmentWire.ValidPackageId(providerId))
        {
            throw ShipmentWire.Error(BalikobotError.Ambiguous);
        }

        return new PickupResult { ProviderId = providerId, Confirmed = confirmed.Value };
    }

    /// <summary>Calls the WHOAMI method and returns the account information.</summary>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The account information.</returns>
    /// <exception cref="BalikobotException">
    /// The provider is temporarily unavailable (<see cref="BalikobotError.Unavailable"/>) or the provider
    /// answer violates the protocol (<see cref="BalikobotError.InvalidResponse"/>).
    /// </exception>
    public async Task<WhoAmI> WhoAmIAsync(CancellationToken cancellationToken = default)
    {
        var wire = await CapabilityGetAsync<WhoAmIWire>("/info/whoami", false, cancellationToken)
            .ConfigureAwait(false) ??
            throw ShipmentWire.Error(BalikobotError.InvalidResponse);

        var carriers = new List<WhoAmICarrier>(wire.Carriers?.Count ?? 0);
        foreach (var entry in wire.Carriers ?? [])
        {
            carriers.Add(new WhoAmICarrier
            {
                Slug = CarrierCode.FromWire(entry?.Slug ?? string.Empty),
                Name = entry?.Name ?? string.Empty,
            });
        }

        return new WhoAmI
        {
            Status = wire.Status?.Value ?? 0,
            LiveAccount = wire.LiveAccount,
            Carriers = carriers,
        };
    }

    /// <summary>Calls the ACTIVATEDSERVICES method of one carrier and returns the normalized activated services.</summary>
    /// <param name="carrier">The carrier code.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The activated services. When the provider reports that parcel shipping is inactive, the service list is empty.</returns>
    /// <exception cref="BalikobotException">
    /// The request is invalid (<see cref="BalikobotError.InvalidRequest"/>), the provider is temporarily
    /// unavailable (<see cref="BalikobotError.Unavailable"/>), or the provider answer violates the protocol
    /// (<see cref="BalikobotError.InvalidResponse"/>).
    /// </exception>
    public async Task<ActivatedServices> ActivatedServicesAsync(
        CarrierCode carrier,
        CancellationToken cancellationToken = default)
    {
        if (carrier.Value is not { } carrierCode || !CarrierCode.IsValid(carrierCode))
        {
            throw ShipmentWire.Error(BalikobotError.InvalidRequest);
        }

        var wire = await CapabilityGetAsync<ActivatedServicesCapabilityResponse>(
            "/" + carrierCode + "/activatedservices",
            false,
            cancellationToken).ConfigureAwait(false) ??
            throw ShipmentWire.Error(BalikobotError.InvalidResponse);

        var (services, _) = CapabilityWire.NormalizeActivatedServices(wire);
        return new ActivatedServices
        {
            ActiveParcel = wire.ActiveParcel,
            Services = services,
        };
    }

    /// <summary>Calls the COUNTRIES4SERVICE method of one carrier and returns the supported destination countries per service. The client keeps every country that the provider sends.</summary>
    /// <param name="carrier">The carrier code.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The destination countries of every activated service.</returns>
    /// <exception cref="BalikobotException">
    /// The request is invalid (<see cref="BalikobotError.InvalidRequest"/>), the provider is temporarily
    /// unavailable (<see cref="BalikobotError.Unavailable"/>), or the provider answer violates the protocol
    /// (<see cref="BalikobotError.InvalidResponse"/>).
    /// </exception>
    public async Task<IReadOnlyList<ServiceCountries>> CountriesAsync(
        CarrierCode carrier,
        CancellationToken cancellationToken = default)
    {
        if (carrier.Value is not { } carrierCode || !CarrierCode.IsValid(carrierCode))
        {
            throw ShipmentWire.Error(BalikobotError.InvalidRequest);
        }

        var wire = await CapabilityGetAsync<CountriesCapabilityResponse>(
            "/" + carrierCode + "/countries4service",
            false,
            cancellationToken).ConfigureAwait(false) ??
            throw ShipmentWire.Error(BalikobotError.InvalidResponse);

        var entries = wire.ServiceTypes ?? [];
        if (entries.Count > CapabilityWire.ServiceLimit)
        {
            throw ShipmentWire.Error(BalikobotError.InvalidResponse);
        }

        var result = new List<ServiceCountries>(entries.Count);
        foreach (var entry in entries)
        {
            if (entry is null ||
                !CapabilityWire.TryReadServiceEntry(
                    entry.ServiceType,
                    entry.Countries?.Count ?? 0,
                    out var code))
            {
                throw ShipmentWire.Error(BalikobotError.InvalidResponse);
            }

            var countries = new List<CountryCode>(entry.Countries?.Count ?? 0);
            foreach (var rawCountry in entry.Countries ?? [])
            {
                countries.Add(CountryCode.FromWire((rawCountry ?? string.Empty).Trim().ToUpperInvariant()));
            }

            result.Add(new ServiceCountries { ServiceType = code, Countries = countries });
        }

        return result;
    }

    /// <summary>Calls the COD4SERVICES method of one carrier and returns the normalized cash-on-delivery destinations per service. The client keeps every country that the provider sends.</summary>
    /// <param name="carrier">The carrier code.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The cash-on-delivery destinations of every service. A carrier without the optional dictionary returns an empty list.</returns>
    /// <exception cref="BalikobotException">
    /// The request is invalid (<see cref="BalikobotError.InvalidRequest"/>), the provider is temporarily
    /// unavailable (<see cref="BalikobotError.Unavailable"/>), or the provider answer violates the protocol
    /// (<see cref="BalikobotError.InvalidResponse"/>).
    /// </exception>
    public async Task<IReadOnlyList<ServiceCOD>> CodAsync(
        CarrierCode carrier,
        CancellationToken cancellationToken = default)
    {
        if (carrier.Value is not { } carrierCode || !CarrierCode.IsValid(carrierCode))
        {
            throw ShipmentWire.Error(BalikobotError.InvalidRequest);
        }

        var wire = await CapabilityGetAsync<CodCapabilityResponse>(
            "/" + carrierCode + "/cod4services",
            true,
            cancellationToken).ConfigureAwait(false);
        if (wire is null)
        {
            return [];
        }

        var entries = wire.ServiceTypes ?? [];
        if (entries.Count > CapabilityWire.ServiceLimit)
        {
            throw ShipmentWire.Error(BalikobotError.InvalidResponse);
        }

        var result = new List<ServiceCOD>(entries.Count);
        foreach (var entry in entries)
        {
            if (entry is null ||
                !CapabilityWire.TryReadServiceEntry(
                    entry.ServiceType,
                    entry.Countries?.Count ?? 0,
                    out var code))
            {
                throw ShipmentWire.Error(BalikobotError.InvalidResponse);
            }

            result.Add(new ServiceCOD
            {
                ServiceType = code,
                Countries = CapabilityWire.NormalizeCodCountries(entry.Countries),
            });
        }

        return result;
    }

    /// <summary>Discovers the contracted carriers and their activated services in one run. Without a scope it discovers every carrier of the account; an explicit empty scope discovers none.</summary>
    /// <param name="scope">The carriers to discover, or <see langword="null"/> to discover every contracted carrier. Every requested carrier must belong to the account.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The discovered carriers with their services, restricted to EU destinations.</returns>
    /// <exception cref="BalikobotException">
    /// The provider is temporarily unavailable (<see cref="BalikobotError.Unavailable"/>) or the provider
    /// answer violates the protocol (<see cref="BalikobotError.InvalidResponse"/>).
    /// </exception>
    public async Task<IReadOnlyList<Carrier>> CarrierCapabilitiesAsync(
        IReadOnlyList<CarrierCode>? scope,
        CancellationToken cancellationToken = default)
    {
        WhoAmIWire whoami;
        await _accountModeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            whoami = await RefreshWhoAmIAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _accountModeLock.Release();
        }

        var carriers = CapabilityWire.ScopedCapabilityCarriers(whoami.Carriers, scope);
        var result = new List<Carrier>(carriers.Count);
        foreach (var carrier in carriers)
        {
            var activated = await CapabilityGetAsync<ActivatedServicesCapabilityResponse>(
                "/" + carrier.CarrierCode + "/activatedservices",
                false,
                cancellationToken).ConfigureAwait(false) ??
                throw ShipmentWire.Error(BalikobotError.InvalidResponse);
            var countries = await CapabilityGetAsync<CountriesCapabilityResponse>(
                "/" + carrier.CarrierCode + "/countries4service",
                false,
                cancellationToken).ConfigureAwait(false) ??
                throw ShipmentWire.Error(BalikobotError.InvalidResponse);

            var services = CapabilityWire.NormalizeCapabilities(
                activated,
                countries,
                new CodCapabilityResponse());
            result.Add(new Carrier { CarrierCode = carrier.CarrierCode, Services = services });
        }

        return result;
    }

    internal async Task VerifyWriteAllowedAsync(CancellationToken cancellationToken)
    {
        if (LiveAccount is null)
        {
            return;
        }

        if (AccountVerifiedRecently())
        {
            return;
        }

        await _accountModeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (AccountVerifiedRecently())
            {
                return;
            }

            try
            {
                await RefreshWhoAmIAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (BalikobotException exception)
            {
                throw new RequestFailureException(RequestFailureKind.AccountUnverified, exception);
            }
        }
        finally
        {
            _accountModeLock.Release();
        }
    }

    internal async Task<T?> CapabilityGetAsync<T>(
        string path,
        bool allowUnsupported,
        CancellationToken cancellationToken = default)
        where T : class, ICapabilityStatusResponse
    {
        RawResponse response;
        try
        {
            response = await Wire.RequestAsync(this, HttpMethod.Get, path, null, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (RequestFailureException)
        {
            throw ShipmentWire.Error(BalikobotError.Unavailable);
        }

        if (allowUnsupported && response.Status == 501)
        {
            return null;
        }

        if (response.Status is 429 || response.Status >= 500)
        {
            throw ShipmentWire.Error(BalikobotError.Unavailable);
        }

        if (response.Status != 200 || !Wire.IsJson(response))
        {
            throw ShipmentWire.Error(BalikobotError.InvalidResponse);
        }

        T? decoded;
        try
        {
            decoded = JsonSerializer.Deserialize<T>(response.Body, CapabilityWire.JsonOptions);
        }
        catch (JsonException)
        {
            throw ShipmentWire.Error(BalikobotError.InvalidResponse);
        }
        catch (NotSupportedException)
        {
            throw ShipmentWire.Error(BalikobotError.InvalidResponse);
        }

        if (decoded is null)
        {
            throw ShipmentWire.Error(BalikobotError.InvalidResponse);
        }

        if (decoded.Status is not { Value: 200 })
        {
            if (allowUnsupported && decoded.Status is { Value: 501 })
            {
                return null;
            }

            throw ShipmentWire.Error(BalikobotError.InvalidResponse);
        }

        return decoded;
    }

    private async Task<WhoAmIWire> RefreshWhoAmIAsync(CancellationToken cancellationToken)
    {
        Interlocked.Exchange(ref _accountVerifiedAtTicks, 0);
        var whoami = await CapabilityGetAsync<WhoAmIWire>("/info/whoami", false, cancellationToken)
            .ConfigureAwait(false) ??
            throw ShipmentWire.Error(BalikobotError.InvalidResponse);

        if (LiveAccount is { } expected)
        {
            if (whoami.LiveAccount is null || whoami.LiveAccount != expected)
            {
                throw ShipmentWire.Error(BalikobotError.InvalidResponse);
            }

            Interlocked.Exchange(ref _accountVerifiedAtTicks, DateTimeOffset.UtcNow.UtcTicks);
        }

        return whoami;
    }

    private bool AccountVerifiedRecently()
    {
        var verifiedAtTicks = Volatile.Read(ref _accountVerifiedAtTicks);
        if (verifiedAtTicks == 0)
        {
            return false;
        }

        var nowTicks = DateTimeOffset.UtcNow.UtcTicks;
        return nowTicks >= verifiedAtTicks &&
            nowTicks - verifiedAtTicks < AccountModeCacheTtl.Ticks;
    }

    private static string? EmptyToNull(string? value)
    {
        return value is { Length: > 0 } ? value : null;
    }

    private static IReadOnlyList<string> NormalizeLabelHosts(IReadOnlyList<string> hosts)
    {
        var normalized = new string[hosts.Count];
        for (var index = 0; index < hosts.Count; index++)
        {
            var host = hosts[index].Trim().ToLowerInvariant();
            if (host.Length == 0 || host.IndexOfAny(HostSeparators) >= 0)
            {
                throw new BalikobotException(
                    BalikobotError.Config,
                    "balikobot: invalid configuration: label hosts must be host names");
            }

            normalized[index] = host;
        }

        return normalized;
    }
}
