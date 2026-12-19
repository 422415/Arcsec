using System.Net;
using System.Security.Cryptography.X509Certificates;
using System.Security.Principal;

namespace Arcsec;

internal sealed record PairedDevice(IPAddress Address, byte[] Fingerprint);

internal sealed class PairedDevices
{
    // Upgrades share the existing pins, access settings and identity with older
    // builds so forgetting a device in either app revokes the same pairing.
    private static readonly string LocalData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
    private static readonly bool UseLegacyStore = !Directory.Exists(Path.Combine(LocalData, "Arcsec")) &&
        Directory.Exists(Path.Combine(LocalData, "LAN Share"));
    private static readonly string StorageName = UseLegacyStore ? "LAN Share" : "Arcsec";
    private static readonly string Root = Path.Combine(LocalData, StorageName);
    public static readonly PairedDevices Host = new("paired-host.txt");
    public static readonly PairedDevices Viewer = new("paired-viewer.txt");
    private static readonly string AccessFile = Path.Combine(Root, "paired-access.txt");

    public static (bool View, bool Control) ReadAccess()
    {
        try
        {
            return File.ReadAllText(AccessFile) switch {
                "ask" => (false, false), "view" => (true, false), "control" => (true, true),
                _ => throw new InvalidDataException("Check the saved access settings before sharing.")
            };
        }
        catch (FileNotFoundException) { return (true, true); }
        catch (DirectoryNotFoundException) { return (true, true); }
    }

    public static void SaveAccess(bool view, bool control)
    {
        Directory.CreateDirectory(Root);
        File.WriteAllText(AccessFile, !view ? "ask" : control ? "control" : "view");
    }
    private readonly string path;

    private PairedDevices(string name) => path = Path.Combine(Root, name);

    // A listener may outlive several connections. Subscribe before reading
    // its pin so a second window cannot forget it between the two operations.
    public PairedDevice? Watch(FileSystemWatcher changes, Action stop)
    {
        var folder = Path.GetDirectoryName(path)!;
        if (!Directory.Exists(folder)) return null;
        changes.Path = folder;
        changes.Filter = Path.GetFileName(path);
        changes.NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite;
        changes.Created += (_, _) => stop();
        changes.Changed += (_, _) => stop();
        changes.Renamed += (_, _) => stop();
        changes.Deleted += (_, _) => stop();
        changes.Error += (_, _) => stop();
        changes.EnableRaisingEvents = true;
        return Read();
    }

    public PairedDevice? Read()
    {
        try
        {
            var lines = File.ReadAllLines(path);
            if (lines.Length != 2 || lines[1].Length != 64) throw new FormatException();
            return new PairedDevice(LanAddress.Parse(lines[0]), Convert.FromHexString(lines[1]));
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
        catch (FormatException) { throw new InvalidDataException("The remembered device entry could not be read. Forget it and pair again."); }
    }

    public void Save(IPAddress address, byte[] fingerprint)
    {
        Directory.CreateDirectory(Root);
        var temp = Path.Combine(Root, $"{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllLines(temp, new[] { address.ToString(), Convert.ToHexString(fingerprint) });
            File.Move(temp, path, overwrite: true);
        }
        finally { File.Delete(temp); }
    }

    public void Forget() => File.Delete(path);

    public static X509Certificate2 OpenIdentity()
    {
        using var user = WindowsIdentity.GetCurrent();
        var lockName = UseLegacyStore ? "LanShare" : "Arcsec";
        using var mutex = new Mutex(false, $@"Local\{lockName}-DeviceIdentity-{user.User!.Value}");
        try
        {
            if (!mutex.WaitOne(TimeSpan.FromSeconds(5)))
                throw new InvalidOperationException("Another Arcsec window is setting up the device identity. Try again.");
        }
        catch (AbandonedMutexException) { } // The current process now owns the mutex.

        try
        {
            using var store = new X509Store($"{StorageName} Device Identity", StoreLocation.CurrentUser);
            store.Open(OpenFlags.ReadWrite);
            var now = DateTime.Now;
            var certificates = store.Certificates;
            try
            {
                var current = certificates.Cast<X509Certificate2>()
                    .Where(cert => cert.HasPrivateKey && cert.NotBefore <= now && now < cert.NotAfter)
                    .OrderByDescending(cert => cert.NotAfter).FirstOrDefault();
                if (current is not null) return new X509Certificate2(current);
            }
            finally
            {
                foreach (var certificate in certificates) certificate.Dispose();
            }
            using var created = Invitation.CreateDeviceIdentity();
            store.Add(created);
            return new X509Certificate2(created);
        }
        finally { mutex.ReleaseMutex(); }
    }
}
