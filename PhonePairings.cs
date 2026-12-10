using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;

internal sealed class PhonePairings(string dataDirectory, IDataProtectionProvider protection, ILogger logger)
{
    public const string ClientAuthentication = "1.3.6.1.5.5.7.3.2";
    public const int NonceLength = 16;
    public const int ProofLength = 16;
    private const int SecretLength = 32;
    private const string PairingPurpose = "WifiTrackpad.PhonePairing.v1";
    private const string DirectoryName = "phones";
    private const string RecordExtension = ".phone";
    private readonly string directory = Path.Combine(dataDirectory, DirectoryName);
    private readonly IDataProtector protector = protection.CreateProtector(PairingPurpose);
    private readonly Lazy<Dictionary<string, Registration>> registrations = new(() =>
        Load(Path.Combine(dataDirectory, DirectoryName), protection.CreateProtector(PairingPurpose), logger));

    private sealed record Registration(string Fingerprint, DateTimeOffset ExpiresAt, byte[] Secret);

    public bool HasPhones => registrations.Value.Count > 0;

    public void Register(X509Certificate2 certificate)
    {
        var fingerprint = Fingerprint(certificate);
        var record = new Registration(fingerprint, new DateTimeOffset(certificate.NotAfter),
            RandomNumberGenerator.GetBytes(SecretLength));
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, fingerprint + RecordExtension);
        File.WriteAllBytes(path + ".tmp", protector.Protect(JsonSerializer.SerializeToUtf8Bytes(record)));
        File.Move(path + ".tmp", path);
    }

    public bool IsRegistered(X509Certificate2? certificate) => Find(certificate) is not null;

    public string? GetBluetoothSecret(X509Certificate2? certificate) =>
        Find(certificate) is { } record ? Convert.ToHexStringLower(record.Secret) : null;

    public bool CheckBluetoothProof(ReadOnlySpan<byte> nonce, ReadOnlySpan<byte> proof)
    {
        if (nonce.Length != NonceLength || proof.Length != ProofLength)
            return false;

        Span<byte> expected = stackalloc byte[HMACSHA256.HashSizeInBytes];
        foreach (var registration in registrations.Value.Values)
        {
            if (registration.ExpiresAt <= DateTimeOffset.Now)
                continue;
            HMACSHA256.HashData(registration.Secret, nonce, expected);
            if (CryptographicOperations.FixedTimeEquals(proof, expected[..ProofLength]))
                return true;
        }
        return false;
    }

    private Registration? Find(X509Certificate2? certificate)
    {
        if (certificate is null)
            return null;

        var now = DateTime.Now;
        return certificate.NotBefore <= now && certificate.NotAfter > now &&
            registrations.Value.TryGetValue(Fingerprint(certificate), out var record) ? record : null;
    }

    private static string Fingerprint(X509Certificate2 certificate) =>
        certificate.GetCertHashString(HashAlgorithmName.SHA256);

    private static Dictionary<string, Registration> Load(string path, IDataProtector protector, ILogger logger)
    {
        var result = new Dictionary<string, Registration>(StringComparer.Ordinal);
        if (!Directory.Exists(path))
            return result;

        foreach (var file in Directory.EnumerateFiles(path, "*" + RecordExtension))
        {
            try
            {
                var record = JsonSerializer.Deserialize<Registration>(protector.Unprotect(File.ReadAllBytes(file)));
                if (record?.Secret?.Length == SecretLength && record.Fingerprint == Path.GetFileNameWithoutExtension(file))
                    result.Add(record.Fingerprint, record);
            }
            catch (Exception error) when (error is CryptographicException or JsonException or IOException or UnauthorizedAccessException)
            {
                logger.LogWarning("无法读取一条手机证书配对记录。请使用创建配对记录的 Windows 账户。");
            }
        }
        return result;
    }
}
