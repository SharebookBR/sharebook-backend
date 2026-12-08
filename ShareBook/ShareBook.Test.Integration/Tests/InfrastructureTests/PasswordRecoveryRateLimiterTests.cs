using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ShareBook.Api.RateLimiting;

namespace ShareBook.Test.Integration.Tests.InfrastructureTests;

public class PasswordRecoveryRateLimiterTests
{
    [Fact]
    public void FourthRequestForSameNormalizedEmail_IsRejected()
    {
        var (limiter, _) = CreateLimiter();

        for (var attempt = 0; attempt < 3; attempt++)
            limiter.TryAcquire(" Reader@Example.com ").IsAllowed.Should().BeTrue();

        var rejected = limiter.TryAcquire("reader@example.com");

        rejected.IsAllowed.Should().BeFalse();
        rejected.RetryAfterSeconds.Should().Be(60 * 60);
    }

    [Fact]
    public void DifferentEmails_HaveIndependentLimits()
    {
        var (limiter, _) = CreateLimiter();

        for (var attempt = 0; attempt < 3; attempt++)
            limiter.TryAcquire("first@example.com").IsAllowed.Should().BeTrue();

        limiter.TryAcquire("first@example.com").IsAllowed.Should().BeFalse();
        limiter.TryAcquire("second@example.com").IsAllowed.Should().BeTrue();
    }

    [Fact]
    public void RequestAfterWindow_IsAllowedAgain()
    {
        var (limiter, timeProvider) = CreateLimiter();

        for (var attempt = 0; attempt < 3; attempt++)
            limiter.TryAcquire("reader@example.com");

        limiter.TryAcquire("reader@example.com").IsAllowed.Should().BeFalse();
        timeProvider.Advance(TimeSpan.FromHours(1));

        limiter.TryAcquire("reader@example.com").IsAllowed.Should().BeTrue();
    }

    private static (PasswordRecoveryRateLimiter Limiter, ManualTimeProvider TimeProvider) CreateLimiter()
    {
        var cache = new MemoryCache(new MemoryCacheOptions());
        var timeProvider = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var options = Options.Create(new ApiRateLimitOptions
        {
            ForgotPasswordPerEmail = new RateLimitRule { PermitLimit = 3, WindowMinutes = 60 }
        });

        return (
            new PasswordRecoveryRateLimiter(cache, timeProvider, options, NullLogger<PasswordRecoveryRateLimiter>.Instance),
            timeProvider);
    }

    private sealed class ManualTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        private DateTimeOffset _utcNow = utcNow;

        public override DateTimeOffset GetUtcNow() => _utcNow;

        public void Advance(TimeSpan duration) => _utcNow = _utcNow.Add(duration);
    }
}
