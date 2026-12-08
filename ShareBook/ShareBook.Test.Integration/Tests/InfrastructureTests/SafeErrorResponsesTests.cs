using Microsoft.Extensions.DependencyInjection;
using ShareBook.Domain;
using ShareBook.Domain.Enums;
using ShareBook.Infra.CrossCutting.Identity;
using ShareBook.Infra.CrossCutting.Identity.Interfaces;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

namespace ShareBook.Test.Integration.Tests.InfrastructureTests;

[Collection(nameof(ShareBookTestsFixture))]
public class SafeErrorResponsesTests(ShareBookTestsFixture fixture)
{
    [Fact]
    public async Task BookWithMalformedGuid_ReturnsBadRequest()
    {
        using var client = CreateAuthenticatedAdminClient();

        var response = await client.GetAsync("/api/Book/not-a-guid");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task BookWithInvalidImage_ReturnsBadRequestWithoutPersistingBook()
    {
        using var client = CreateAuthenticatedAdminClient();
        var category = fixture.ApplicationDbContext.Categories
            .First(category => category.ParentCategoryId != null);
        var title = $"Imagem inválida {Guid.NewGuid():N}";

        var response = await client.PostAsJsonAsync("/api/Book", new
        {
            Title = title,
            Author = "Teste de segurança",
            CategoryId = category.Id,
            ImageName = "capa.jpg",
            ImageBytes = new byte[] { 1, 2, 3, 4 },
            FreightOption = FreightOption.WithoutFreight,
            Type = BookType.Printed
        });

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync())
            .Should().Contain("imagem enviada é inválida ou está corrompida");
        fixture.ApplicationDbContext.Books.Should().NotContain(book => book.Title == title);
    }

    private HttpClient CreateAuthenticatedAdminClient()
    {
        var admin = fixture.ApplicationDbContext.Users
            .First(user => user.Profile == Profile.Administrator);
        var client = fixture.ShareBookWebAppFactory.CreateClient();
        var services = fixture.ShareBookWebAppFactory.Services;
        var signInManager = services.GetRequiredService<IApplicationSignInManager>();
        var signingConfigurations = services.GetRequiredService<SigningConfigurations>();
        var tokenConfigurations = services.GetRequiredService<TokenConfigurations>();
        var signedIn = signInManager.GenerateTokenAndSetIdentity(
            admin,
            signingConfigurations,
            tokenConfigurations);

        using var payload = JsonDocument.Parse(JsonSerializer.Serialize(signedIn));
        var token = payload.RootElement.GetProperty("accessToken").GetString();

        token.Should().NotBeNullOrWhiteSpace();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }
}
