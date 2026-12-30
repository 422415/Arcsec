using Arcsec;

if (args.Length == 0) return LinuxWindow.Run();

bool software = args.LastOrDefault() == "--software";
if (software) args = args[..^1];
bool viewing = args is ["view", _];
if (!viewing && args is not ["host", _, _])
{
    Console.Error.WriteLine("Arcsec.Linux                                  Open the desktop app");
    Console.Error.WriteLine("Arcsec.Linux host HOST_PRIVATE_IP VIEWER_PRIVATE_IP [--software]");
    Console.Error.WriteLine("Arcsec.Linux view HOST_PRIVATE_IP [--software]");
    return args is ["--help"] ? 0 : 2;
}

using var stop = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
string? code = null;
if (viewing)
{
    Console.Write("One-time invitation from the host: ");
    try { code = await Task.Run(Console.ReadLine).WaitAsync(stop.Token); }
    catch (OperationCanceledException) { return 0; }
}
var stream = new LinuxStream(software, stop,
    (viewer, invitation) => {
        Console.WriteLine($"View only from {viewer}. Share this one-time code privately. Ctrl+C stops sharing.");
        Console.WriteLine(invitation);
    },
    async (peer, token) => {
        Console.Write($"Allow {peer} to view one monitor without control? Type yes and select a screen within 30 seconds. ");
        return await Task.Run(Console.ReadLine, token).WaitAsync(token) == "yes";
    }, Console.Error.WriteLine);
var error = await stream.RunAsync(args[1], viewing ? null : args[2], code);
if (error is null) return 0;
Console.Error.WriteLine(error);
return 1;
