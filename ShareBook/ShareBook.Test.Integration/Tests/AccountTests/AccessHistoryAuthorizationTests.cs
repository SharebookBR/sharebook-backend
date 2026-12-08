using Microsoft.Extensions.DependencyInjection;
using ShareBook.Domain;
using ShareBook.Infra.CrossCutting.Identity;
using ShareBook.Infra.CrossCutting.Identity.Interfaces;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

namespace ShareBook.Test.Integration.Tests.AccountTests;

[Collection(nameof(ShareBookTestsFixture))]
public class AccessHistoryAuthorizationTests(ShareBookTestsFixture fixture)
{
    [Fact]
    public async Task WhoAccessed_RejectsAnotherAuthenticatedUser()
    {
        var users = fixture.ApplicationDbContext.Users
            .OrderBy(user => user.Email)
            .Take(2)
            .ToList();

        users.Should().HaveCount(2);

        var client = CreateAuthenticatedClient(users[0]);

        var response = await client.GetAsync($"/api/Account/WhoAccessed/{users[1].Id}");

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task WhoAccessed_AllowsTheAuthenticatedOwner()
    {
        var user = fixture.ApplicationDbContext.Users
            .OrderBy(user => user.Email)
            .First();

        var client = CreateAuthenticatedClient(user);

        var response = await client.GetAsync($"/api/Account/WhoAccessed/{user.Id}");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    private HttpClient CreateAuthenticatedClient(User user)
    {
        var client = fixture.ShareBookWebAppFactory.CreateClient();
        var services = fixture.ShareBookWebAppFactory.Services;
        var signInManager = services.GetRequiredService<IApplicationSignInManager>();
        var signingConfigurations = services.GetRequiredService<SigningConfigurations>();
        var tokenConfigurations = services.GetRequiredService<TokenConfigurations>();
        var signedIn = signInManager.GenerateTokenAndSetIdentity(
            user,
            signingConfigurations,
            tokenConfigurations);

        using var payload = JsonDocument.Parse(JsonSerializer.Serialize(signedIn));
        var token = payload.RootElement
            .GetProperty("accessToken")
            .GetString();

        token.Should().NotBeNullOrWhiteSpace();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }
}
