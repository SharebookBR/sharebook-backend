using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using System.Collections.Generic;
using ShareBook.Domain.Common;
using ShareBook.Service.Recaptcha;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace ShareBook.Test.Unit.Services;

public class RecaptchaServiceTests
{
    private const string validRecaptcha = "asdaasdjasodaj7i364yubki23y728374234b2jk34h2347i26348724yh2bjhk34g2j34t273842384iuh2h4j234g2j34t27834bjh";
    private const string invalidRecaptcha = "123456";

    private static RecaptchaService Create(string? secret, HttpMessageHandler? handler = null)
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(secret is null
                ? []
                : new Dictionary<string, string?> { [RecaptchaService.SecretKeyConfig] = secret })
            .Build();
        return new RecaptchaService(new HttpClient(handler ?? new StubHandler(HttpStatusCode.OK, "{}")), config, NullLogger<RecaptchaService>.Instance);
    }

    [Fact]
    public async Task WithoutSecret_ValidFormat_PassesLegacyCheck()
    {
        Result result = await Create(secret: null).ValidateAsync(validRecaptcha);
        Assert.True(result.Success);
    }

    [Fact]
    public async Task InvalidFormat_IsRejected_WithOrWithoutSecret()
    {
        Assert.False((await Create(null).ValidateAsync(invalidRecaptcha)).Success);
        Assert.False((await Create("secret").ValidateAsync(invalidRecaptcha)).Success);
        Assert.False((await Create("secret").ValidateAsync(string.Empty)).Success);
    }

    [Fact]
    public async Task WithSecret_GoogleSaysSuccess_Passes()
    {
        var handler = new StubHandler(HttpStatusCode.OK, "{\"success\":true}");
        Result result = await Create("secret", handler).ValidateAsync(validRecaptcha);

        Assert.True(result.Success);
        Assert.Contains("secret=secret", handler.LastBody);
        Assert.Equal("https://www.google.com/recaptcha/api/siteverify", handler.LastUri);
    }

    [Fact]
    public async Task WithSecret_GoogleRejectsFakeToken_Fails()
    {
        // O caso do bot: string com mais de 100 caracteres que o Google nunca emitiu.
        var handler = new StubHandler(HttpStatusCode.OK, "{\"success\":false,\"error-codes\":[\"invalid-input-response\"]}");
        Result result = await Create("secret", handler).ValidateAsync(validRecaptcha);

        Assert.False(result.Success);
    }

    [Fact]
    public async Task WithSecret_GoogleUnavailable_FailsClosed()
    {
        Assert.False((await Create("secret", new StubHandler(HttpStatusCode.InternalServerError, "")).ValidateAsync(validRecaptcha)).Success);
        Assert.False((await Create("secret", new ThrowingHandler()).ValidateAsync(validRecaptcha)).Success);
    }

    private sealed class StubHandler(HttpStatusCode status, string json) : HttpMessageHandler
    {
        public string LastBody { get; private set; } = string.Empty;
        public string LastUri { get; private set; } = string.Empty;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            LastUri = request.RequestUri!.ToString();
            LastBody = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(ct);
            return new HttpResponseMessage(status) { Content = new StringContent(json) };
        }
    }

    private sealed class ThrowingHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            => throw new HttpRequestException("rede fora");
    }
}
