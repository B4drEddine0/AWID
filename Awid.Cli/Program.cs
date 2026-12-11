using Awid.Cli;
using Awid.Cli.Configuration;

using var shutdown = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    // First Ctrl+C shuts down gracefully; a second one terminates immediately.
    if (!shutdown.IsCancellationRequested)
    {
        e.Cancel = true;
        if (CliApp.InterruptNotice(args) is { } notice) Console.WriteLine(notice);
        shutdown.Cancel();
    }
};

// A terminal closed (SIGHUP) or a service stop (SIGTERM) is a shutdown too: commands that hold a temporary credential must get to clean it up.
using var hangup = System.Runtime.InteropServices.PosixSignalRegistration.Create(System.Runtime.InteropServices.PosixSignal.SIGHUP, context => { context.Cancel = true; shutdown.Cancel(); });
using var terminate = System.Runtime.InteropServices.PosixSignalRegistration.Create(System.Runtime.InteropServices.PosixSignal.SIGTERM, context => { context.Cancel = true; shutdown.Cancel(); });

var app = new CliApp(Console.Out, Console.Error, new CliSettings());
return await app.RunAsync(args, shutdown.Token);
