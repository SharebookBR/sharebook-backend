using Microsoft.Extensions.Caching.Memory;
using ShareBook.Service.Recaptcha;
using Xunit;

namespace ShareBook.Test.Unit.Services;

public class LoginCaptchaChallengeTests
{
    [Fact]
    public void RequiresCaptcha_AfterThreeFailures_AndClearsAfterSuccess()
    {
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var challenge = new LoginCaptchaChallenge(cache);

        Assert.False(challenge.IsRequired("reader@example.com"));
        Assert.False(challenge.RegisterFailure("reader@example.com"));
        Assert.False(challenge.RegisterFailure("reader@example.com"));
        Assert.True(challenge.RegisterFailure("reader@example.com"));
        Assert.True(challenge.IsRequired("reader@example.com"));

        challenge.Clear("reader@example.com");

        Assert.False(challenge.IsRequired("reader@example.com"));
    }

    [Fact]
    public void KeepsDifferentEmailsInSeparateChallenges()
    {
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var challenge = new LoginCaptchaChallenge(cache);

        challenge.RegisterFailure("one@example.com");
        challenge.RegisterFailure("one@example.com");
        challenge.RegisterFailure("one@example.com");

        Assert.True(challenge.IsRequired("one@example.com"));
        Assert.False(challenge.IsRequired("two@example.com"));
    }
}
