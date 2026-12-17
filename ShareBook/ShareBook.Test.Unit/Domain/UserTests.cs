using ShareBook.Domain;
using ShareBook.Helper.Crypto;
using System;
using System.Collections.Generic;
using System.Text;
using Xunit;

namespace ShareBook.Test.Unit.Domain;

public class UserTests
{
    [Fact]
    public void HashCodePasswordDateExpired()
    {
        var expectedDay = DateTime.UtcNow.AddDays(2);
        var hashCodePassword = Salt.Create();
        var user = new User()
        {
            HashCodePassword = hashCodePassword,
            HashCodePasswordExpiryDate = expectedDay
        };

       Assert.False(user.HashCodePasswordIsValid(hashCodePassword));
    }

    [Fact]
    public void HashCodePasswordDateValid()
    {
        var expectedDay = DateTime.UtcNow.AddDays(1);
        var hashCodePassword = Salt.Create();
        var user = new User()
        {
            HashCodePassword = hashCodePassword,
            HashCodePasswordExpiryDate = expectedDay
        };

        Assert.True(user.HashCodePasswordIsValid(hashCodePassword));
    }

    [Fact]
    public void HashCodeInValid()
    {
        var expectedDay = DateTime.UtcNow.AddDays(1);
        var hashCodePassword = Salt.Create();
        var user = new User()
        {
            HashCodePassword = hashCodePassword,
            HashCodePasswordExpiryDate = expectedDay
        };

        Assert.False(user.HashCodePasswordIsValid("HASHCODEINVALID"));
    }

    [Fact]
    public void GenerateHashCodePasswordValid()
    {
        var expectedDay = DateTime.UtcNow.AddDays(1);
        var hashCodePassword = Salt.Create();
        var user = new User()
        {
            HashCodePassword = hashCodePassword,
            HashCodePasswordExpiryDate = expectedDay
        };

        Assert.Equal(user.HashCodePasswordExpiryDate.Date, expectedDay.Date);
    }

    [Fact]
    public void CheckBruteForceTrue()
    {
        var user = new User() { LastLogin = DateTime.UtcNow.AddSeconds(-5) };
        Assert.True(user.IsBruteForceLogin());
    }

    [Fact]
    public void CheckBruteForceFalse()
    {
        var user = new User() { LastLogin = DateTime.UtcNow.AddSeconds(-31) };
        Assert.False(user.IsBruteForceLogin());
    }

    [Fact]
    public void EmailConfirmationTokens_AreSingleUseAndExpire()
    {
        var now = DateTime.UtcNow;
        var user = new User();

        var confirmation = user.GenerateEmailConfirmationTokens(now.AddHours(24));

        Assert.False(user.EmailConfirmed);
        Assert.NotEqual(confirmation.Code, user.EmailConfirmationToken);
        Assert.NotEqual(confirmation.LinkToken, user.EmailConfirmationLinkToken);
        Assert.True(user.EmailConfirmationCodeIsValid(confirmation.Code, now));
        Assert.True(user.EmailConfirmationLinkIsValid(confirmation.LinkToken, now));
        Assert.False(user.EmailConfirmationCodeIsValid("000000", now));
        Assert.False(user.EmailConfirmationLinkIsValid("token-invalido", now));
        Assert.False(user.EmailConfirmationCodeIsValid(confirmation.Code, now.AddHours(24)));
        Assert.False(user.EmailConfirmationLinkIsValid(confirmation.LinkToken, now.AddHours(24)));

        user.ConfirmEmail();

        Assert.True(user.EmailConfirmed);
        Assert.Null(user.EmailConfirmationToken);
        Assert.Null(user.EmailConfirmationLinkToken);
        Assert.Null(user.EmailConfirmationExpiresAt);
    }

    [Fact]
    public void GeneratingNewEmailConfirmationTokens_InvalidatesBothPreviousAlternatives()
    {
        var now = DateTime.UtcNow;
        var user = new User();
        var first = user.GenerateEmailConfirmationTokens(now.AddHours(24));

        var second = user.GenerateEmailConfirmationTokens(now.AddHours(24));

        Assert.False(user.EmailConfirmationCodeIsValid(first.Code, now));
        Assert.False(user.EmailConfirmationLinkIsValid(first.LinkToken, now));
        Assert.True(user.EmailConfirmationCodeIsValid(second.Code, now));
        Assert.True(user.EmailConfirmationLinkIsValid(second.LinkToken, now));
    }
}
