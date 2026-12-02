using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Options;

namespace Awid.Gateway.Billing;

/// <summary>
/// How the pricing page converts the dollar prices into an APPROXIMATE Moroccan dirham amount (<c>Billing:DisplayCurrency</c>). Plans are charged in USD
/// (<see cref="ControlPlane.PlanCatalog.ChargeCurrency"/>); the dirham amount is shown for orientation only and is never charged.
/// </summary>
public sealed class DisplayCurrencyOptions
{
    public const string SectionName = "Billing:DisplayCurrency";
    public const string ExchangeRateApi = "exchangerate-api";
    public const string Fixed = "fixed";

    /// <summary><c>exchangerate-api</c> (the default: ExchangeRate-API's open endpoint, published once a day, no key) or <c>fixed</c> (only <see cref="FallbackMadPerUsd"/>).</summary>
    public string Source { get; set; } = ExchangeRateApi;

    /// <summary>The open endpoint for USD rates. It must answer <c>{"result":"success","base_code":"USD","time_last_update_unix":…,"rates":{"MAD":…}}</c>.</summary>
    public string Url { get; set; } = "https://open.er-api.com/v6/latest/USD";

    /// <summary>How long a rate that was read is used before it is read again. The source publishes once a day.</summary>
    public double RefreshHours { get; set; } = 12;

    /// <summary>After a failed read, how long before the next attempt (requests in between use what is already known). The source blocks a client that calls too often for 20 minutes.</summary>
    public double RetryMinutes { get; set; } = 30;

    /// <summary>A rate PUBLISHED longer ago than this is not shown (even when the source still answers with it); <see cref="FallbackMadPerUsd"/> is shown instead, labelled as a fixed approximation.</summary>
    public double MaxAgeHours { get; set; } = 72;

    /// <summary>The configurable approximate rate (dirhams per dollar) used when no recent rate could be read, or always with <c>fixed</c>.</summary>
    public decimal FallbackMadPerUsd { get; set; } = 10.0m;

    public static bool IsValid(DisplayCurrencyOptions o) =>
        (o.Source == ExchangeRateApi || o.Source == Fixed)
        && Uri.TryCreate(o.Url, UriKind.Absolute, out var url) && url.Scheme == Uri.UriSchemeHttps
        && o.RefreshHours > 0 && o.RetryMinutes > 0 && o.MaxAgeHours >= o.RefreshHours
        && o.FallbackMadPerUsd is > ExchangeRateService.MinPlausible and < ExchangeRateService.MaxPlausible;
}

/// <summary>
/// The dirham rate shown next to the dollar prices. <paramref name="Live"/> false: the configured fixed approximation (no recent rate). <paramref name="AsOf"/> is when the source
/// published the rate (null for the fixed one).
/// </summary>
public sealed record MadDisplayRate(decimal MadPerUsd, DateTimeOffset? AsOf, string Source, string? SourceUrl, bool Live);

/// <summary>
/// Reads the USD to MAD rate for DISPLAY, on the server only (the browser never calls the rate service), at most once per <see cref="DisplayCurrencyOptions.RefreshHours"/>, and keeps
/// it in memory. One read at a time, within 5 seconds and 256 KB: a request that arrives during a read uses what is already known. A failed, implausible or stale answer (published
/// more than <see cref="DisplayCurrencyOptions.MaxAgeHours"/> ago) is never shown: the last good rate is kept while it is recent enough, and the labelled fixed approximation is used
/// otherwise. Nothing here is used to charge anyone (<see cref="BillingService"/> does not depend on it): the source itself says its rates are for information only.
/// </summary>
public sealed class ExchangeRateService(IHttpClientFactory httpClients, IOptions<DisplayCurrencyOptions> options, TimeProvider clock, ILogger<ExchangeRateService> logger)
{
    public const string HttpClientName = "exchange-rates";
    public const string SourceName = "ExchangeRate-API";
    public const string SourceUrl = "https://www.exchangerate-api.com";
    /// <summary>A dirham rate outside this range is a broken answer, not a market move (it has been about 9 to 11 for years).</summary>
    internal const decimal MinPlausible = 1m, MaxPlausible = 100m;
    private static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(5);
    /// <summary>The largest answer read (the real one is about 3 KB).</summary>
    public const int MaxAnswerBytes = 256 * 1024;

