namespace ShareBook.Api.RateLimiting;

public interface IPasswordRecoveryRateLimiter
{
    PasswordRecoveryRateLimitResult TryAcquire(string email);
}

public readonly record struct PasswordRecoveryRateLimitResult(
    bool IsAllowed,
    int RetryAfterSeconds);
