using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace Awid.Gateway.Tunnels;

/// <summary>OpenTelemetry-compatible instruments; read them with <c>dotnet-counters monitor Awid.Gateway</c> or an exporter.</summary>
public sealed class GatewayMetrics
{
    public const string MeterName = "Awid.Gateway";

    private readonly Counter<long> _requests;
    private readonly Histogram<double> _requestDuration;
    private readonly Counter<long> _registrations;

    public GatewayMetrics(IMeterFactory meterFactory, TunnelRegistry registry)
    {
        var meter = meterFactory.Create(MeterName);
        _requests = meter.CreateCounter<long>("awid.requests", description: "Public requests handled, by outcome.");
        _requestDuration = meter.CreateHistogram<double>("awid.request.duration", unit: "s", description: "Time to complete a tunnelled request.");
        _registrations = meter.CreateCounter<long>("awid.registrations", description: "Tunnel registration attempts, by outcome.");
        meter.CreateObservableGauge("awid.tunnels.active", () => registry.Count, description: "Currently connected tunnels.");
        meter.CreateObservableGauge("awid.tunnels.anonymous", () => registry.AnonymousCount, description: "Currently connected anonymous (temporary) tunnels.");
    }

    public void RequestCompleted(string outcome, int statusCode, TimeSpan duration)
    {
        var tags = new TagList { { "outcome", outcome }, { "status_code", statusCode } };
        _requests.Add(1, tags);
        _requestDuration.Record(duration.TotalSeconds, tags);
    }

    public void Registration(string outcome) => _registrations.Add(1, new KeyValuePair<string, object?>("outcome", outcome));
}
