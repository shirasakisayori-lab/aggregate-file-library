using System.Security.Cryptography;
using System.Text.Json;
using FileLibrary.Core;

namespace FileLibrary.UI;

internal sealed class PrivacyEntryLock(string dataDirectory)
{
    private const int Iterations = 600_000;
    private const int SaltLength = 16;
    private const int HashLength = 32;
    private const string Algorithm = "PBKDF2-HMAC-SHA256";
    private readonly string path = Path.Combine(dataDirectory, "privacy-entry-lock.json");

    public bool Enabled
    {
        get
        {
            try { _ = File.GetAttributes(path); return true; }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return false; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return true; }
        }
    }

    public static byte[] CreateVerifier(string password)
    {
        if (password.Length is < 8 or > 256 || string.IsNullOrWhiteSpace(password))
            throw new ArgumentException("请输入 8–256 个字符的密码。");
        var salt = RandomNumberGenerator.GetBytes(SaltLength);
        var hash = Rfc2898DeriveBytes.Pbkdf2(password, salt, Iterations, HashAlgorithmName.SHA256, HashLength);
        try { return JsonSerializer.SerializeToUtf8Bytes(new Verifier(1, Algorithm, Iterations, salt, hash)); }
        finally { CryptographicOperations.ZeroMemory(hash); }
    }

    public bool Verify(string password)
    {
        if (password.Length is < 1 or > 256) return false;
        SafePath.EnsureNoReparsePoints(path);
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (input.Length > 4096) throw new InvalidDataException("隐私空间的密码验证记录无法读取。");
        var verifier = JsonSerializer.Deserialize<Verifier>(input);
        if (verifier is not { Version: 1, Algorithm: Algorithm, Iterations: Iterations,
            Salt.Length: SaltLength, Hash.Length: HashLength })
            throw new InvalidDataException("隐私空间的密码验证记录无法读取。");
        var hash = Rfc2898DeriveBytes.Pbkdf2(password, verifier.Salt, verifier.Iterations, HashAlgorithmName.SHA256, HashLength);
        try { return CryptographicOperations.FixedTimeEquals(hash, verifier.Hash); }
        finally
        {
            CryptographicOperations.ZeroMemory(hash);
            CryptographicOperations.ZeroMemory(verifier.Hash);
        }
    }

    public void Enable(byte[] verifier)
    {
        SafePath.EnsureNoReparsePoints(dataDirectory);
        var temporary = Path.Combine(dataDirectory, Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                output.Write(verifier);
                output.Flush(flushToDisk: true);
            }
            File.Move(temporary, path, overwrite: false);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    public void Disable()
    {
        SafePath.EnsureNoReparsePoints(path);
        File.Delete(path);
    }

    private sealed record Verifier(int Version, string Algorithm, int Iterations, byte[] Salt, byte[] Hash);
}
