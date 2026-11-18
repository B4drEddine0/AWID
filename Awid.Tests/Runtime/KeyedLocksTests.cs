using Awid.Runtime;

namespace Awid.Tests.Runtime;

/// <summary>The lock primitive behind every serialised lifecycle operation (finding M4).</summary>
public sealed class KeyedLocksTests
{
    [Fact]
    public async Task Two_holders_of_the_same_key_never_overlap()
    {
        var locks = new KeyedLocks();
        var inside = 0;
        var maxInside = 0;

        await Task.WhenAll(Enumerable.Range(0, 20).Select(async _ =>
        {
            using var held = await locks.LockAsync("k");
            var now = Interlocked.Increment(ref inside);
            maxInside = Math.Max(maxInside, now);
            await Task.Delay(5);
            Interlocked.Decrement(ref inside);
        }));

        Assert.Equal(1, maxInside);
        Assert.Equal(0, locks.ActiveKeys);   // entries are removed when unused: no unbounded growth
    }

    [Fact]
    public async Task Different_keys_do_not_block_each_other()
    {
        var locks = new KeyedLocks();
        using var a = await locks.LockAsync("a");
        var b = await locks.LockAsync("b").WaitAsync(TimeSpan.FromSeconds(2));
        b.Dispose();
    }

    [Fact]
    public async Task TryLock_fails_while_the_key_is_held_and_succeeds_once_it_is_released()
    {
        var locks = new KeyedLocks();
        var held = await locks.LockAsync("k");

        Assert.Null(locks.TryLock("k"));
        held.Dispose();

        using var again = locks.TryLock("k");
        Assert.NotNull(again);
        Assert.Null(locks.TryLock("k"));
    }

    [Fact]
    public async Task A_cancelled_waiter_gives_up_without_leaking_or_breaking_the_lock()
    {
        var locks = new KeyedLocks();
        var held = await locks.LockAsync("k");
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => locks.LockAsync("k", cts.Token));
        held.Dispose();

        Assert.Equal(0, locks.ActiveKeys);
        using var after = locks.TryLock("k");
        Assert.NotNull(after);
    }

    [Fact]
    public async Task Disposing_a_holder_twice_does_not_release_someone_elses_lock()
    {
        var locks = new KeyedLocks();
        var first = await locks.LockAsync("k");
        first.Dispose();
        var second = await locks.LockAsync("k");

        first.Dispose();   // a second dispose of the FIRST holder must be a no-op

        Assert.Null(locks.TryLock("k"));   // the second holder still holds it
        second.Dispose();
    }

    [Fact]
    public void Keys_are_distinct_per_purpose_and_hostnames_are_case_insensitive()
    {
        Assert.NotEqual(KeyedLocks.DeploymentKey("x"), KeyedLocks.HostKey("x"));
        Assert.NotEqual(KeyedLocks.HostKey("x"), KeyedLocks.BridgeKey("x"));
        Assert.Equal(KeyedLocks.HostKey("My-App.awid.tech"), KeyedLocks.HostKey("my-app.AWID.tech"));
    }
}
