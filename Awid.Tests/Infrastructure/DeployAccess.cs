using Awid.ControlPlane.Data;

namespace Awid.Tests.Infrastructure;

/// <summary>
/// What a test gives an account so that it may use AWID Deploy: an ACTIVE subscription to a paid plan (Deploy requires Starter, Pro or Business; the Free plan and the former beta
/// allowlist grant nothing). Written as an administrator's grant, which counts like a paid subscription.
/// </summary>
public static class DeployAccess
{
    public static Subscription PaidPlan(Guid userId, string plan = "business", DateTimeOffset? now = null)
    {
        var at = now ?? DateTimeOffset.UtcNow;
        return new Subscription
        {
            Id = Guid.CreateVersion7(), UserId = userId, Product = "deploy", Plan = plan, Status = SubscriptionStatuses.Active, Source = SubscriptionSources.Admin,
            StartsAt = at.AddDays(-1), EndsAt = at.AddDays(30), CreatedAt = at.AddDays(-1), AmountMinor = 0, Currency = "USD",
        };
    }
}
