using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using ShareBook.Domain;
using ShareBook.Repository;
using Microsoft.Extensions.Configuration;
using ShareBook.Test.Integration.Setup;
using System.Net;
using System.Net.Http.Json;

namespace ShareBook.Test.Integration.Tests.InfrastructureTests;

public class ApiRateLimitingTests
{
    private const string ContactUsUrl = "/api/ContactUs/SendMessage";
    private const string ReportCopyrightUrl = "/api/Book/ReportCopyright/any-slug";

    [Fact]
    public async Task Login_ReturnsTheSameGenericFailure_ForKnownAndUnknownEmail()
    {
        using var factory = new ShareBookWebAppFactory();
        await SeedUserAsync(factory, "known-login@example.com");
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("x-requested-with", "web");
        client.DefaultRequestHeaders.Add("client-version", "test");

        var known = await client.PostAsJsonAsync("/api/Account/Login", new
        {
            email = "known-login@example.com",
            password = "incorrect-password"
        });
        var unknown = await client.PostAsJsonAsync("/api/Account/Login", new
        {
            email = "unknown-login@example.com",
            password = "incorrect-password"
        });

        known.StatusCode.Should().Be(HttpStatusCode.NotFound);
        unknown.StatusCode.Should().Be(HttpStatusCode.NotFound);

        var knownBody = await known.Content.ReadAsStringAsync();
        var unknownBody = await unknown.Content.ReadAsStringAsync();
        knownBody.Should().Contain("E-mail ou senha inválidos.");
        unknownBody.Should().Be(knownBody);
    }

    [Fact]
    public async Task ForgotPassword_ReturnsTheSameAcceptedResponse_ForKnownAndUnknownEmail()
    {
        using var factory = new ShareBookWebAppFactory();
        await SeedUserAsync(factory, "known-recovery@example.com");
        using var client = factory.CreateClient();
        var captcha = new string('a', 101);

        var known = await client.PostAsJsonAsync("/api/Account/ForgotMyPassword", new
        {
            email = "known-recovery@example.com",
            recaptchaReactive = captcha
        });
        var unknown = await client.PostAsJsonAsync("/api/Account/ForgotMyPassword", new
        {
            email = "unknown-recovery@example.com",
            recaptchaReactive = captcha
        });

        var knownBody = await known.Content.ReadAsStringAsync();
        var unknownBody = await unknown.Content.ReadAsStringAsync();
        known.StatusCode.Should().Be(HttpStatusCode.OK);
        unknown.StatusCode.Should().Be(HttpStatusCode.OK);
        knownBody.Should().Contain("Se houver uma conta com este e-mail, enviaremos as instruções para recuperação da senha.");
        unknownBody.Should().Be(knownBody);
    }

    [Fact]
    public async Task ConfirmEmail_ConsumesTheCodeAndUnlocksTheAccount()
    {
        using var factory = new ShareBookWebAppFactory();
        var confirmation = await SeedUnconfirmedUserAsync(factory);
        using var client = factory.CreateClient();

        var response = await client.PutAsJsonAsync("/api/Account/ConfirmEmail", new
        {
            email = "unconfirmed@example.com",
            code = confirmation.Code
        });

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var responseBody = await response.Content.ReadAsStringAsync();
        responseBody.Should().Contain("\"authenticated\":true");
        responseBody.Should().Contain("\"accessToken\":");
        using var scope = factory.Services.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var user = await context.Users.SingleAsync(x => x.Id == confirmation.UserId);
        user.EmailConfirmed.Should().BeTrue();
        user.EmailConfirmationToken.Should().BeNull();
        user.EmailConfirmationLinkToken.Should().BeNull();
        user.EmailConfirmationExpiresAt.Should().BeNull();

        var secondUse = await client.PutAsJsonAsync("/api/Account/ConfirmEmail", new
        {
            email = "unconfirmed@example.com",
            code = confirmation.Code
        });
        secondUse.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task ConfirmEmailLink_RequiresAnExplicitRequestAndUnlocksTheAccount()
    {
        using var factory = new ShareBookWebAppFactory();
        var confirmation = await SeedUnconfirmedUserAsync(factory);
        using var client = factory.CreateClient();

        var response = await client.PutAsJsonAsync("/api/Account/ConfirmEmailLink", new
        {
            token = confirmation.LinkToken
        });

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var responseBody = await response.Content.ReadAsStringAsync();
        responseBody.Should().Contain("\"authenticated\":true");
        using var scope = factory.Services.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var user = await context.Users.SingleAsync(x => x.Id == confirmation.UserId);
        user.EmailConfirmed.Should().BeTrue();
        user.EmailConfirmationToken.Should().BeNull();
        user.EmailConfirmationLinkToken.Should().BeNull();
        user.EmailConfirmationExpiresAt.Should().BeNull();

        var secondUse = await client.PutAsJsonAsync("/api/Account/ConfirmEmailLink", new
        {
            token = confirmation.LinkToken
        });
        secondUse.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task ResendEmailConfirmation_IsPublicAndDoesNotRevealWhetherTheAccountExists()
    {
        using var factory = new ShareBookWebAppFactory();
        var knownEmail = $"unconfirmed-resend-{Guid.NewGuid():N}@example.com";
        await SeedUnconfirmedUserAsync(factory, knownEmail);
        using var client = factory.CreateClient();

        var known = await client.PostAsJsonAsync("/api/Account/ResendEmailConfirmation", new
        {
            email = knownEmail
        });
        var unknown = await client.PostAsJsonAsync("/api/Account/ResendEmailConfirmation", new
        {
            email = "unknown-confirmation@example.com"
        });

        var knownBody = await known.Content.ReadAsStringAsync();
        known.StatusCode.Should().Be(HttpStatusCode.OK);
        unknown.StatusCode.Should().Be(HttpStatusCode.OK);
        (await unknown.Content.ReadAsStringAsync()).Should().Be(knownBody);
    }

    [Fact]
    public async Task Register_RejectsRequestsWithoutTermsAcceptance()
    {
        using var factory = new ShareBookWebAppFactory();
        using var client = factory.CreateClient();

        var response = await client.PostAsJsonAsync("/api/Account/Register", new
        {
            acceptTermOfUse = false
        });

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await response.Content.ReadAsStringAsync()).Should().Contain("aceite os Termos de Uso");
    }

    [Fact]
    public async Task ContactUs_BlocksWithTooManyRequests_AfterLimit()
    {
        using var factory = new ShareBookWebAppFactory().WithWebHostBuilder(b =>
            b.ConfigureAppConfiguration((_, c) => c.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ApiRateLimit:ContactUs:PermitLimit"] = "3",
                ["ApiRateLimit:ContactUs:WindowMinutes"] = "60"
            })));
        using var client = factory.CreateClient();

