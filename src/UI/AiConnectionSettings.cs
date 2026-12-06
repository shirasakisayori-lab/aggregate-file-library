using System.Security.Cryptography;
using System.Text;
using FileLibrary.Core;

namespace FileLibrary.UI;

internal sealed record AiConnectionSettings(AiServiceOptions Options, string? EncryptedApiKey = null)
{
    public string? ReadApiKey() => EncryptedApiKey is null ? null : Encoding.UTF8.GetString(
        ProtectedData.Unprotect(Convert.FromBase64String(EncryptedApiKey), null, DataProtectionScope.CurrentUser));

    public AiConnectionSettings WithApiKey(string? apiKey) => this with
    {
        EncryptedApiKey = string.IsNullOrEmpty(apiKey) ? null : Convert.ToBase64String(
            ProtectedData.Protect(Encoding.UTF8.GetBytes(apiKey), null, DataProtectionScope.CurrentUser))
    };
}
