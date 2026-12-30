using System.Security.Cryptography;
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
    private static readonly string AndroidFile = Path.Combine(Root, "android-quality.txt");
    private static readonly string DesktopFile = Path.Combine(Root, "desktop-settings.txt");

    public sealed record DesktopSettings(VideoProfile? Profile, bool Automatic, bool Direct, bool LowLatency,
        bool LocalCursor, bool MinimizeToTray);

    public static DesktopSettings ReadDesktopSettings()
    {
        var lines = File.Exists(DesktopFile) ? File.ReadAllLines(DesktopFile) : [];
        return new(VideoProfile.Choices.FirstOrDefault(p => p.Name == lines.FirstOrDefault()),
            !lines.Contains("fixed"), !lines.Contains("bitmap"), lines.Contains("low-latency"),
            lines.Contains("local-cursor"), !lines.Contains("taskbar"));
    }

    public static void SaveDesktopSettings(DesktopSettings settings)
    {
        Directory.CreateDirectory(Root);
        List<string> lines = [settings.Profile?.Name ?? "recommended"];
        if (!settings.Automatic) lines.Add("fixed");
        if (!settings.Direct) lines.Add("bitmap");
        if (settings.LowLatency) lines.Add("low-latency");
        if (settings.LocalCursor) lines.Add("local-cursor");
        if (!settings.MinimizeToTray) lines.Add("taskbar");
        File.WriteAllLines(DesktopFile, lines);
    }

    public static (VideoProfile? Profile, bool Automatic) ReadAndroidQuality()
    {
        if (!File.Exists(AndroidFile)) return (null, true);
        var fields = File.ReadAllLines(AndroidFile);
        return (VideoProfile.AndroidChoices.FirstOrDefault(p => p.Name == fields.ElementAtOrDefault(0)),
            fields.ElementAtOrDefault(1) != "fixed");
    }

    public static void SaveAndroidQuality(VideoProfile? profile, bool automatic)
    {
        Directory.CreateDirectory(Root);
        File.WriteAllLines(AndroidFile, [profile?.Name ?? "", automatic ? "auto" : "fixed"]);
    }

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
        if (this == Viewer) changes.Filters.Add(Path.GetFileName(InternetFile));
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
        if (this == Viewer) DisableInternet();
        var temp = Path.Combine(Root, $"{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllLines(temp, new[] { address.ToString(), Convert.ToHexString(fingerprint) });
            File.Move(temp, path, overwrite: true);
        }
        finally { File.Delete(temp); }
    }

    // Keep the iroh identity private to this user and this pairing. The
    // transport code never grants access in place of the saved TLS pin.
    private static readonly string InternetFile = Path.Combine(Root, "internet.bin");
    public static bool InternetEnabled => File.Exists(InternetFile);

    public static void EnableInternet()
    {
        var viewer = Viewer.Read() ?? throw new InvalidOperationException("Pair a viewer first.");
        var secret = RandomNumberGenerator.GetBytes(48);
        File.WriteAllBytes(InternetFile, ProtectedData.Protect(
            secret, viewer.Fingerprint, DataProtectionScope.CurrentUser));
    }

    public static byte[] InternetSecret(PairedDevice viewer) =>
        ProtectedData.Unprotect(File.ReadAllBytes(InternetFile),
            viewer.Fingerprint, DataProtectionScope.CurrentUser);

    public static void DisableInternet() => File.Delete(InternetFile);

    public void Forget()
    {
        File.Delete(path);
        if (this == Viewer) DisableInternet();
    }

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
