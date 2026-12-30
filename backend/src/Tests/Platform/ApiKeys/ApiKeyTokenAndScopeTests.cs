using Citus.Platform.Core.ApiKeys;

namespace Tests.Platform.ApiKeys;

public sealed class ApiKeyTokenAndScopeTests
{
    [Fact]
    public void Generated_token_matches_documented_format_and_hash()
    {
        var material = ApiKeyToken.Generate();

        Assert.StartsWith("trz_", material.Token);
        Assert.True(ApiKeyToken.LooksLikeToken(material.Token));
        // The base64url secret alphabet includes '_', so only split off the
        // scheme and the fixed-width prefix; everything after is the secret.
        var parts = material.Token.Split('_', 3);
        Assert.Equal(3, parts.Length);
        Assert.Equal(8, parts[1].Length);
        Assert.Equal(material.Prefix, parts[1]);
        Assert.Equal(43, parts[2].Length);
        Assert.Equal(64, material.Hash.Length);
        Assert.Equal(ApiKeyToken.Hash(material.Token), material.Hash);
        Assert.NotEqual(material.Token, material.Hash);
        Assert.DoesNotContain(material.Hash, material.Token);
    }

    [Fact]
    public void Secret_may_contain_base64url_dash_and_underscore()
    {
        var token = $"trz_abcd1234_{new string('_', 21)}-{new string('a', 21)}";

        Assert.True(ApiKeyToken.LooksLikeToken(token));
        Assert.Equal(64, ApiKeyToken.Hash(token).Length);
    }

    [Fact]
    public void Generated_tokens_are_unique()
    {
        var first = ApiKeyToken.Generate();
        var second = ApiKeyToken.Generate();

        Assert.NotEqual(first.Token, second.Token);
        Assert.NotEqual(first.Hash, second.Hash);
    }

    [Fact]
    public void Hash_is_lowercase_hex_sha256()
    {
        // Known SHA-256 vector for "abc".
        Assert.Equal(
            "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad",
            ApiKeyToken.Hash("abc"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("not-a-token")]
    [InlineData("trz_short_secretsecretsecret")]
    [InlineData("trz_ABCDEFGH_secretsecretsecret")]
    [InlineData("trz_abcdefgh_bad+chars/bad+chars")]
    public void LooksLikeToken_rejects_malformed_values(string? token)
    {
        Assert.False(ApiKeyToken.LooksLikeToken(token));
    }

    [Fact]
    public void Scope_catalog_is_the_p2_whitelist_and_write_never_implies_read()
    {
        Assert.Equal(
            new[]
            {
                "customers:read",
                "customers:write",
                "jobs:read",
                "jobs:write",
                "custom_fields:read",
                "custom_fields:write",
            },
            ApiKeyScopes.All.ToArray());
        Assert.DoesNotContain("customers:read", ScopesFor("customers:write"));
        Assert.DoesNotContain("jobs:read", ScopesFor("jobs:write"));
        Assert.DoesNotContain("custom_fields:read", ScopesFor("custom_fields:write"));
    }

    [Fact]
    public void TryNormalize_trims_lowercases_dedupes_and_sorts()
    {
        var ok = ApiKeyScopes.TryNormalize(
            [" Jobs:Read ", "customers:WRITE", "jobs:read"],
            out var normalized,
            out var error);

        Assert.True(ok);
        Assert.Null(error);
        Assert.Equal(new[] { "customers:write", "jobs:read" }, normalized);
    }

    [Fact]
    public void TryNormalize_accepts_empty_and_null()
    {
        Assert.True(ApiKeyScopes.TryNormalize(null, out var emptyFromNull, out _));
        Assert.Empty(emptyFromNull);
        Assert.True(ApiKeyScopes.TryNormalize(Array.Empty<string>(), out var emptyFromArray, out _));
        Assert.Empty(emptyFromArray);
    }

    [Theory]
    [InlineData("customers:delete")]
    [InlineData("invoices:read")]
    [InlineData("")]
    [InlineData("   ")]
    public void TryNormalize_rejects_unknown_or_blank_scopes(string scope)
    {
        Assert.False(ApiKeyScopes.TryNormalize([scope], out _, out var error));
        Assert.False(string.IsNullOrWhiteSpace(error));
    }

    [Fact]
    public void Validation_policy_distinguishes_revoked_expired_and_valid()
    {
        var now = new DateTimeOffset(2026, 12, 30, 12, 0, 0, TimeSpan.Zero);

        Assert.Equal(ApiKeyValidation.Unknown, ApiKeyValidationPolicy.ValidateKey(null, now));
        Assert.Equal(ApiKeyValidation.Valid, ApiKeyValidationPolicy.ValidateKey(Key(), now));
        Assert.Equal(
            ApiKeyValidation.Expired,
            ApiKeyValidationPolicy.ValidateKey(Key(expiresAt: now), now));
        Assert.Equal(
            ApiKeyValidation.Expired,
            ApiKeyValidationPolicy.ValidateKey(Key(expiresAt: now.AddSeconds(-1)), now));
        Assert.Equal(
            ApiKeyValidation.Valid,
            ApiKeyValidationPolicy.ValidateKey(Key(expiresAt: now.AddSeconds(1)), now));
        Assert.Equal(
            ApiKeyValidation.Revoked,
            ApiKeyValidationPolicy.ValidateKey(Key(revokedAt: now.AddMinutes(-5)), now));
        Assert.Equal(
            ApiKeyValidation.Revoked,
            ApiKeyValidationPolicy.ValidateKey(
                Key(expiresAt: now.AddSeconds(-1), revokedAt: now.AddMinutes(-5)),
                now));
    }

    private static PlatformApiKeyRecord Key(DateTimeOffset? expiresAt = null, DateTimeOffset? revokedAt = null) =>
        new(
            Guid.Parse("11111111-1111-1111-1111-111111111111"),
            "C000001",
            "Key",
            "abcdefgh",
            ["customers:read"],
            "U000001",
            new DateTimeOffset(2026, 12, 30, 0, 0, 0, TimeSpan.Zero),
            null,
            expiresAt,
            revokedAt,
            revokedAt is null ? null : "U000001");

    private static string[] ScopesFor(string scope)
    {
        Assert.True(ApiKeyScopes.TryNormalize([scope], out var normalized, out _));
        return normalized;
    }
}
