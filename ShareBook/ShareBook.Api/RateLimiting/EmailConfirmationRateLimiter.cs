using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using System;
using System.Security.Cryptography;
using System.Text;

namespace ShareBook.Api.RateLimiting;

/// <summary>
/// Limita reenvios de confirmação pelo e-mail sem reter o endereço no cache ou nos logs.
/// </summary>
public sealed class EmailConfirmationRateLimiter(
    IMemoryCache cache,
    TimeProvider timeProvider,
    IOptions<ApiRateLimitOptions> options,
    ILogger<EmailConfirmationRateLimiter> logger) : IEmailConfirmationRateLimiter
{
    private const string CacheKeyPrefix = "email-confirmation-rate-limit:";

    private readonly IMemoryCache _cache = cache;
    private readonly TimeProvider _timeProvider = timeProvider;
    private readonly ILogger<EmailConfirmationRateLimiter> _logger = logger;
    private readonly int _permitLimit = options.Value.ResendEmailConfirmationPerEmail.PermitLimit;
    private readonly TimeSpan _window = TimeSpan.FromMinutes(options.Value.ResendEmailConfirmationPerEmail.WindowMinutes);
    private readonly object _sync = new();

    public EmailConfirmationRateLimitResult TryAcquire(string email)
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
                            "Reenvio de confirmação bloqueado pelo limite por identificador de e-mail: {LogsCategory} {Outcome}",
                            RateLimitLogging.ApiCategory,
                            "EmailConfirmationResendBlocked");
                        _cache.Set(cacheKey, entry with { AlertLogged = true }, entry.ResetAt);
                    }

                    return Denied(entry.ResetAt, now);
                }

                _cache.Set(cacheKey, entry with { Count = entry.Count + 1 }, entry.ResetAt);
                return new EmailConfirmationRateLimitResult(true, 0);
            }

            var resetAt = now.Add(_window);
            _cache.Set(cacheKey, new RateLimitEntry(1, resetAt, AlertLogged: false), resetAt);
            return new EmailConfirmationRateLimitResult(true, 0);
        }
    }

    private static string HashNormalizedEmail(string email)
    {
        var normalized = email?.Trim().ToLowerInvariant() ?? string.Empty;
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(normalized));
        return Convert.ToHexString(bytes);
    }

    private static EmailConfirmationRateLimitResult Denied(DateTimeOffset resetAt, DateTimeOffset now)
    {
        var retryAfterSeconds = Math.Max(1, (int)Math.Ceiling((resetAt - now).TotalSeconds));
        return new EmailConfirmationRateLimitResult(false, retryAfterSeconds);
    }

    private readonly record struct RateLimitEntry(int Count, DateTimeOffset ResetAt, bool AlertLogged);
}
