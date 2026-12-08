using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using System;
using System.Security.Cryptography;
using System.Text;

namespace ShareBook.Api.RateLimiting;

/// <summary>
/// Limita pedidos de recuperação pelo e-mail, além do rate limit HTTP por IP.
/// A chave no cache é um SHA-256 do e-mail normalizado e nunca é emitida em logs.
/// </summary>
public sealed class PasswordRecoveryRateLimiter(
    IMemoryCache cache,
    TimeProvider timeProvider,
    IOptions<ApiRateLimitOptions> options,
    ILogger<PasswordRecoveryRateLimiter> logger) : IPasswordRecoveryRateLimiter
{
    private const string CacheKeyPrefix = "password-recovery-rate-limit:";

    private readonly IMemoryCache _cache = cache;
    private readonly TimeProvider _timeProvider = timeProvider;
    private readonly ILogger<PasswordRecoveryRateLimiter> _logger = logger;
    private readonly int _permitLimit = options.Value.ForgotPasswordPerEmail.PermitLimit;
    private readonly TimeSpan _window = TimeSpan.FromMinutes(options.Value.ForgotPasswordPerEmail.WindowMinutes);
    private readonly object _sync = new();

    public PasswordRecoveryRateLimitResult TryAcquire(string email)
    {
        var now = _timeProvider.GetUtcNow();
        var cacheKey = CacheKeyPrefix + HashNormalizedEmail(email);

        lock (_sync)
        {
            if (_cache.TryGetValue(cacheKey, out RateLimitEntry entry) && entry.ResetAt > now)
            {
                if (entry.Count >= _permitLimit)
                {
                    if (!entry.AlertLogged)
                    {
                        _logger.LogWarning(
                            "Recuperação de senha bloqueada pelo limite por identificador de e-mail: {LogsCategory} {Outcome}",
                            RateLimitLogging.ApiCategory,
                            "PasswordRecoveryEmailBlocked");
                        _cache.Set(cacheKey, entry with { AlertLogged = true }, entry.ResetAt);
                    }

                    return Denied(entry.ResetAt, now);
                }

                _cache.Set(cacheKey, entry with { Count = entry.Count + 1 }, entry.ResetAt);
                return new PasswordRecoveryRateLimitResult(true, 0);
            }

            var resetAt = now.Add(_window);
            _cache.Set(cacheKey, new RateLimitEntry(1, resetAt, AlertLogged: false), resetAt);
            return new PasswordRecoveryRateLimitResult(true, 0);
        }
    }

    private static string HashNormalizedEmail(string email)
    {
        var normalized = email?.Trim().ToLowerInvariant() ?? string.Empty;
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(normalized));
        return Convert.ToHexString(bytes);
    }

    private static PasswordRecoveryRateLimitResult Denied(DateTimeOffset resetAt, DateTimeOffset now)
    {
        var retryAfterSeconds = Math.Max(1, (int)Math.Ceiling((resetAt - now).TotalSeconds));
        return new PasswordRecoveryRateLimitResult(false, retryAfterSeconds);
    }

    private readonly record struct RateLimitEntry(int Count, DateTimeOffset ResetAt, bool AlertLogged);
}
