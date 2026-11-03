using Awid.Cli.Tunnel;
using Awid.Contracts;

namespace Awid.Cli;

/// <summary>Human-readable progress output for <c>awid http</c>.</summary>
public sealed class ConsoleTunnelEvents(TextWriter output, Uri localOrigin) : ITunnelClientEvents
{
    private readonly object _gate = new();
    private bool _connectedBefore;

    // The first attempt is announced by the caller ("Requesting temporary tunnel..."); only reconnects are reported.
    public void Connecting(Uri gatewayUri)
    {
        if (_connectedBefore)
        {
            Write($"Connecting to {gatewayUri.GetLeftPart(UriPartial.Authority)} ...");
        }

        _connectedBefore = true;
    }

    public void Registered(RegisteredMessage registration)
    {
        lock (_gate)
        {
            output.WriteLine();
            output.WriteLine(registration.Anonymous ? "Tunnel status: online (temporary)" : "Tunnel status: online");
            output.WriteLine();
            output.WriteLine("Forwarding:");
            output.WriteLine(registration.PublicUrl);
            output.WriteLine($"    -> {localOrigin.GetLeftPart(UriPartial.Authority)}");
            output.WriteLine();
            if (registration.Anonymous)
            {
                var expires = registration.ExpiresAt is { } at ? $" or at {at.ToLocalTime():HH:mm}" : "";
                output.WriteLine($"Anyone with this URL can reach your application. It stops working when you press Ctrl+C{expires}.");
                output.WriteLine("Run 'awid login' for a stable subdomain of your choice.");
                output.WriteLine();
            }

            output.WriteLine("Press Ctrl+C to stop.");
            output.WriteLine();
            output.WriteLine("HTTP requests");
            output.WriteLine("-------------");
        }
    }

    public void RequestCompleted(string method, string path, int statusCode, TimeSpan elapsed) =>
        Write($"{DateTime.Now:HH:mm:ss}  {method,-7} {Truncate(path, 60),-60} {statusCode}  {elapsed.TotalMilliseconds,6:0}ms");

    public void Disconnected(string reason) => Write($"Disconnected: {reason}");

    public void Reconnecting(TimeSpan delay, int attempt) => Write($"Reconnecting in {delay.TotalSeconds:0.0}s (attempt {attempt}) ...");

    public void Warning(string message) => Write($"Warning: {message}");

    private void Write(string line)
    {
        lock (_gate)
        {
            output.WriteLine(line);
        }
    }

    private static string Truncate(string value, int length) => value.Length <= length ? value : value[..(length - 3)] + "...";
}
