namespace ShareBook.Api.RateLimiting;

public interface IEmailConfirmationCodeRateLimiter
{
    EmailConfirmationRateLimitResult TryAcquire(string email);
}
