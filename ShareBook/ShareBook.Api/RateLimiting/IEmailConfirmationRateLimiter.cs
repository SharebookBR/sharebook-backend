namespace ShareBook.Api.RateLimiting;

public interface IEmailConfirmationRateLimiter
{
    EmailConfirmationRateLimitResult TryAcquire(string email);
}

public readonly record struct EmailConfirmationRateLimitResult(
    bool IsAllowed,
    int RetryAfterSeconds);
