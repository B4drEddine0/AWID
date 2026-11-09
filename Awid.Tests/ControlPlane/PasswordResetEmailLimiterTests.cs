using Microsoft.Extensions.Options;
using Awid.ControlPlane;
using Awid.ControlPlane.Services;

namespace Awid.Tests.ControlPlane;

/// <summary>
/// Unit tests for <see cref="PasswordResetEmailLimiter"/>.
/// No database required — these run in every CI environment.
/// </summary>
public sealed class PasswordResetEmailLimiterTests
{
    private static PasswordResetEmailLimiter Create(int permitsPerHour) =>
        new(Options.Create(new ControlPlaneOptions { PasswordResetEmailRequestsPerHour = permitsPerHour }));

    // ---- TryAcquire permit counting --------------------------------------------------

    [Fact]
    public void TryAcquire_allows_up_to_the_permit_limit()
    {
        var limiter = Create(permitsPerHour: 3);
        Assert.True(limiter.TryAcquire("user@example.com"));
        Assert.True(limiter.TryAcquire("user@example.com"));
        Assert.True(limiter.TryAcquire("user@example.com"));
    }

    [Fact]
    public void TryAcquire_returns_false_once_limit_is_exceeded()
    {
        var limiter = Create(permitsPerHour: 2);
        limiter.TryAcquire("user@example.com");
        limiter.TryAcquire("user@example.com");

        // Third call exceeds the limit.
        Assert.False(limiter.TryAcquire("user@example.com"));
    }

    // ---- Email isolation ------------------------------------------------------------

    [Fact]
    public void TryAcquire_different_emails_have_independent_limits()
    {
        var limiter = Create(permitsPerHour: 1);

        // Exhaust the limit for email A.
        Assert.True(limiter.TryAcquire("alice@example.com"));
        Assert.False(limiter.TryAcquire("alice@example.com"));

        // Email B is entirely unaffected.
        Assert.True(limiter.TryAcquire("bob@example.com"));
    }

    // ---- Normalization / same-bucket guarantee --------------------------------------

    /// <summary>
    /// Two callers passing the same pre-normalized email address (regardless of their
    /// source IP) must share the same rate-limit bucket. This verifies the invariant
    /// that multiple IPs attacking the same inbox cannot each get a full quota.
    /// </summary>
    [Fact]
    public void TryAcquire_same_email_from_multiple_callers_shares_one_bucket()
    {
        var limiter = Create(permitsPerHour: 2);

        // Caller 1 (simulating IP A) uses one permit.
        Assert.True(limiter.TryAcquire("victim@example.com"));

        // Caller 2 (simulating IP B) uses the remaining permit.
        Assert.True(limiter.TryAcquire("victim@example.com"));

        // Neither caller can acquire another permit — the shared bucket is exhausted.
        Assert.False(limiter.TryAcquire("victim@example.com"));
    }

    /// <summary>
    /// <see cref="PasswordResetEmailLimiter.TryAcquire"/> hashes whatever string it receives.
    /// The caller is responsible for normalizing before calling. This test confirms that the
    /// limiter treats the same pre-normalized string consistently across calls.
    /// </summary>
    [Fact]
    public void TryAcquire_same_normalized_string_always_maps_to_same_bucket()
    {
        var limiter = Create(permitsPerHour: 1);

        // After AccountService.NormalizeEmail, all case variants of an email become
        // the same string. If the caller normalizes before calling TryAcquire, the
        // limiter sees the same key on every call.
        const string normalized = "user@example.com";

        Assert.True(limiter.TryAcquire(normalized));
        Assert.False(limiter.TryAcquire(normalized)); // same string → same bucket
    }

    // ---- HashEmail internals --------------------------------------------------------

    [Fact]
    public void HashEmail_is_deterministic()
    {
        var h1 = PasswordResetEmailLimiter.HashEmail("user@example.com");
        var h2 = PasswordResetEmailLimiter.HashEmail("user@example.com");
        Assert.Equal(h1, h2);
    }

    [Fact]
    public void HashEmail_different_emails_produce_different_hashes()
    {
        var h1 = PasswordResetEmailLimiter.HashEmail("user@example.com");
        var h2 = PasswordResetEmailLimiter.HashEmail("other@example.com");
        Assert.NotEqual(h1, h2);
    }

    [Fact]
    public void HashEmail_case_sensitive_so_normalization_must_happen_before_calling()
    {
        // The limiter hashes exactly what it receives. Different casings → different hashes.
        // AccountService.NormalizeEmail must be called by the caller before TryAcquire.
        var lower = PasswordResetEmailLimiter.HashEmail("user@example.com");
        var upper = PasswordResetEmailLimiter.HashEmail("USER@EXAMPLE.COM");
        Assert.NotEqual(lower, upper);
    }

    [Fact]
    public void HashEmail_does_not_contain_raw_email()
    {
        var hash = PasswordResetEmailLimiter.HashEmail("user@example.com");
        Assert.DoesNotContain("user", hash, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("example", hash, StringComparison.OrdinalIgnoreCase);
    }
}
