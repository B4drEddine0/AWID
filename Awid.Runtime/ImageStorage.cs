using Docker.DotNet;
using Docker.DotNet.Models;
using Microsoft.Extensions.Options;

namespace Awid.Runtime;

/// <summary>A pulled image would not fit within the configured image storage (a single image too large is an <see cref="ImagePolicyException"/>).</summary>
public sealed class ImageStorageException(string message) : InvalidOperationException(message);

/// <summary>
/// Disk consumed by TENANT IMAGES. A container's disk quota covers only its writable layer; the layers of the image it runs sit in the engine's image store, outside every
/// quota, and nothing else bounds them. Two limits (<see cref="CapacityOptions.MaxImageSizeMb"/>, <see cref="CapacityOptions.MaxTotalImageStorageMb"/>) and a garbage
/// collector keep that store bounded. "Tenant image" means an image with a repo digest under the configured registry host: the infrastructure images (Caddy, PostgreSQL), the
/// quota test image and anything else on the host are never counted, never removed.
///
/// What cannot be done: the size of an image is only known AFTER the engine has pulled it (the registry's manifest would need a second, authenticated API), so one pull can
/// transiently use up to one image's size beyond the limits per concurrent start (starts are bounded by capacity); an image over the limit is removed again at once.
/// </summary>
public sealed class ImageStorage(IDockerClient docker, IOptions<RuntimeOptions> options, TimeProvider time, ILogger<ImageStorage> logger)
{
    private readonly object _sync = new();
    private readonly Dictionary<string, DateTimeOffset> _unusedSince = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTimeOffset> _pulledAt = new(StringComparer.Ordinal);
    private int _pulls;

    /// <summary>An image pulled this recently is never collected: it is not yet used by a container, but the start that pulled it is about to create one.</summary>
    public static readonly TimeSpan PullGrace = TimeSpan.FromMinutes(10);

    private sealed record LocalImage(string Id, long SizeBytes);

    /// <summary>
    /// Marks a pull in flight (from the start of the pull until its image is verified). While any pull is in flight nothing is collected: between the end of a pull and its
    /// verification the image is not yet known to be wanted, and a concurrent collection would remove it from under the start that pulled it.
    /// </summary>
    public IDisposable BeginPull()
    {
        Interlocked.Increment(ref _pulls);
        return new PullScope(this);
    }

    private sealed class PullScope(ImageStorage owner) : IDisposable
    {
        private int _disposed;
        public void Dispose() { if (Interlocked.Exchange(ref _disposed, 1) == 0) Interlocked.Decrement(ref owner._pulls); }
    }

    private string Prefix => options.Value.AcrHostname.ToLowerInvariant() + "/";

    private async Task<(List<LocalImage> Tenant, HashSet<string> InUse)> ReadAsync(CancellationToken ct)
    {
        var images = await docker.Images.ListImagesAsync(new ImagesListParameters { All = false }, ct);
        var tenant = images
            .Where(i => i.RepoDigests is { Count: > 0 } && i.RepoDigests.Any(d => d.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase)))
            .Select(i => new LocalImage(i.ID, i.Size)).ToList();

