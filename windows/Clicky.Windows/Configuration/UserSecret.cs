using System.Security.Cryptography;
using System.Text;

namespace Clicky.Windows.Configuration;

/// <summary>
/// Encrypts data for the current Windows user (DPAPI): the conversation history and API keys in clicky.config.json. Another
/// Windows account, or a copy of the file on another PC, can't decrypt it.
/// </summary>
internal static class UserSecret
{
    /// <summary>What an encrypted key in clicky.config.json starts with; a key without it is plain text, encrypted on load.</summary>
    public const string KeyPrefix = "dpapi:";

    /// <summary>Ties encrypted keys to this use, so another app's DPAPI blob can't be passed off as a key.</summary>
    private static readonly byte[] KeyEntropy = "Clicky API key v1"u8.ToArray();

    public static string Protect(byte[] data, byte[] entropy) =>
        Convert.ToBase64String(ProtectedData.Protect(data, entropy, DataProtectionScope.CurrentUser));

    /// <summary>The data, or null when the text isn't base64 or wasn't encrypted by this Windows user with this entropy.</summary>
    public static byte[]? Unprotect(string protectedText, byte[] entropy)
    {
        try
        {
            return ProtectedData.Unprotect(Convert.FromBase64String(protectedText), entropy, DataProtectionScope.CurrentUser);
        }
        catch (Exception exception) when (exception is FormatException or CryptographicException)
        {
            return null;
        }
    }

    public static bool IsPlainKey(string? key) => !string.IsNullOrWhiteSpace(key) && !key.StartsWith(KeyPrefix, StringComparison.Ordinal);

    public static string ProtectKey(string key) => KeyPrefix + Protect(Encoding.UTF8.GetBytes(key.Trim()), KeyEntropy);

    /// <summary>The key as typed: decrypted, or as it is when it's still plain text (a file that failed to load isn't rewritten).</summary>
    public static string RevealKey(string? key, string settingName)
    {
        if (string.IsNullOrWhiteSpace(key)) return "";
        if (!key.StartsWith(KeyPrefix, StringComparison.Ordinal)) return key.Trim();
        return Unprotect(key[KeyPrefix.Length..], KeyEntropy) is { } plain
            ? Encoding.UTF8.GetString(plain)
            : throw new InvalidOperationException($"{settingName} was encrypted by another Windows account or PC. Put the key in again as plain text.");
    }
}
