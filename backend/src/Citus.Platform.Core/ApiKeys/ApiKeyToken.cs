using System.Security.Cryptography;
using System.Text;

namespace Citus.Platform.Core.ApiKeys;

/// <summary>
/// Opaque API key generation and hashing. The plaintext token
/// (<c>trz_&lt;8-char prefix&gt;_&lt;32 random bytes base64url&gt;</c>) is
/// returned to the caller exactly once; only its SHA-256 hex hash and the
/// 8-character display prefix are ever persisted.
/// </summary>
public static class ApiKeyToken
{
    public const string Scheme = "trz";
    public const int PrefixLength = 8;
    public const int SecretBytes = 32;
    public const int MaxTokenLength = 128;

    private const string PrefixAlphabet = "abcdefghijklmnopqrstuvwxyz0123456789";

    public static ApiKeyTokenMaterial Generate()
    {
        Span<byte> secret = stackalloc byte[SecretBytes];
        RandomNumberGenerator.Fill(secret);
        var secretText = Convert.ToBase64String(secret)
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');

        var prefixChars = new char[PrefixLength];
        for (var i = 0; i < prefixChars.Length; i++)
        {
            prefixChars[i] = PrefixAlphabet[RandomNumberGenerator.GetInt32(PrefixAlphabet.Length)];
        }

        var prefix = new string(prefixChars);
        var token = $"{Scheme}_{prefix}_{secretText}";
        return new ApiKeyTokenMaterial(token, prefix, Hash(token));
    }

    /// <summary>Lower-case hexadecimal SHA-256 of the complete token string.</summary>
    public static string Hash(string token)
    {
        if (string.IsNullOrEmpty(token))
        {
            throw new ArgumentException("Token is required.", nameof(token));
        }

        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(token));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }

    public static bool LooksLikeToken(string? token)
    {
        if (string.IsNullOrWhiteSpace(token) || token.Length > MaxTokenLength)
        {
            return false;
        }

        // Format: trz_<8 lowercase alnum>_<43 base64url chars>
        var value = token.Trim();
        if (!value.StartsWith($"{Scheme}_", StringComparison.Ordinal))
        {
            return false;
        }

        var separator = value.IndexOf('_', Scheme.Length + 1);
        if (separator < 0)
        {
            return false;
        }

        var prefix = value.AsSpan(Scheme.Length + 1, separator - (Scheme.Length + 1));
        var secret = value.AsSpan(separator + 1);
        if (prefix.Length != PrefixLength || secret.Length < 16)
        {
            return false;
        }

        foreach (var ch in prefix)
        {
            if (!((ch >= 'a' && ch <= 'z') || (ch >= '0' && ch <= '9')))
            {
                return false;
            }
        }

        foreach (var ch in secret)
        {
            if (!((ch >= 'a' && ch <= 'z') ||
                  (ch >= 'A' && ch <= 'Z') ||
                  (ch >= '0' && ch <= '9') ||
                  ch == '-' || ch == '_'))
            {
                return false;
            }
        }

        return true;
    }
}

public sealed record ApiKeyTokenMaterial(string Token, string Prefix, string Hash);
