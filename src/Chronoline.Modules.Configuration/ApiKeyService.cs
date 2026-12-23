using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using Chronoline.SharedKernel;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Chronoline.Modules.Configuration;

public sealed class ApiKeyService(
    ConfigurationDbContext db,
    IClock clock,
    ILogger<ApiKeyService> logger) : IApiKeyService
{
    private const string KeyPrefixToken = "chr_";
    private static readonly TimeSpan LastUsedUpdateInterval = TimeSpan.FromMinutes(1);

    public async Task<IReadOnlyList<ApiKeyDto>> ListAsync(CancellationToken ct = default)
    {
        var keys = await db.ApiKeys
            .OrderByDescending(x => x.CreatedAt)
            .AsNoTracking()
            .ToListAsync(ct);
        return keys.Select(ToDto).ToList();
    }

    public async Task<CreateApiKeyResult> CreateAsync(CreateApiKeyRequest request, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Name);

        var normalizedScopes = NormalizeAndValidateScopes(request.Scopes);
        var now = clock.UtcNow;

        if (request.ExpiresAt is { } expiresAt && expiresAt <= now)
            throw new ArgumentException("Expiration date must be in the future.", nameof(request));

        var plaintextKey = GeneratePlaintextKey();
        var entity = new ApiKey
        {
            Id = Guid.NewGuid(),
            Name = request.Name.Trim(),
            KeyPrefix = ExtractPrefix(plaintextKey),
            KeyHash = HashKey(plaintextKey),
            Scopes = string.Join(',', normalizedScopes),
            IsActive = true,
            CreatedAt = now,
            ExpiresAt = request.ExpiresAt
        };

        db.ApiKeys.Add(entity);
        await db.SaveChangesAsync(ct);

        logger.LogInformation(
            "Created API key {KeyId} ({KeyName}, prefix {KeyPrefix}) with scopes {Scopes}",
            entity.Id, entity.Name, entity.KeyPrefix, entity.Scopes);

        return new CreateApiKeyResult(ToDto(entity), plaintextKey);
    }

    public async Task<bool> RevokeAsync(Guid id, CancellationToken ct = default)
    {
        var now = clock.UtcNow;
        if (IsNpgsql)
        {
            var rows = await db.ApiKeys
                .Where(x => x.Id == id && x.IsActive)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(x => x.IsActive, false)
                    .SetProperty(x => x.RevokedAt, now), ct);
            if (rows == 1)
                logger.LogInformation("Revoked API key {KeyId}", id);
            return rows == 1;
        }

        var key = await db.ApiKeys.FirstOrDefaultAsync(x => x.Id == id, ct);
        if (key is null || !key.IsActive) return false;
        key.IsActive = false;
        key.RevokedAt = now;
        await db.SaveChangesAsync(ct);
        logger.LogInformation("Revoked API key {KeyId}", id);
        return true;
    }

    public async Task<ValidatedApiKey?> ValidateAsync(string plaintextKey, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(plaintextKey))
            return null;

        var trimmed = plaintextKey.Trim();
        var computedHash = HashKey(trimmed);

        var key = await db.ApiKeys
            .AsNoTracking()
            .FirstOrDefaultAsync(x => x.KeyHash == computedHash, ct);
        if (key is null)
            return null;

        // Constant-time comparison on the hash bytes as defense in depth.
        if (!CryptographicOperations.FixedTimeEquals(
                Encoding.ASCII.GetBytes(key.KeyHash),
                Encoding.ASCII.GetBytes(computedHash)))
        {
            return null;
        }

        var now = clock.UtcNow;
        if (!key.IsActive || key.RevokedAt is not null || (key.ExpiresAt is { } exp && exp <= now))
            return null;

        if (key.LastUsedAt is null || now - key.LastUsedAt.Value >= LastUsedUpdateInterval)
        {
            await TouchLastUsedAsync(key.Id, now, ct);
        }

        return new ValidatedApiKey(key.Id, key.Name, ParseScopes(key.Scopes));
    }

    public async Task EnsureBootstrapKeyAsync(string plaintextKey, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(plaintextKey))
            return;

        var trimmed = plaintextKey.Trim();
        var hash = HashKey(trimmed);
        var exists = await db.ApiKeys.AsNoTracking().AnyAsync(x => x.KeyHash == hash, ct);
        if (exists)
            return;

        db.ApiKeys.Add(new ApiKey
        {
            Id = Guid.NewGuid(),
            Name = "bootstrap",
            KeyPrefix = ExtractPrefix(trimmed),
            KeyHash = hash,
            Scopes = ApiScopes.Admin,
            IsActive = true,
            CreatedAt = clock.UtcNow
        });

        try
        {
            await db.SaveChangesAsync(ct);
            logger.LogInformation("Seeded bootstrap admin API key (prefix {KeyPrefix})", ExtractPrefix(trimmed));
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            // Another instance seeded the same bootstrap key concurrently.
            db.ChangeTracker.Clear();
        }
    }

    private async Task TouchLastUsedAsync(Guid keyId, DateTimeOffset now, CancellationToken ct)
    {
        try
        {
            if (IsNpgsql)
            {
                await db.ApiKeys
                    .Where(x => x.Id == keyId)
                    .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.LastUsedAt, now), ct);
            }
            else
            {
                var tracked = await db.ApiKeys.FirstOrDefaultAsync(x => x.Id == keyId, ct);
                if (tracked is not null)
                {
                    tracked.LastUsedAt = now;
                    await db.SaveChangesAsync(ct);
                }
            }
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Failed to update LastUsedAt for API key {KeyId}", keyId);
        }
    }

    private bool IsNpgsql =>
        db.Database.ProviderName?.Contains("Npgsql", StringComparison.OrdinalIgnoreCase) == true;

    private static string GeneratePlaintextKey()
    {
        Span<byte> randomBytes = stackalloc byte[32];
        RandomNumberGenerator.Fill(randomBytes);
        return KeyPrefixToken + Base64Url.EncodeToString(randomBytes);
    }

    private static string ExtractPrefix(string plaintextKey) =>
        plaintextKey.Length <= 12 ? plaintextKey : plaintextKey[..12];

    public static string HashKey(string plaintextKey) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(plaintextKey)));

    private static IReadOnlyList<string> NormalizeAndValidateScopes(IReadOnlyList<string>? scopes)
    {
        if (scopes is null || scopes.Count == 0)
            throw new ArgumentException("At least one scope is required.", nameof(scopes));

        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var raw in scopes)
        {
            if (string.IsNullOrWhiteSpace(raw))
                continue;

            var normalized = raw.Trim().ToLowerInvariant();
            if (!ApiScopes.All.Contains(normalized))
            {
                throw new ArgumentException(
                    $"Unknown scope '{raw}'. Allowed scopes: {string.Join(", ", ApiScopes.All)}.",
                    nameof(scopes));
            }

            if (seen.Add(normalized))
                result.Add(normalized);
        }

        if (result.Count == 0)
            throw new ArgumentException("At least one valid scope is required.", nameof(scopes));

        return result;
    }

    private static IReadOnlyList<string> ParseScopes(string scopes) =>
        scopes.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static ApiKeyDto ToDto(ApiKey k) => new(
        k.Id, k.Name, k.KeyPrefix, ParseScopes(k.Scopes), k.IsActive,
        k.CreatedAt, k.ExpiresAt, k.RevokedAt, k.LastUsedAt);
}
