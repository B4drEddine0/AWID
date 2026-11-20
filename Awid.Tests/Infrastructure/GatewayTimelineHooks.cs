using System.Diagnostics.Metrics;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Awid.Gateway.Tunnels;

namespace Awid.Tests.Infrastructure;

/// <summary>
/// Observes the real gateway from the outside, without changing it, and writes what it sees to a <see cref="TunnelTimeline"/>:
/// the WebSocket upgrade being accepted, the first bytes the client sends afterwards, and the registration outcome.
/// Each GatewayHost has its own hooks, so concurrently running tests never see each other's connections.
/// </summary>
internal static class GatewayTimelineHooks
{
    private const string Source = "gateway";
    private const string TunnelPath = "/tunnel";

    /// <summary>Adds the request-level observer (accept, first bytes) and the handler's log lines to the gateway.</summary>
    public static void Install(IServiceCollection services, TunnelTimeline timeline)
    {
        services.AddTransient<IStartupFilter>(_ => new TimelineStartupFilter(timeline));
        services.AddLogging(logging =>
        {
            logging.AddProvider(new TimelineLoggerProvider(timeline));
            logging.AddFilter<TimelineLoggerProvider>(typeof(TunnelConnectionHandler).FullName, LogLevel.Information);
        });
    }

    /// <summary>Records every registration outcome (registered, registration_timeout, rejections) from this gateway's own meter.</summary>
    public static MeterListener ListenToRegistrations(IMeterFactory meterFactory, TunnelTimeline timeline)
    {
        var listener = new MeterListener
        {
            // Meters created through the gateway's IMeterFactory are scoped to it, which keeps other gateways in the process out.
            InstrumentPublished = (instrument, meterListener) =>
            {
                if (ReferenceEquals(instrument.Meter.Scope, meterFactory)
                    && instrument.Meter.Name == GatewayMetrics.MeterName
                    && instrument.Name == "awid.registrations")
                {
                    meterListener.EnableMeasurementEvents(instrument);
                }
            },
        };
        listener.SetMeasurementEventCallback<long>((_, _, tags, _) =>
        {
            var outcome = "unknown";
            foreach (var tag in tags)
            {
                if (tag.Key == "outcome")
                {
                    outcome = tag.Value?.ToString() ?? outcome;
                }
            }

            timeline.Add(Source, outcome == "registered"
                ? "register message processed: registered (the Registered reply is sent next)"
                : $"registration not completed: {outcome}", milestone: true);
        });
        listener.Start();
        return listener;
    }

    private sealed class TimelineStartupFilter(TunnelTimeline timeline) : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            // Runs before UseWebSockets, so the upgrade feature it replaces is the one the WebSocket middleware accepts through.
            app.Use(async (context, nextMiddleware) =>
            {
                if (context.Request.Path.Equals(TunnelPath, StringComparison.Ordinal)
                    && context.Features.Get<IHttpUpgradeFeature>() is { IsUpgradableRequest: true } upgrade)
                {
                    var id = timeline.NextConnectionId();
                    timeline.Add(Source, $"conn {id}: WebSocket upgrade request received", milestone: true);
                    context.Features.Set<IHttpUpgradeFeature>(new ObservedUpgradeFeature(upgrade, timeline, id));
                }

                await nextMiddleware(context);
            });
            next(app);
        };
    }

    private sealed class ObservedUpgradeFeature(IHttpUpgradeFeature inner, TunnelTimeline timeline, int id) : IHttpUpgradeFeature
    {
        public bool IsUpgradableRequest => inner.IsUpgradableRequest;

        public async Task<Stream> UpgradeAsync()
        {
            var stream = await inner.UpgradeAsync();
            timeline.Add(Source, $"conn {id}: WebSocket connection accepted (101 sent)", milestone: true);
            return new ObservedStream(stream, timeline, id);
        }
    }

    /// <summary>Passes everything through; notes only the first read that returns data and the first write, so the record stays small.</summary>
    private sealed class ObservedStream(Stream inner, TunnelTimeline timeline, int id) : Stream
    {
        private int _firstRead;
        private int _firstWrite;

        public override bool CanRead => inner.CanRead;

        public override bool CanSeek => false;

        public override bool CanWrite => inner.CanWrite;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush() => inner.Flush();

        public override Task FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);

        public override int Read(byte[] buffer, int offset, int count) => NoteRead(inner.Read(buffer, offset, count));

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            NoteRead(await inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false));

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count)
        {
            NoteWrite(count);
            inner.Write(buffer, offset, count);
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            NoteWrite(buffer.Length);
            return inner.WriteAsync(buffer, cancellationToken);
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                inner.Dispose();
            }

            base.Dispose(disposing);
        }

        public override ValueTask DisposeAsync() => inner.DisposeAsync();

        private int NoteRead(int count)
        {
            if (count > 0 && Interlocked.Exchange(ref _firstRead, 1) == 0)
            {
                timeline.Add(Source, $"conn {id}: first bytes received from the client ({count} bytes)", milestone: true);
            }

            return count;
        }

        private void NoteWrite(int count)
        {
            if (count > 0 && Interlocked.Exchange(ref _firstWrite, 1) == 0)
            {
                timeline.Add(Source, $"conn {id}: first bytes sent to the client ({count} bytes)");
            }
        }
    }

    private sealed class TimelineLoggerProvider(TunnelTimeline timeline) : ILoggerProvider
    {
        public ILogger CreateLogger(string categoryName) =>
            categoryName == typeof(TunnelConnectionHandler).FullName ? new TimelineLogger(timeline) : NullLogger.Instance;

        public void Dispose()
        {
        }
    }

    private sealed class TimelineLogger(TunnelTimeline timeline) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Information;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (IsEnabled(logLevel))
            {
                timeline.Add(Source, $"log {logLevel}: {formatter(state, exception)}");
            }
        }
    }
}
