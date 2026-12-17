using Microsoft.Extensions.Options;
using Moq;
using ShareBook.Domain;
using ShareBook.Service;
using ShareBook.Service.Server;
using System.Threading.Tasks;
using Xunit;

namespace ShareBook.Test.Unit.Services;

public class UserEmailServiceTests
{
    [Fact]
    public async Task ConfirmationEmail_HasBothTheCodeAndAFragmentLink()
    {
        var emailService = new Mock<IEmailService>();
        var template = new Mock<IEmailTemplate>();
        object? viewModel = null;
        template
            .Setup(service => service.GenerateHtmlFromTemplateAsync("EmailConfirmationTemplate", It.IsAny<object>()))
            .Callback<string, object>((_, model) => viewModel = model)
            .ReturnsAsync("<p>confirme seu e-mail</p>");
        var user = new User { Name = "Raffa", Email = "raffa@example.com" };
        var service = new UserEmailService(
            emailService.Object,
            template.Object,
            Options.Create(new ServerSettings { FrontendUrl = "https://www.sharebook.com.br" }));

        await service.SendEmailConfirmationCodeAsync(user, "123456", "link-token");

        emailService.Verify(s => s.SendImmediatelyAsync(
            "raffa@example.com",
            "Raffa",
            "<p>confirme seu e-mail</p>",
            "Confirme seu e-mail no Sharebook"), Times.Once);
        Assert.NotNull(viewModel);
        var link = viewModel!.GetType().GetProperty("EmailConfirmationLink")!.GetValue(viewModel)?.ToString();
        Assert.Equal("https://www.sharebook.com.br/confirmar-email#token=link-token", link);
    }
}
