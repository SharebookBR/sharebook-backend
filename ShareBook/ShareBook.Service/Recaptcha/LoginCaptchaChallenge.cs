using Microsoft.Extensions.Caching.Memory;
using System;
using System.Security.Cryptography;
using System.Text;

namespace ShareBook.Service.Recaptcha;

/// <summary>
/// Pede CAPTCHA apenas depois de falhas repetidas para o mesmo e-mail.
/// O rate limit por IP continua sendo uma camada independente.
/// </summary>
public sealed class LoginCaptchaChallenge(IMemoryCache cache) : ILoginCaptchaChallenge
{
    private const int FailureThreshold = 3;
    private static readonly TimeSpan Window = TimeSpan.FromMinutes(15);
    private readonly object _sync = new();
    private readonly IMemoryCache _cache = cache;

    public bool IsRequired(string? email)
    {
        var key = Key(email);
        return _cache.TryGetValue<LoginFailureState>(key, out var state)
            && state is not null
            && state.Failures >= FailureThreshold;
    }

    public bool RegisterFailure(string? email)
    {
        var key = Key(email);
        lock (_sync)
        {
            var state = _cache.Get<LoginFailureState>(key) ?? new LoginFailureState();
            state.Failures++;
            _cache.Set(key, state, Window);
            return state.Failures >= FailureThreshold;
        }
    }

    public void Clear(string? email) => _cache.Remove(Key(email));

    private static string Key(string? email)
    {
        var normalized = (email ?? string.Empty).Trim().ToLowerInvariant();
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(normalized));
        return $"login-captcha:{Convert.ToHexString(hash)}";
    }

    private sealed class LoginFailureState
    {
        public int Failures { get; set; }
    }
}
