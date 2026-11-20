using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace Awid.Tests.Infrastructure;

/// <summary>
/// A thread-safe, ordered record of what the CLI and the gateway did, kept on one monotonic clock so a failing
/// test can show where the time went (CLI start-up, connection, first bytes, registration). Test diagnostics only.
/// </summary>
public sealed class TunnelTimeline
{
    private const int DefaultMaxEntries = 500;

    private readonly int _maxEntries;
    private readonly object _gate = new();
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly DateTimeOffset _startedAt = DateTimeOffset.UtcNow;
    private readonly List<TimelineEntry> _entries = [];
    private int _dropped;
    private int _connections;

    public TunnelTimeline() : this(DefaultMaxEntries)
    {
    }

    /// <summary>For tests of the timeline itself, which need more room than a diagnostic ever does.</summary>
    internal TunnelTimeline(int maxEntries) => _maxEntries = maxEntries;

    /// <summary>One recorded event, with its full-precision time since the timeline was created.</summary>
    internal readonly record struct TimelineEntry(TimeSpan At, string Source, string Message, bool Milestone);

    /// <summary>The recorded events in recorded order, at full precision (the rendered text rounds to milliseconds). For tests.</summary>
    internal IReadOnlyList<TimelineEntry> Snapshot()
    {
        lock (_gate)
        {
            return [.. _entries];
        }
    }

    /// <summary>Time since the timeline was created.</summary>
    public TimeSpan Elapsed => _clock.Elapsed;

    /// <summary>A number for one gateway connection, so its events can be told apart from a reconnect's.</summary>
    public int NextConnectionId() => Interlocked.Increment(ref _connections);

    /// <summary>Records an event now. Milestones are repeated, with the gap since the previous one, in the summary.</summary>
    public void Add(string source, string message, bool milestone = false)
    {
        lock (_gate)
        {
            // The timestamp is taken under the lock so the list is always in time order.
            if (_entries.Count >= _maxEntries)
            {
                _dropped++;
                return;
            }

            _entries.Add(new TimelineEntry(_clock.Elapsed, source, message, milestone));
        }
    }

    /// <summary>The elapsed time of the first milestone whose message contains <paramref name="text"/>, if any.</summary>
    public TimeSpan? FirstMilestone(string text)
    {
        lock (_gate)
        {
            foreach (var entry in _entries)
            {
                if (entry.Milestone && entry.Message.Contains(text, StringComparison.Ordinal))
                {
                    return entry.At;
                }
            }

            return null;
        }
    }

    /// <summary>Whether any recorded message contains <paramref name="text"/>.</summary>
    public bool Contains(string text)
    {
        lock (_gate)
        {
            return _entries.Any(e => e.Message.Contains(text, StringComparison.Ordinal));
        }
    }

    /// <summary>The full timeline plus a milestone summary, ready to append to a failure message.</summary>
    public string Render()
    {
        TimelineEntry[] entries;
        int dropped;
        lock (_gate)
        {
            entries = [.. _entries];
            dropped = _dropped;
        }

        var now = _clock.Elapsed;
        var text = new StringBuilder();
        text.AppendLine(CultureInfo.InvariantCulture, $"--- Diagnostics: tunnel timeline (ms since the test gateway started at {_startedAt:HH:mm:ss.fff} UTC; rendered at +{now.TotalMilliseconds:N0} ms) ---");
        foreach (var entry in entries)
        {
            text.AppendLine(CultureInfo.InvariantCulture, $"+{entry.At.TotalMilliseconds,8:N0} ms  {_startedAt + entry.At:HH:mm:ss.fff}  {entry.Source,-12} {entry.Message}");
        }

        if (dropped > 0)
        {
            text.AppendLine(CultureInfo.InvariantCulture, $"({dropped} later events were not recorded: the timeline holds at most {_maxEntries}.)");
        }

        text.AppendLine("--- Milestones (elapsed, gap since the previous milestone) ---");
        var previous = TimeSpan.Zero;
        foreach (var entry in entries.Where(e => e.Milestone))
        {
            text.AppendLine(CultureInfo.InvariantCulture, $"+{entry.At.TotalMilliseconds,8:N0} ms  (+{(entry.At - previous).TotalMilliseconds,7:N0} ms)  {entry.Source} {entry.Message}");
            previous = entry.At;
        }

        return text.ToString();
    }
}
