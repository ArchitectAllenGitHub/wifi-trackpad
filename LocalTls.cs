using System.Net;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

[SupportedOSPlatform("windows")]
internal static class LocalTls
{
    private const string RootName = "CN=Wi-Fi Trackpad Local CA";
    private const string ProfileName = "WifiTrackpad.mobileconfig";
    private const string ServerAuthentication = "1.3.6.1.5.5.7.3.1";

    public static X509Certificate2 CreateServerCertificate(
        string directory, IEnumerable<IPAddress> addresses, out string profilePath)
    {
        Directory.CreateDirectory(directory);
        using var setupLock = File.Open(Path.Combine(directory, "setup.lock"), FileMode.OpenOrCreate,
            FileAccess.ReadWrite, FileShare.None);
        using var root = LoadOrCreateRoot(Path.Combine(directory, "root.cer"));

        var now = DateTimeOffset.UtcNow;
        var rootExpiration = new DateTimeOffset(root.NotAfter.ToUniversalTime());
        if (rootExpiration <= now)
            throw new InvalidOperationException("触摸板根证书已到期，请更新根证书并在 iPhone 上重新信任。");
        var expires = now.AddDays(90) < rootExpiration ? now.AddDays(90) : rootExpiration;

        profilePath = Path.Combine(directory, ProfileName);
        if (!File.Exists(profilePath))
            WriteProfile(profilePath, root);

        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=Wi-Fi Trackpad", key,
            HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName("localhost");
        names.AddIpAddress(IPAddress.Loopback);
        foreach (var address in addresses.Distinct())
            names.AddIpAddress(address);
        request.CertificateExtensions.Add(names.Build());
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(
            X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            new OidCollection { new(ServerAuthentication) }, false));
        using var certificate = request.Create(root, now.AddMinutes(-2), expires, RandomNumberGenerator.GetBytes(16));
        using var withKey = certificate.CopyWithPrivateKey(key);
        // Windows Schannel 需要能够从系统密钥存储读取服务器私钥。
        return ImportWithPrivateKey(withKey, X509KeyStorageFlags.UserKeySet);
    }

    private static X509Certificate2 LoadOrCreateRoot(string path)
    {
        using var store = new X509Store(StoreName.My, StoreLocation.CurrentUser);
        store.Open(File.Exists(path) ? OpenFlags.ReadOnly : OpenFlags.ReadWrite);
        if (File.Exists(path))
        {
            using var publicCertificate = X509CertificateLoader.LoadCertificateFromFile(path);
            var matches = store.Certificates.Find(X509FindType.FindByThumbprint, publicCertificate.Thumbprint, false);
            var root = matches.OfType<X509Certificate2>().FirstOrDefault(certificate => certificate.HasPrivateKey);
            foreach (var match in matches)
            {
                if (!ReferenceEquals(match, root))
                    match.Dispose();
            }
            return root ?? throw new InvalidOperationException(
                "当前 Windows 用户缺少触摸板根证书私钥。请使用首次启动时的 Windows 账户。");
        }

        using var key = RSA.Create(3072);
        var request = new CertificateRequest(RootName, key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, true, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(
            X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
        var now = DateTimeOffset.UtcNow;
        using var generated = request.CreateSelfSigned(now.AddDays(-1), now.AddYears(5));
        var saved = ImportWithPrivateKey(generated,
            X509KeyStorageFlags.UserKeySet | X509KeyStorageFlags.PersistKeySet);
        try
        {
            store.Add(saved);
            File.WriteAllBytes(path + ".tmp", saved.RawData);
            File.Move(path + ".tmp", path);
            return saved;
        }
        catch
        {
            saved.Dispose();
            throw;
        }
    }

    private static X509Certificate2 ImportWithPrivateKey(X509Certificate2 certificate, X509KeyStorageFlags flags)
    {
        var password = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var bundle = certificate.Export(X509ContentType.Pkcs12, password);
        try
        {
            return X509CertificateLoader.LoadPkcs12(bundle, password, flags);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bundle);
        }
    }

    private static void WriteProfile(string path, X509Certificate2 root)
    {
        var identifier = $"local.wifitrackpad.{root.Thumbprint.ToLowerInvariant()}";
        var profile = $"""
            <?xml version="1.0" encoding="UTF-8"?>
            <!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
            <plist version="1.0">
              <dict>
                <key>PayloadType</key><string>Configuration</string>
                <key>PayloadVersion</key><integer>1</integer>
                <key>PayloadIdentifier</key><string>{identifier}</string>
                <key>PayloadUUID</key><string>{Guid.NewGuid():D}</string>
                <key>PayloadDisplayName</key><string>Wi-Fi 触摸板证书</string>
                <key>PayloadContent</key>
                <array>
                  <dict>
                    <key>PayloadType</key><string>com.apple.security.root</string>
                    <key>PayloadVersion</key><integer>1</integer>
                    <key>PayloadIdentifier</key><string>{identifier}.ca</string>
                    <key>PayloadUUID</key><string>{Guid.NewGuid():D}</string>
                    <key>PayloadDisplayName</key><string>Wi-Fi Trackpad Local CA</string>
                    <key>PayloadCertificateFileName</key><string>WifiTrackpadRoot.cer</string>
                    <key>PayloadContent</key><data>{Convert.ToBase64String(root.RawData)}</data>
                  </dict>
                </array>
              </dict>
            </plist>
            """;
        File.WriteAllText(path + ".tmp", profile, new UTF8Encoding(false));
        File.Move(path + ".tmp", path);
    }
}
