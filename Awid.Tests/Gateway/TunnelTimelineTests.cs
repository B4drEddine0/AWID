using System.Net.WebSockets;
using Awid.Contracts;
using Awid.Tests.Infrastructure;

namespace Awid.Tests.Gateway;

/// <summary>The timeline that turns an intermittent tunnel-registration failure into evidence: what happened, and when.</summary>
public sealed class TunnelTimelineTests
{
    private static CancellationToken Timeout => new CancellationTokenSource(TimeSpan.FromSeconds(10)).Token;

    private static async Task<(ClientWebSocket Raw, TunnelSocket Socket)> ConnectAsync(GatewayHost gateway)
    {
        var raw = new ClientWebSocket();
        await raw.ConnectAsync(gateway.WebSocketUri, Timeout);
        return (raw, new TunnelSocket(raw));
    }

    private static TimeSpan Milestone(TunnelTimeline timeline, string text) =>
        timeline.FirstMilestone(text) ?? throw new Xunit.Sdk.XunitException($"No milestone containing '{text}'.\n{timeline.Render()}");

    [Fact]
    public async Task Concurrent_writers_produce_one_complete_timeline_in_time_order()
    {
        const int writers = 16;
        const int eventsPerWriter = 3000;
        var timeline = new TunnelTimeline(maxEntries: writers * eventsPerWriter);
        using var start = new Barrier(writers); // release every writer together so they contend for the timeline's lock
        await Task.WhenAll(Enumerable.Range(0, writers).Select(writer => Task.Factory.StartNew(() =>
        {
            start.SignalAndWait();
            for (var i = 0; i < eventsPerWriter; i++)
            {
                timeline.Add($"writer{writer}", $"event {i}");
            }
        }, TaskCreationOptions.LongRunning)));

        // Full-precision times, not the rendered milliseconds: a timestamp taken before the lock was acquired would show up
        // here as a later event carrying an earlier time.
        var events = timeline.Snapshot();
        Assert.Equal(writers * eventsPerWriter, events.Count);
        for (var i = 1; i < events.Count; i++)
        {
            Assert.True(events[i - 1].At <= events[i].At,
                $"Event {i} ({events[i].Source} {events[i].Message}) is at {events[i].At.Ticks} ticks, before event {i - 1} ({events[i - 1].Source} {events[i - 1].Message}) at {events[i - 1].At.Ticks} ticks.");
        }

        // Each writer's own events are all there, once, in the order it wrote them.
        foreach (var perWriter in events.GroupBy(e => e.Source))
        {
            Assert.Equal(
                Enumerable.Range(0, eventsPerWriter).Select(i => $"event {i}"),
                perWriter.Select(e => e.Message));
        }

        Assert.Equal(writers, events.Select(e => e.Source).Distinct().Count());
        Assert.DoesNotContain("were not recorded", timeline.Render());
    }

    [Fact]
    public void A_timeline_holds_a_bounded_number_of_events_and_says_when_it_dropped_some()
    {
        var timeline = new TunnelTimeline();
        for (var i = 0; i < 600; i++)
        {
            timeline.Add("test", $"event {i}");
        }

        var text = timeline.Render();
        Assert.Contains("event 499", text);
        Assert.DoesNotContain("event 500", text);
        Assert.Contains("100 later events were not recorded", text);
    }

    [Fact]
    public void The_summary_lists_milestones_with_the_gap_since_the_previous_one()
    {
        var timeline = new TunnelTimeline();
        timeline.Add("cli#1", "CLI started", milestone: true);
        timeline.Add("cli#1", "stdout: noise");
        timeline.Add("gateway", "conn 1: first bytes received", milestone: true);

        var summary = timeline.Render().Split("--- Milestones")[1];
        Assert.Contains("cli#1 CLI started", summary);
        Assert.Contains("gateway conn 1: first bytes received", summary);
        Assert.DoesNotContain("noise", summary);
        Assert.True(Milestone(timeline, "first bytes") >= Milestone(timeline, "CLI started"));
        Assert.Null(timeline.FirstMilestone("never happened"));
    }

