using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Awid.Gateway.Billing.Paddle;

/// <summary>
/// Paddle's webhook signature (<c>Paddle-Signature: ts=1671552777;h1=eb4d…</c>): an HMAC-SHA256, keyed with the notification destination's secret, of <c>{ts}:{raw body}</c>, in hex.
/// The body is verified exactly as received (never re-serialized). During a secret rotation the header carries several <c>h1</c>: one match is enough. The timestamp must be within
/// the tolerance of now, so an old signed request cannot be replayed later (and an event replayed within it is recognised by its id and changes nothing).
/// </summary>
public static class PaddleSignature
{
    public const string HeaderName = "Paddle-Signature";

    /// <summary>Why the signature is not valid, or null when it is. Never includes the secret or the body.</summary>
    public static string? Problem(string? header, ReadOnlySpan<byte> body, string secret, DateTimeOffset now, TimeSpan tolerance)
    {
        if (string.IsNullOrWhiteSpace(header)) return "no Paddle-Signature header";
        if (string.IsNullOrEmpty(secret)) return "no webhook secret configured";
        string? timestamp = null;
        var signatures = new List<byte[]>();
        foreach (var part in header.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var equals = part.IndexOf('=');
            if (equals <= 0) return "a malformed Paddle-Signature header";
            var (key, value) = (part[..equals], part[(equals + 1)..]);
            if (key == "ts")
            {
                if (timestamp is not null || value.Length is 0 or > 12 || !value.All(char.IsAsciiDigit)) return "a malformed Paddle-Signature timestamp";
                timestamp = value;
            }
            else if (key == "h1")
            {
                if (value.Length != 64 || !value.All(char.IsAsciiHexDigit)) return "a malformed Paddle-Signature signature";
                signatures.Add(Convert.FromHexString(value));
            }
            // Other keys are ignored: a later signature scheme must not break this one.
        }
        if (timestamp is null || signatures.Count == 0) return "a Paddle-Signature header without a timestamp or a signature";

        var signedAt = DateTimeOffset.FromUnixTimeSeconds(long.Parse(timestamp, NumberStyles.None, CultureInfo.InvariantCulture));
        if ((now - signedAt).Duration() > tolerance) return $"a signature made at {signedAt:u}, outside the {tolerance.TotalSeconds:0} second tolerance";

        var expected = Compute(timestamp, body, secret);
        foreach (var signature in signatures)
        {
            if (CryptographicOperations.FixedTimeEquals(signature, expected)) return null;
        }
        return "a signature that does not match";
    }

    /// <summary>A header for <paramref name="body"/> signed at <paramref name="at"/> (what Paddle sends; used by the tests).</summary>
    public static string Sign(ReadOnlySpan<byte> body, string secret, DateTimeOffset at)
    {
        var timestamp = at.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        return $"ts={timestamp};h1={Convert.ToHexStringLower(Compute(timestamp, body, secret))}";
    }

    private static byte[] Compute(string timestamp, ReadOnlySpan<byte> body, string secret)
    {
        using var hmac = IncrementalHash.CreateHMAC(HashAlgorithmName.SHA256, Encoding.UTF8.GetBytes(secret));
        hmac.AppendData(Encoding.ASCII.GetBytes(timestamp + ":"));
        hmac.AppendData(body);
        return hmac.GetHashAndReset();
    }
}
