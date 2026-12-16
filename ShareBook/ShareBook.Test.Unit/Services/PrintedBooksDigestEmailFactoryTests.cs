using Microsoft.Extensions.Configuration;
using Moq;
using ShareBook.Domain;
using ShareBook.Service;
using ShareBook.Service.Upload;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Xunit;

namespace ShareBook.Test.Unit.Services;

public class PrintedBooksDigestEmailFactoryTests
{
    [Fact]
    public async Task CreateAsync_UsesCoversEscapesCatalogTextAndCapsTheDigestAtFiveBooks()
    {
        var uploadService = new Mock<IUploadService>();
        uploadService
            .Setup(service => service.GetImageUrl(It.IsAny<string>(), "Books", It.IsAny<int>()))
            .Returns((string imageName, string _, int _) => $"https://api.sharebook.com.br/Images/Books/{imageName}");
        var userService = new Mock<IUserService>();
        userService.Setup(service => service.GenerateUnsubscribeToken(It.IsAny<Guid>())).Returns("token");
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ServerSettings:FrontendUrl"] = "https://www.sharebook.com.br"
            })
            .Build();
        var factory = new PrintedBooksDigestEmailFactory(
            new EmailTemplate(),
            uploadService.Object,
            userService.Object,
            configuration);
        var user = new User { Id = Guid.NewGuid(), Name = "Maria" };
        var books = Enumerable.Range(1, 6)
            .Select(index => new Book
            {
                Title = index == 1 ? "A & B" : $"Livro {index}",
                Author = $"Autora {index}",
                Slug = $"livro-{index}",
                ImageSlug = $"livro-{index}.jpg",
                ImageVersion = index,
                ApprovedAt = DateTime.UtcNow.AddMinutes(-index)
            })
            .ToList();

        var result = await factory.CreateAsync(user, books);

        Assert.Equal("5 livros novos chegaram à vitrine", result.Subject);
        Assert.Equal(5, result.DisplayedBooksCount);
        Assert.Equal(1, result.AdditionalBooksCount);
        Assert.Contains("Capa de A &amp; B", result.BodyHtml);
        Assert.Contains("https://api.sharebook.com.br/Images/Books/livro-1.jpg", result.BodyHtml);
        Assert.Contains("Além destes, chegou mais 1 livro físico", result.BodyHtml);
        Assert.DoesNotContain("Livro 6", result.BodyHtml);
        Assert.Equal(5, result.BodyHtml.Split("Tenho interesse").Length - 1);
    }
}
