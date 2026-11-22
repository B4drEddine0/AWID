namespace Awid.Gateway.Registry;

/// <summary>
/// Wakes the registry janitor early. A revoke or a failed issuance calls <see cref="Nudge"/> so the Azure resources are deleted within seconds instead of at the next
/// scheduled pass. Many nudges before the janitor wakes are one wake-up (the janitor claims everything that is due), and a nudge can never be lost: if no one is
/// waiting yet, the next wait returns immediately.
/// </summary>
public sealed class RegistryJanitorSignal
{
    private readonly SemaphoreSlim _signal = new(0, 1);

    /// <summary>Test hook: true when a nudge has not been consumed yet.</summary>
    public bool IsPending => _signal.CurrentCount > 0;

    public void Nudge()
    {
        try
        {
            _signal.Release();
        }
        catch (SemaphoreFullException)
        {
            // already nudged: one wake-up covers all of them
        }
    }

    /// <summary>Returns true when nudged, false when <paramref name="timeout"/> elapsed first.</summary>
    public Task<bool> WaitAsync(TimeSpan timeout, CancellationToken cancellationToken) => _signal.WaitAsync(timeout, cancellationToken);
}
