using System.Buffers.Binary;
using System.Text.Json;

namespace Awid.Runtime;

/// <summary>
/// Image builds on the Runtime Manager's socket. <c>POST /builds/{id}</c> carries the spec and the source in one body: a 4-byte big-endian length, that many bytes of JSON
/// (<see cref="BuildSpec"/>), then the source as tar.gz. <c>GET /builds/{id}</c>: state, digest and log; 404 after a restart of this process. <c>DELETE /builds/{id}</c> ends it.
/// </summary>
public static class BuildApiEndpoints
{
    public const long MaxRequestBytes = 80L * 1024 * 1024;
    private const int MaxSpecBytes = 1024 * 1024;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>The front of a request body, before the source.</summary>
    public static byte[] Frame(BuildSpec spec)
    {
        var json = JsonSerializer.SerializeToUtf8Bytes(spec, Json);
        var frame = new byte[4 + json.Length];
        BinaryPrimitives.WriteInt32BigEndian(frame, json.Length);
        json.CopyTo(frame, 4);
        return frame;
    }

    public static void Map(IEndpointRouteBuilder app, ImageBuilder builder, ILogger logger)
    {
        app.MapPost("/builds/{id}", async (string id, HttpContext http, CancellationToken ct) =>
        {
            if (!TenantNaming.IsValidDeploymentId(id)) return Results.BadRequest(new { error = "Invalid build ID" });
            if (http.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit) limit.MaxRequestBodySize = MaxRequestBytes;
            try
            {
                var length = new byte[4];
                await http.Request.Body.ReadExactlyAsync(length, ct);
                var size = BinaryPrimitives.ReadInt32BigEndian(length);
                if (size is <= 0 or > MaxSpecBytes) return Results.BadRequest(new { error = "Invalid build request" });
                var json = new byte[size];
                await http.Request.Body.ReadExactlyAsync(json, ct);
                if (JsonSerializer.Deserialize<BuildSpec>(json, Json) is not { } spec) return Results.BadRequest(new { error = "Invalid build request" });

                await builder.StartAsync(id, spec, http.Request.Body, ct);
                return Results.Accepted($"/builds/{id}");
            }
            catch (Exception ex) when (ex is ArgumentException or JsonException or EndOfStreamException) { return Results.Problem(ex is ArgumentException ? ex.Message : "Invalid build request.", statusCode: 400); }
            catch (BuilderUnavailableException ex) { return Results.Problem(ex.Message, statusCode: ex.Busy ? 409 : 503); }
            catch (FirewallNotVerifiedException ex) { return Results.Problem(ex.Message, statusCode: 503); }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                logger.LogError(ex, "Build {BuildId} could not be started", id);
                return Results.Problem("The build could not be started.", statusCode: 500);
            }
        });

        app.MapGet("/builds/{id}", (string id) => builder.Get(id) is { } status ? Results.Ok(status) : Results.NotFound());

        app.MapDelete("/builds/{id}", (string id) =>
        {
            builder.Cancel(id);
            return Results.NoContent();
        });

        // Whether this host builds images at all: the Deploy API offers automatic rebuilds only then.
        app.MapGet("/builder", () => Results.Ok(new { enabled = builder.Enabled }));
    }
}
