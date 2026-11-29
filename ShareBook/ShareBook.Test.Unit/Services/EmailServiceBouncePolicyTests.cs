using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using ShareBook.Domain;
using ShareBook.Repository;
using ShareBook.Service;
using ShareBook.Service.AwsSqs;
using System;
using System.Threading.Tasks;
using Xunit;

namespace ShareBook.Test.Unit.Services;

public class EmailServiceBouncePolicyTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 29, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task IsBounceAsync_WithoutBounces_ReturnsFalse()
    {
        await using var context = NewContext();

        var result = await CreateService(context, Now).IsBounceAsync("reader@example.com");

        Assert.False(result);
    }

    [Theory]
    [InlineData(1, 24)]
    [InlineData(2, 72)]
    [InlineData(3, 168)]
    [InlineData(4, 720)]
    [InlineData(5, 720)]
    public async Task IsBounceAsync_AppliesProgressiveSoftBounceBlock(int occurrences, int blockHours)
    {
        const string email = "reader@example.com";
        var latestBounce = Now.AddHours(-blockHours);
        await using var context = NewContext();
        AddSoftBounces(context, email, occurrences, latestBounce);
        context.SaveChanges();

        Assert.True(await CreateService(context, Now.AddSeconds(-1)).IsBounceAsync(email));
        Assert.False(await CreateService(context, Now).IsBounceAsync(email));
        Assert.False(await CreateService(context, Now.AddSeconds(1)).IsBounceAsync(email));
    }

    [Fact]
    public async Task IsBounceAsync_IgnoresSoftBouncesOutsideNinetyDayWindow()
    {
        const string email = "reader@example.com";
        await using var context = NewContext();
        context.MailBounces.AddRange(
            SoftBounce(email, Now.AddDays(-91)),
            SoftBounce(email, Now.AddHours(-25)));
        context.SaveChanges();

        var result = await CreateService(context, Now).IsBounceAsync(email);

        Assert.False(result);
    }

    [Fact]
    public async Task IsBounceAsync_ReducesPenaltyWhenAnOlderOccurrenceLeavesTheWindow()
    {
        const string email = "reader@example.com";
        await using var context = NewContext();
        context.MailBounces.AddRange(
            SoftBounce(email, Now.AddDays(-89).AddHours(-23)),
            SoftBounce(email, Now.AddHours(-25)));
        context.SaveChanges();

        Assert.True(await CreateService(context, Now).IsBounceAsync(email));
        Assert.False(await CreateService(context, Now.AddHours(2)).IsBounceAsync(email));
    }

    [Fact]
    public async Task IsBounceAsync_HardBounceRemainsPermanentlyBlocked()
    {
        const string email = "reader@example.com";
        await using var context = NewContext();
        context.MailBounces.Add(new MailBounce(string.Empty, string.Empty)
        {
            Email = email,
            IsSoft = false,
            IsBounce = true,
            CreationDate = Now.AddYears(-1).UtcDateTime,
        });
        context.SaveChanges();

        var result = await CreateService(context, Now).IsBounceAsync(email);

        Assert.True(result);
    }

    [Fact]
    public async Task IsBounceAsync_HardBounceWinsInMixedHistory()
    {
        const string email = "reader@example.com";
        await using var context = NewContext();
        context.MailBounces.AddRange(
            SoftBounce(email, Now.AddHours(-26)),
            new MailBounce(string.Empty, string.Empty)
            {
                Email = email,
                IsSoft = false,
                IsBounce = true,
                CreationDate = Now.AddDays(-120).UtcDateTime,
            });
        context.SaveChanges();

        var result = await CreateService(context, Now).IsBounceAsync(email);

        Assert.True(result);
    }

    [Fact]
    public async Task IsBounceAsync_KeepsHistoriesIndependentBetweenAddresses()
    {
        await using var context = NewContext();
        context.MailBounces.Add(SoftBounce("other@example.com", Now.AddHours(-1)));
        context.SaveChanges();

        var result = await CreateService(context, Now).IsBounceAsync("reader@example.com");

        Assert.False(result);
    }

    private static ApplicationDbContext NewContext() => new(new DbContextOptionsBuilder<ApplicationDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString())
        .Options);

    private static EmailService CreateService(ApplicationDbContext context, DateTimeOffset now)
    {
        var queues = Options.Create(new AwsSqsSettings { IsActive = false });

        return new EmailService(
            Options.Create(new EmailSettings()),
            new Mock<IUserRepository>().Object,
            new ConfigurationBuilder().Build(),
            new MailSenderLowPriorityQueue(queues),
            new MailSenderHighPriorityQueue(queues),
            context,
            NullLogger<EmailService>.Instance,
            new FixedTimeProvider(now));
    }

    private static void AddSoftBounces(ApplicationDbContext context, string email, int occurrences, DateTimeOffset latestBounce)
    {
        for (var index = 0; index < occurrences; index++)
            context.MailBounces.Add(SoftBounce(email, latestBounce.AddMinutes(-index)));
    }

    private static MailBounce SoftBounce(string email, DateTimeOffset occurredAt) => new(string.Empty, string.Empty)
    {
        Email = email,
        IsSoft = true,
        IsBounce = true,
        CreationDate = occurredAt.UtcDateTime,
    };

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
