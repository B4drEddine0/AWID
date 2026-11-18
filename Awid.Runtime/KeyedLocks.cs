namespace Awid.Runtime;

/// <summary>
/// Named, non-reentrant async locks. One instance is shared by everything that must not interleave: per-deployment lifecycle
/// operations (key <c>deployment:&lt;id&gt;</c>), Caddy hostname registration (<c>host:&lt;hostname&gt;</c>) and tenant bridge
/// allocation (<c>bridge:&lt;prefix&gt;</c>).
///
/// LOCK ORDER (never violated, so no deadlock): deployment, then host or bridge. The inner locks are taken only inside
/// <see cref="CaddyClient"/> and <see cref="NetworkManager"/> and are never held while waiting for a deployment lock. The same
/// key is never acquired twice by one logical operation (the locks are not reentrant).
/// </summary>
public sealed class KeyedLocks
{
    private sealed class Entry
    {
        public readonly SemaphoreSlim Gate = new(1, 1);
        public int References;
    }

    private sealed class Releaser(KeyedLocks owner, string key, Entry entry) : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) != 0) return;
            entry.Gate.Release();
            owner.Release(key, entry);
        }
    }

    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private readonly object _sync = new();

    /// <summary>Number of keys that currently have a holder or a waiter (entries are removed when unused).</summary>
    public int ActiveKeys { get { lock (_sync) return _entries.Count; } }

    public async Task<IDisposable> LockAsync(string key, CancellationToken ct = default)
    {
        Entry entry;
        lock (_sync)
        {
            if (!_entries.TryGetValue(key, out entry!)) _entries[key] = entry = new Entry();
            entry.References++;
        }

        try { await entry.Gate.WaitAsync(ct).ConfigureAwait(false); }
        catch
        {
            Release(key, entry);
            throw;
        }
        return new Releaser(this, key, entry);
    }

    /// <summary>Takes the lock only if it is free right now; null when someone holds it (the caller skips this round).</summary>
    public IDisposable? TryLock(string key)
    {
        lock (_sync)
        {
            if (!_entries.TryGetValue(key, out var entry)) _entries[key] = entry = new Entry();
            if (!entry.Gate.Wait(0))
            {
                if (entry.References == 0) _entries.Remove(key);
                return null;
            }
            entry.References++;
            return new Releaser(this, key, entry);
        }
    }

    private void Release(string key, Entry entry)
    {
        lock (_sync)
        {
            if (--entry.References == 0 && _entries.TryGetValue(key, out var current) && ReferenceEquals(current, entry))
                _entries.Remove(key);
        }
    }

    public static string DeploymentKey(string deploymentId) => $"deployment:{deploymentId}";
    public static string HostKey(string hostname) => $"host:{hostname.ToLowerInvariant()}";
    public static string BridgeKey(string bridgeName) => $"bridge:{bridgeName}";
}