    [Fact]
    public async Task A_successful_registration_records_accept_first_bytes_and_register_in_order()
    {
        var timeline = new TunnelTimeline();
        await using var gateway = await GatewayHost.StartAsync(TestTokens.GatewaySettings(), timeline: timeline);
        var (raw, socket) = await ConnectAsync(gateway);
        using var _ = raw;

        await socket.SendAsync(new RegisterMessage(TunnelProtocol.CurrentVersion, TestTokens.TokenA));
        Assert.IsType<RegisteredMessage>((await socket.ReceiveAsync(Timeout)).Message);

        var request = Milestone(timeline, "conn 1: WebSocket upgrade request received");
        var accepted = Milestone(timeline, "conn 1: WebSocket connection accepted");
        var firstBytes = Milestone(timeline, "conn 1: first bytes received from the client");
        var processed = Milestone(timeline, "register message processed: registered");
        Assert.True(request <= accepted && accepted <= firstBytes && firstBytes <= processed, timeline.Render());
        Assert.True(timeline.Contains("first bytes sent to the client"), timeline.Render());
        Assert.False(timeline.Contains("registration not completed"), timeline.Render());
    }

    [Fact]
    public async Task A_registration_timeout_is_recorded_as_accepted_but_no_first_bytes()
    {
        var timeline = new TunnelTimeline();
        await using var gateway = await GatewayHost.StartAsync(
            TestTokens.GatewaySettings(new Dictionary<string, string?> { ["Gateway:RegistrationTimeout"] = "00:00:00.500" }),
            timeline: timeline);
        var (raw, socket) = await ConnectAsync(gateway);
        using var _ = raw;

        var rejected = Assert.IsType<RegistrationRejectedMessage>((await socket.ReceiveAsync(Timeout)).Message);
        Assert.Equal(ProtocolErrorCodes.RegistrationTimeout, rejected.Code);

        var accepted = Milestone(timeline, "conn 1: WebSocket connection accepted");
        var timedOut = Milestone(timeline, $"registration not completed: {ProtocolErrorCodes.RegistrationTimeout}");
        Assert.True(timeout500ms(timedOut - accepted), timeline.Render());
        Assert.Null(timeline.FirstMilestone("first bytes received"));

        static bool timeout500ms(TimeSpan waited) => waited >= TimeSpan.FromMilliseconds(400); // the gateway's 500 ms limit, less clock slack
    }

    [Fact]
    public async Task A_rejected_registration_records_the_reason()
    {
        var timeline = new TunnelTimeline();
        await using var gateway = await GatewayHost.StartAsync(TestTokens.GatewaySettings(), timeline: timeline);
        var (raw, socket) = await ConnectAsync(gateway);
        using var _ = raw;

        await socket.SendAsync(new RegisterMessage(TunnelProtocol.CurrentVersion, "mt_wrong_token"));
        var rejected = Assert.IsType<RegistrationRejectedMessage>((await socket.ReceiveAsync(Timeout)).Message);

        Assert.Equal(ProtocolErrorCodes.Unauthorized, rejected.Code);
        Assert.NotNull(timeline.FirstMilestone($"registration not completed: {ProtocolErrorCodes.Unauthorized}"));
        Assert.NotNull(timeline.FirstMilestone("first bytes received"));
        Assert.DoesNotContain("mt_wrong_token", timeline.Render()); // the timeline never carries tokens
    }

    [Fact]
    public async Task Two_gateways_in_one_process_keep_separate_timelines()
    {
        var first = new TunnelTimeline();
        var second = new TunnelTimeline();
        await using var gatewayA = await GatewayHost.StartAsync(TestTokens.GatewaySettings(), timeline: first);
        await using var gatewayB = await GatewayHost.StartAsync(TestTokens.GatewaySettings(), timeline: second);
        var (raw, socket) = await ConnectAsync(gatewayA);
        using var _ = raw;

        await socket.SendAsync(new RegisterMessage(TunnelProtocol.CurrentVersion, TestTokens.TokenA));
        Assert.IsType<RegisteredMessage>((await socket.ReceiveAsync(Timeout)).Message);

        Assert.NotNull(first.FirstMilestone("register message processed"));
        Assert.Null(second.FirstMilestone("register message processed"));
        Assert.Null(second.FirstMilestone("upgrade request"));
    }
}
