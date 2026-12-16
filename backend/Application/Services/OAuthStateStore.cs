using Dashboard.Domain.Enums;
using System.Buffers.Text;
using System.Collections.Concurrent;
using System.Security.Cryptography;

namespace Dashboard.Application.Services;

/// <summary>
/// In-memory, server-side store of pending OAuth authorization transactions across platforms.
/// Each state is cryptographically random, bound to the initiating Dashboard user and target
/// <see cref="PlatformType"/>, expires after <see cref="Lifetime"/>, and can be consumed
/// at most once (atomic TryRemove). Registered as a singleton.
/// </summary>
public class OAuthStateStore
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(10);

    private readonly ConcurrentDictionary<string, OAuthPendingAuthorization> _pending = new(StringComparer.Ordinal);
    private readonly TimeProvider _timeProvider;

    public OAuthStateStore(TimeProvider timeProvider)
    {
        _timeProvider = timeProvider;
    }

    /// <summary>Creates and stores a new single-use state bound to the user and platform.</summary>
    public string Create(PlatformType platformType, string userId, string? codeVerifier = null)
    {
        if (string.IsNullOrWhiteSpace(userId))
            throw new ArgumentException("A Dashboard user ID is required.", nameof(userId));

        var now = _timeProvider.GetUtcNow();
        RemoveExpired(now);

        var state = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));
        _pending[state] = new OAuthPendingAuthorization(platformType, userId, codeVerifier, now.Add(Lifetime));
        return state;
    }

    /// <summary>
    /// Atomically removes the state and returns its transaction if it exists, has not expired,
    /// and matches <paramref name="expectedPlatform"/>. Returns null for unknown, expired,
    /// already consumed, or cross-platform replayed states.
    /// </summary>
    public OAuthPendingAuthorization? Consume(string state, PlatformType expectedPlatform)
    {
        if (string.IsNullOrEmpty(state))
            return null;

        if (!_pending.TryRemove(state, out var pending))
            return null;

        if (pending.ExpiresAt <= _timeProvider.GetUtcNow())
            return null;

        return pending.PlatformType == expectedPlatform ? pending : null;
    }

    private void RemoveExpired(DateTimeOffset now)
    {
        foreach (var entry in _pending)
        {
            if (entry.Value.ExpiresAt <= now)
                _pending.TryRemove(entry.Key, out _);
        }
    }
}

public sealed record OAuthPendingAuthorization(
    PlatformType PlatformType,
    string UserId,
    string? CodeVerifier,
    DateTimeOffset ExpiresAt);
