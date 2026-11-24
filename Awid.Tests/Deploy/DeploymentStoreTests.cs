using Awid.Deploy;

namespace Awid.Tests.Deploy;

public sealed class DeploymentStoreTests
{
    private static DeploymentRecord MakeRecord(string id = "deploy-1", Guid? userId = null) => new()
    {
        DeploymentId = id,
        DeploymentName = "myapp",
        UserId = userId ?? Guid.Parse("11111111-0000-0000-0000-000000000001"),
        ImageRef = "registry.example.com/myapp@sha256:abc",
        CreatedAt = DateTimeOffset.UtcNow,
        PublicUrl = $"https://myapp.awid.tech",
    };

    private static readonly Guid UserA = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000001");
    private static readonly Guid UserB = Guid.Parse("bbbbbbbb-0000-0000-0000-000000000001");

    [Fact]
    public void Add_then_Get_returns_record()
    {
        var store = new DeploymentStore();
        var record = MakeRecord("d1");
        store.Add(record);

        var retrieved = store.Get("d1");
        Assert.NotNull(retrieved);
        Assert.Equal("d1", retrieved.DeploymentId);
    }

    [Fact]
    public void Get_unknown_id_returns_null()
    {
        var store = new DeploymentStore();
        Assert.Null(store.Get("ghost"));
    }

    [Fact]
    public void Remove_returns_true_and_Get_returns_null()
    {
        var store = new DeploymentStore();
        store.Add(MakeRecord("d1"));

        Assert.True(store.Remove("d1"));
        Assert.Null(store.Get("d1"));
    }

    [Fact]
    public void Remove_nonexistent_returns_false()
    {
        var store = new DeploymentStore();
        Assert.False(store.Remove("ghost"));
    }

    [Fact]
    public void GetForUser_returns_only_that_users_records()
    {
        var store = new DeploymentStore();
        store.Add(MakeRecord("d1", UserA));
        store.Add(MakeRecord("d2", UserA));
        store.Add(MakeRecord("d3", UserB));

        var forA = store.GetForUser(UserA);
        Assert.Equal(2, forA.Count);
        Assert.All(forA, r => Assert.Equal(UserA, r.UserId));

        var forB = store.GetForUser(UserB);
        Assert.Single(forB);
        Assert.Equal(UserB, forB[0].UserId);
    }

    [Fact]
    public void CountForUser_returns_correct_count()
    {
        var store = new DeploymentStore();
        store.Add(MakeRecord("d1", UserA));
        store.Add(MakeRecord("d2", UserA));
        store.Add(MakeRecord("d3", UserB));

        Assert.Equal(2, store.CountForUser(UserA));
        Assert.Equal(1, store.CountForUser(UserB));
        Assert.Equal(0, store.CountForUser(Guid.NewGuid()));
    }

    [Fact]
    public void CountForUser_decrements_after_remove()
    {
        var store = new DeploymentStore();
        store.Add(MakeRecord("d1", UserA));
        store.Add(MakeRecord("d2", UserA));

        Assert.Equal(2, store.CountForUser(UserA));

        store.Remove("d1");
        Assert.Equal(1, store.CountForUser(UserA));
    }

    [Fact]
    public void Add_overwrites_existing_record_with_same_id()
    {
        var store = new DeploymentStore();
        store.Add(MakeRecord("d1", UserA));

        var updated = MakeRecord("d1", UserB);
        store.Add(updated);

        var retrieved = store.Get("d1");
        Assert.Equal(UserB, retrieved!.UserId);
    }
}