        // Corpo inválido de propósito: o limiter roda antes da action, então a tentativa conta
        // mesmo quando a validação falha (é exatamente o que um bot faz).
        for (var i = 0; i < 3; i++)
        {
            var allowed = await client.PostAsJsonAsync(ContactUsUrl, new { });
            allowed.StatusCode.Should().NotBe(HttpStatusCode.TooManyRequests);
        }

        var blocked = await client.PostAsJsonAsync(ContactUsUrl, new { });

        blocked.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        blocked.Headers.RetryAfter.Should().NotBeNull();
    }

    [Fact]
    public async Task Login_BlocksWithTooManyRequests_AfterLimit()
    {
        using var factory = new ShareBookWebAppFactory().WithWebHostBuilder(b =>
            b.ConfigureAppConfiguration((_, c) => c.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ApiRateLimit:Login:PermitLimit"] = "2",
                ["ApiRateLimit:Login:WindowMinutes"] = "15"
            })));
        using var client = factory.CreateClient();

        for (var i = 0; i < 2; i++)
        {
            var allowed = await client.PostAsJsonAsync("/api/Account/Login", new { });
            allowed.StatusCode.Should().NotBe(HttpStatusCode.TooManyRequests);
        }

        var blocked = await client.PostAsJsonAsync("/api/Account/Login", new { });

        blocked.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
    }

    [Fact]
    public async Task ReportCopyright_BlocksWithTooManyRequests_AfterLimit()
    {
        using var factory = new ShareBookWebAppFactory().WithWebHostBuilder(b =>
            b.ConfigureAppConfiguration((_, c) => c.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ApiRateLimit:ReportCopyright:PermitLimit"] = "2",
                ["ApiRateLimit:ReportCopyright:WindowMinutes"] = "60"
            })));
        using var client = factory.CreateClient();

        for (var i = 0; i < 2; i++)
        {
            var allowed = await client.PostAsJsonAsync(ReportCopyrightUrl, new { });
            allowed.StatusCode.Should().NotBe(HttpStatusCode.TooManyRequests);
        }

        var blocked = await client.PostAsJsonAsync(ReportCopyrightUrl, new { });

        blocked.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
    }

    [Fact]
    public async Task Disabled_NeverBlocks()
    {
        using var factory = new ShareBookWebAppFactory().WithWebHostBuilder(b =>
            b.ConfigureAppConfiguration((_, c) => c.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ApiRateLimit:Enabled"] = "false",
                ["ApiRateLimit:ContactUs:PermitLimit"] = "1",
                ["ApiRateLimit:ContactUs:WindowMinutes"] = "60"
            })));
        using var client = factory.CreateClient();

        for (var i = 0; i < 5; i++)
        {
            var response = await client.PostAsJsonAsync(ContactUsUrl, new { });
            response.StatusCode.Should().NotBe(HttpStatusCode.TooManyRequests);
        }
    }

    private static async Task SeedUserAsync(ShareBookWebAppFactory factory, string email)
    {
        using var scope = factory.Services.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        context.Users.Add(new User
        {
            Name = "Integration Test User",
            Email = email,
            Password = "not-used",
            PasswordSalt = "not-used",
            LastLogin = DateTime.UtcNow.AddMinutes(-1)
        });
        await context.SaveChangesAsync();
    }

    private static async Task<(Guid UserId, string Code, string LinkToken)> SeedUnconfirmedUserAsync(
        ShareBookWebAppFactory factory,
        string email = "unconfirmed@example.com")
    {
        using var scope = factory.Services.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var user = new User
        {
            Name = "Unconfirmed Test User",
            Email = email,
            Password = "not-used",
            PasswordSalt = "not-used",
            LastLogin = DateTime.UtcNow.AddMinutes(-1)
        };
        var confirmation = user.GenerateEmailConfirmationTokens(DateTime.UtcNow.AddHours(24));
        context.Users.Add(user);
        await context.SaveChangesAsync();
        return (user.Id, confirmation.Code, confirmation.LinkToken);
    }
}