    private sealed record Known(MadDisplayRate Rate, DateTimeOffset ReadAt);

    private readonly SemaphoreSlim _reading = new(1, 1);
    private volatile Known? _known;
    private long _nextReadTicks = DateTimeOffset.MinValue.UtcTicks;

    public async Task<MadDisplayRate> GetAsync(CancellationToken ct)
    {
        var o = options.Value;
        if (o.Source == DisplayCurrencyOptions.Fixed) return FixedRate(o);

        var now = clock.GetUtcNow();
        if (now.UtcTicks >= Interlocked.Read(ref _nextReadTicks) && await _reading.WaitAsync(0, ct))
        {
            try
            {
                if (now.UtcTicks >= Interlocked.Read(ref _nextReadTicks))
                {
                    var read = await ReadAsync(o, now, ct);
                    if (read is not null) _known = new Known(read, now);
                    Interlocked.Exchange(ref _nextReadTicks, (now + (read is null ? TimeSpan.FromMinutes(o.RetryMinutes) : TimeSpan.FromHours(o.RefreshHours))).UtcTicks);
                }
            }
            finally
            {
                _reading.Release();
            }
        }

        // Freshness is judged by when the source PUBLISHED the rate, not when it was read.
        var known = _known;
        return known?.Rate.AsOf is { } asOf && now - asOf <= TimeSpan.FromHours(o.MaxAgeHours) ? known.Rate : FixedRate(o);
    }

    private static MadDisplayRate FixedRate(DisplayCurrencyOptions o) => new(o.FallbackMadPerUsd, null, DisplayCurrencyOptions.Fixed, null, Live: false);

    private async Task<MadDisplayRate?> ReadAsync(DisplayCurrencyOptions o, DateTimeOffset now, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(ReadTimeout);
        try
        {
            using var response = await httpClients.CreateClient(HttpClientName).GetAsync(o.Url, timeout.Token);
            if (!response.IsSuccessStatusCode)
            {
                logger.LogWarning("The exchange rate service answered {Status}; the dirham amounts use the last known or the fixed approximate rate.", (int)response.StatusCode);
                return null;
            }
            var answer = await response.Content.ReadFromJsonAsync<RatesAnswer>(timeout.Token);
            if (answer is not { Result: "success", BaseCode: "USD" } || answer.Rates is null || !answer.Rates.TryGetValue("MAD", out var mad) || mad is <= MinPlausible or >= MaxPlausible)
            {
                logger.LogWarning("The exchange rate service's answer has no plausible USD to MAD rate; it was ignored.");
                return null;
            }
            var published = answer.LastUpdateUnix is { } unix and > 0 ? DateTimeOffset.FromUnixTimeSeconds(unix) : now;
            var asOf = published > now ? now : published;   // never in the future
            if (now - asOf > TimeSpan.FromHours(o.MaxAgeHours))
            {
                logger.LogWarning("The exchange rate service answers with a rate published {AsOf:u}, too old to show; the fixed approximate rate is used.", asOf);
                return null;
            }
            if (answer.EndOfLifeUnix is > 0)
                logger.LogWarning("The exchange rate service announces the end of its endpoint ({EndOfLife:u}); configure another source or Source=fixed.", DateTimeOffset.FromUnixTimeSeconds(answer.EndOfLifeUnix.Value));
            return new MadDisplayRate(Math.Round(mad, 4), asOf, SourceName, SourceUrl, Live: true);
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException or JsonException or NotSupportedException)
        {
            logger.LogWarning("The exchange rate could not be read ({Error}); the dirham amounts use the last known or the fixed approximate rate.", e.GetType().Name);
            return null;
        }
    }

    private sealed record RatesAnswer(
        [property: JsonPropertyName("result")] string? Result,
        [property: JsonPropertyName("base_code")] string? BaseCode,
        [property: JsonPropertyName("time_last_update_unix")] long? LastUpdateUnix,
        [property: JsonPropertyName("time_eol_unix")] long? EndOfLifeUnix,
        [property: JsonPropertyName("rates")] Dictionary<string, decimal>? Rates);
}