        var containers = await docker.Containers.ListContainersAsync(new ContainersListParameters { All = true }, ct);   // stopped ones too: they may be started again
        return (tenant, [.. containers.Select(c => c.ImageID)]);
    }

    private static long Mb(long bytes) => (bytes + 1024 * 1024 - 1) / (1024 * 1024);

    /// <summary>Total bytes of tenant images on the host.</summary>
    public async Task<long> TotalBytesAsync(CancellationToken ct) => (await ReadAsync(ct)).Tenant.Sum(i => i.SizeBytes);

    /// <summary>Before a pull: if the store is already at its limit, free what is unused (at once, regardless of retention) and refuse when that is not enough.</summary>
    public async Task EnsureRoomAsync(CancellationToken ct)
    {
        if (options.Value.Capacity.MaxTotalImageStorageMb is not { } budget) return;
        if (Mb(await TotalBytesAsync(ct)) < budget) return;

        await CollectAsync(TimeSpan.Zero, ct);
        var total = Mb(await TotalBytesAsync(ct));
        if (total >= budget)
            throw new ImageStorageException($"The image store is full ({total} MB of {budget} MB, all of it in use); no new image can be pulled.");
    }

    private bool RecentlyPulled(string imageId, DateTimeOffset now)
    {
        lock (_sync) return _pulledAt.TryGetValue(imageId, out var at) && now - at < PullGrace;
    }

    /// <summary>After a pull: the image must be within the per-image limit and the store within its total. An image that is not acceptable is removed again (when unused).</summary>
    public async Task VerifyPulledAsync(ImageInspectResponse image, CancellationToken ct)
    {
        var o = options.Value;
        lock (_sync) _pulledAt[image.ID] = time.GetUtcNow();   // protected from collection until the start that pulled it has created its container
        if (o.Capacity.MaxImageSizeMb is { } maxImage && Mb(image.Size) > maxImage)
        {
            await TryRemoveAsync(image.ID, ct);
            throw new ImagePolicyException($"The image is {Mb(image.Size)} MB, over the limit of {maxImage} MB per image.");
        }

        if (o.Capacity.MaxTotalImageStorageMb is { } budget && Mb(await TotalBytesAsync(ct)) > budget)
        {
            await CollectAsync(TimeSpan.Zero, ct, ownPulls: 1);   // the image just pulled is not yet used by a container but is protected by its pull grace
            var total = Mb(await TotalBytesAsync(ct));
            if (total > budget)
            {
                await TryRemoveAsync(image.ID, ct);
                throw new ImageStorageException($"The image store would hold {total} MB, over its limit of {budget} MB; the image was removed again.");
            }
        }
    }

    /// <summary>
    /// Removes tenant images that no container uses and that have been unused for at least <paramref name="retention"/>. An image pulled within <see cref="PullGrace"/> is skipped (an image
    /// Returns how many images were removed.
    /// </summary>
    public async Task<int> CollectAsync(TimeSpan retention, CancellationToken ct, int ownPulls = 0)
    {

        if (Volatile.Read(ref _pulls) > ownPulls)
        {
            logger.LogDebug("Image collection skipped: a pull is in flight");
            return 0;
        }

        var (tenant, inUse) = await ReadAsync(ct);
        var now = time.GetUtcNow();
        var removed = 0;
        foreach (var image in tenant)
        {
            if (inUse.Contains(image.Id) || RecentlyPulled(image.Id, now))
            {
                lock (_sync) _unusedSince.Remove(image.Id);
                continue;
            }

            DateTimeOffset since;
            lock (_sync) since = _unusedSince.TryGetValue(image.Id, out var first) ? first : (_unusedSince[image.Id] = now);
            if (now - since < retention) continue;

            if (await TryRemoveAsync(image.Id, ct)) { removed++; lock (_sync) _unusedSince.Remove(image.Id); logger.LogInformation("Removed unused tenant image {Image} ({Mb} MB)", image.Id[..Math.Min(19, image.Id.Length)], Mb(image.SizeBytes)); }
        }

        lock (_sync)
        {
            foreach (var stale in _unusedSince.Keys.Where(id => tenant.All(t => t.Id != id)).ToList()) _unusedSince.Remove(stale);   // gone by other means
            foreach (var old in _pulledAt.Where(kv => now - kv.Value >= PullGrace).Select(kv => kv.Key).ToList()) _pulledAt.Remove(old);
        }
        return removed;
    }

    /// <summary>Removes an image only if the engine allows it (never forced: an image a container uses is refused by the engine as well).</summary>
    private async Task<bool> TryRemoveAsync(string imageId, CancellationToken ct)
    {
        try
        {
            await docker.Images.DeleteImageAsync(imageId, new ImageDeleteParameters { Force = false }, ct);
            return true;
        }
        catch (Exception ex) when (ex is DockerApiException or DockerImageNotFoundException)
        {
            logger.LogDebug(ex, "Image {Image} was not removed", imageId);
            return false;
        }
    }
}

/// <summary>Runs <see cref="ImageStorage.CollectAsync"/> every <see cref="RuntimeOptions.ImageCollectionInterval"/>.</summary>
public sealed class ImageGarbageCollector(ImageStorage storage, IOptions<RuntimeOptions> options, ILogger<ImageGarbageCollector> logger) : BackgroundService
{
    /// <summary>A zero or negative interval would make the loop spin on Docker; it is replaced by the 15-minute default (and logged once at start).</summary>
    public static TimeSpan EffectiveInterval(TimeSpan configured) => configured > TimeSpan.Zero ? configured : TimeSpan.FromMinutes(15);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (options.Value.ImageCollectionInterval <= TimeSpan.Zero)
            logger.LogWarning("Runtime:ImageCollectionInterval must be positive; using {Default}.", EffectiveInterval(TimeSpan.Zero));

        while (!stoppingToken.IsCancellationRequested)
        {
            await Task.Delay(EffectiveInterval(options.Value.ImageCollectionInterval), stoppingToken);
            try { await storage.CollectAsync(options.Value.ImageRetention, stoppingToken); }
            catch (Exception ex) when (ex is not OperationCanceledException) { logger.LogWarning(ex, "Image collection failed; it runs again at the next interval"); }
        }
    }
}
