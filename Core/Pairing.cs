using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Arcsec;

public static class LanAddress
{
    public static IPAddress Parse(string value)
    {
        if (!IPAddress.TryParse(value.Trim(), out var address) || !IsPrivate(address)
            || !string.Equals(address.ToString(), value.Trim(), StringComparison.Ordinal))
            throw new FormatException("Enter a private IPv4 address, such as 192.168.1.20.");
        return address;
    }

    public static bool IsPrivate(IPAddress address)
    {
        if (address.AddressFamily != AddressFamily.InterNetwork)
            return false;
        var bytes = address.GetAddressBytes();
        return bytes[0] == 10 || (bytes[0] == 172 && bytes[1] is >= 16 and <= 31)
            || (bytes[0] == 192 && bytes[1] == 168);
    }
}

public sealed class Pairing : IDisposable
{
    internal byte[] Token { get; }
    internal byte[] Fingerprint { get; }

    internal Pairing(byte[] token, byte[] fingerprint)
    {
        Token = token;
        Fingerprint = fingerprint;
    }

    public string Code
    {
        get
        {
            Span<byte> bytes = stackalloc byte[48];
            Token.CopyTo(bytes);
            Fingerprint.CopyTo(bytes[Token.Length..]);
            var code = Convert.ToBase64String(bytes).Replace('+', '-').Replace('/', '_');
            CryptographicOperations.ZeroMemory(bytes);
            return code;
        }
    }

    public static Pairing Parse(string input)
    {
        var code = input.Trim();
        if (code.Length != 64 || !code.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
            throw new FormatException("Paste the 64-character code from the host.");
        Span<byte> bytes = stackalloc byte[48];
        if (!Convert.TryFromBase64String(code.Replace('-', '+').Replace('_', '/'), bytes, out var written)
            || written != 48)
            throw new FormatException("The pairing code could not be read.");
        var pairing = new Pairing(bytes[..16].ToArray(), bytes[16..].ToArray());
        CryptographicOperations.ZeroMemory(bytes);
        return pairing;
    }

    public void Dispose() => CryptographicOperations.ZeroMemory(Token);
}

public sealed class Invitation : IDisposable
{
    private readonly bool ownsCertificate;
    private bool consumed;
    public bool IsInternet { get; }
    internal X509Certificate2 Certificate { get; }
    internal Pairing Pairing { get; }
    internal DateTimeOffset Expires { get; }
    public string Code => Pairing.Code;

    public Invitation() : this(null) { }

    public Invitation(X509Certificate2? deviceIdentity) : this(deviceIdentity, false) { }

    public static Invitation CreateInternet() => new(null, true);

    private Invitation(X509Certificate2? deviceIdentity, bool internet)
    {
        IsInternet = internet;
        Expires = DateTimeOffset.UtcNow.AddMinutes(internet ? 15 : 2);
        ownsCertificate = deviceIdentity is null;
        Certificate = deviceIdentity ?? CreateIdentity(Expires.AddMinutes(10));
        Pairing = new Pairing(RandomNumberGenerator.GetBytes(16), Certificate.GetCertHash(HashAlgorithmName.SHA256));
    }

    internal bool TryConsume(ReadOnlySpan<byte> token)
    {
        lock (Pairing)
        {
            if (consumed || DateTimeOffset.UtcNow >= Expires ||
                !CryptographicOperations.FixedTimeEquals(token, Pairing.Token)) return false;
            consumed = true;
            Pairing.Dispose();
            return true;
        }
    }

    public static X509Certificate2 CreateDeviceIdentity() => CreateIdentity(DateTimeOffset.UtcNow.AddYears(5), true);

    private static X509Certificate2 CreateIdentity(DateTimeOffset expires, bool persistent = false)
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest(persistent ? "CN=Arcsec Device" : "CN=Arcsec", key,
            HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        var roles = new OidCollection { new Oid("1.3.6.1.5.5.7.3.1") };
        if (persistent) roles.Add(new Oid("1.3.6.1.5.5.7.3.2"));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(roles, true));
        var issued = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), expires);
        if (OperatingSystem.IsWindows())
        {
            using (issued)
            {
                var pfx = issued.Export(X509ContentType.Pkcs12);
                var flags = X509KeyStorageFlags.UserKeySet;
                if (persistent) flags |= X509KeyStorageFlags.PersistKeySet;
                try { return X509CertificateLoader.LoadPkcs12(pfx, null, flags); }
                finally { CryptographicOperations.ZeroMemory(pfx); }
            }
        }
        return issued;
    }

    public void Dispose()
    {
        Pairing.Dispose();
        if (ownsCertificate) Certificate.Dispose();
    }
}

public sealed record DeviceAccess(X509Certificate2 Identity, byte[]? PeerFingerprint, Action<byte[]>? RememberPeer = null);
