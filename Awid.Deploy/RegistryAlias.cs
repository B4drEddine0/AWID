using System.Text;
using Microsoft.Extensions.Options;

namespace Awid.Deploy;

/// <summary>
/// The registry's own host name names the cloud account it lives in: users never see it. They use <see cref="DeployOptions.PublicRegistryHost"/>, which the Gateway serves as a registry
/// (it forwards to the real one). Requests may name either; what is stored, and what the Runtime Manager pulls from, is the real host; every answer carries the public one.
/// </summary>
public sealed class RegistryAlias(IOptions<DeployOptions> options)
{
    private string Real => options.Value.AcrHostname;
    private string Public => options.Value.PublicRegistryHost;

    private bool Active => Public.Length > 0 && Real.Length > 0 && !string.Equals(Public, Real, StringComparison.OrdinalIgnoreCase);

    /// <summary>An image reference as it is stored.</summary>
    public string ToInternal(string image) =>
        Active && image?.StartsWith(Public + "/", StringComparison.OrdinalIgnoreCase) == true ? Real + image[Public.Length..] : image;

    /// <summary>Text for a user.</summary>
    public string ToPublic(string text) => Active ? text.Replace(Real, Public, StringComparison.OrdinalIgnoreCase) : text;

    /// <summary>The outermost middleware: no answer of this API names the real host, whatever endpoint, error or recorded message it comes from. An app's own log is passed on untouched.</summary>
    public async Task InvokeAsync(HttpContext http, RequestDelegate next)
    {
        if (!Active || http.Request.Path.Value?.EndsWith("/logs", StringComparison.Ordinal) == true)
        {
            await next(http);
            return;
        }

        var original = http.Response.Body;
        using var buffer = new MemoryStream();
        http.Response.Body = buffer;
        try { await next(http); }
        finally { http.Response.Body = original; }

        if (buffer.Length == 0) return;
        var text = Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
        var changed = ToPublic(text);
        var bytes = ReferenceEquals(changed, text) || changed == text ? buffer.GetBuffer().AsMemory(0, (int)buffer.Length) : Encoding.UTF8.GetBytes(changed);
        if (http.Response.ContentLength is not null) http.Response.ContentLength = bytes.Length;
        await original.WriteAsync(bytes, http.RequestAborted);
    }
}
