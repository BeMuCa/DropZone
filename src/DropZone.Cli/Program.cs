using DropZone.Cli;
using DropZone.Core;
using DropZone.LocalSend;
using DropZone.Mtp;

// Ctrl+C has to reach the sender: it tells the other device to free the session it holds for us.
using var stop = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = !stop.IsCancellationRequested; // the second one ends a call that hangs
    stop.Cancel();
};

return await new CliApp(Console.Out, Console.Error, new MediaDevicesPhoneSource(), () =>
{
    // The tray app's own certificate, so a peer sees one device whichever process sends.
    var identity = SelfSignedCertificate.LoadOrCreate(Settings.IdentityPath);
    return (DeviceInfo.Desktop(Settings.Load().Alias, identity), identity);
}).RunAsync(args, stop.Token);
