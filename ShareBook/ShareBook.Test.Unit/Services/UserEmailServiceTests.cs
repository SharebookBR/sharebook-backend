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
    public async Task ConfirmationCode_IsSentImmediately_WithTheCodeInTheSubject()
    {
        var emailService = new Mock<IEmailService>();
        var template = new Mock<IEmailTemplate>();
        template
            .Setup(service => service.GenerateHtmlFromTemplateAsync("EmailConfirmationTemplate", It.IsAny<object>()))
            .ReturnsAsync("<p>confirme seu e-mail</p>");
        var user = new User { Name = "Raffa", Email = "raffa@example.com" };
        var service = new UserEmailService(
            emailService.Object,
            template.Object,
            Options.Create(new ServerSettings()));

        await service.SendEmailConfirmationCodeAsync(user, "123456");

        emailService.Verify(s => s.SendImmediatelyAsync(
            "raffa@example.com",
            "Raffa",
            "<p>confirme seu e-mail</p>",
            "Seu código Sharebook: 123456"), Times.Once);
    }
}
