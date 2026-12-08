using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using System;
using System.Security.Cryptography;
using System.Text;

namespace ShareBook.Api.RateLimiting;

/// <summary>Limita tentativas de código por e-mail sem reter o endereço em texto.</summary>
public sealed class EmailConfirmationCodeRateLimiter(
    IMemoryCache cache,
    TimeProvider timeProvider,
    IOptions<ApiRateLimitOptions> options,
    ILogger<EmailConfirmationCodeRateLimiter> logger) : IEmailConfirmationCodeRateLimiter
{
    private const string CacheKeyPrefix = "email-confirmation-code-attempt:";
    private readonly IMemoryCache _cache = cache;
    private readonly TimeProvider _timeProvider = timeProvider;
    private readonly ILogger<EmailConfirmationCodeRateLimiter> _logger = logger;
    private readonly int _permitLimit = options.Value.ConfirmEmailCodePerEmail.PermitLimit;
    private readonly TimeSpan _window = TimeSpan.FromMinutes(options.Value.ConfirmEmailCodePerEmail.WindowMinutes);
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
                            "Tentativa de confirmação bloqueada pelo limite por identificador de e-mail: {LogsCategory} {Outcome}",
                            RateLimitLogging.ApiCategory,
                            "EmailConfirmationCodeBlocked");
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
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalized)));
    }

    private static EmailConfirmationRateLimitResult Denied(DateTimeOffset resetAt, DateTimeOffset now)
        => new(false, Math.Max(1, (int)Math.Ceiling((resetAt - now).TotalSeconds)));

    private readonly record struct RateLimitEntry(int Count, DateTimeOffset ResetAt, bool AlertLogged);
}
