using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Sharebook.Jobs;
using ShareBook.Domain;
using ShareBook.Domain.Enums;
using ShareBook.Repository;
using ShareBook.Service;
using ShareBook.Service.AwsSqs;
using ShareBook.Service.Upload;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Xunit;

namespace ShareBook.Test.Unit.Jobs;

public class NewEbookWeeklyDigestTests
{
    [Fact]
    public async Task AddsTheTwoClosestUpcomingEbooksAndDoesNotSuppressSomeoneWhoAskedForReleaseNotice()
    {
        await using var context = NewContext();
        var availableCategory = new Category { Name = "Disponíveis" };
        var upcomingCategory = new Category { Name = "Em breve" };
        var recipient = NewUser("leitora@example.com");
        var upcomingOnlyUser = NewUser("só-em-breve@example.com");
        var today = DateOnly.FromDateTime(DateTime.Today);

        var availableBook = NewBook("Já disponível", availableCategory, BookStatus.Available, approvedAt: DateTime.Today);
        context.AddRange(
            availableCategory,
            upcomingCategory,
            recipient,
            upcomingOnlyUser,
            availableBook,
            NewBook("Primeiro agendado", upcomingCategory, BookStatus.Scheduled, releaseDate: today.AddDays(1)),
            NewBook("Segundo agendado", upcomingCategory, BookStatus.Scheduled, releaseDate: today.AddDays(30)),
            NewBook("Terceiro agendado", upcomingCategory, BookStatus.Scheduled, releaseDate: today.AddDays(90)));
        await context.SaveChangesAsync();
        context.BookReleaseInterests.Add(new BookReleaseInterest
        {
            BookId = availableBook.Id,
            UserId = recipient.Id,
            NotifiedAt = DateTime.UtcNow
        });
        await context.SaveChangesAsync();

        var books = new Mock<IBookRepository>();
        books.Setup(repository => repository.Get()).Returns(context.Books);
        var users = new Mock<IUserService>();
        users.Setup(service => service.GetByBookCategoryAffinityAsync(availableCategory.Id)).ReturnsAsync(new List<User> { recipient });
        users.Setup(service => service.GetByBookCategoryAffinityAsync(upcomingCategory.Id)).ReturnsAsync(new List<User> { recipient, upcomingOnlyUser });
        users.Setup(service => service.GenerateUnsubscribeToken(It.IsAny<Guid>())).Returns("token");
        var upload = new Mock<IUploadService>();
        upload.Setup(service => service.GetImageUrl(It.IsAny<string>(), "Books", It.IsAny<int>())).Returns("https://images.example/capa.jpg");
        var template = new Mock<IEmailTemplate>();
        var upcomingHtml = new List<string>();
        var ebookHtml = new List<string>();
        template.Setup(service => service.GenerateHtmlFromTemplateAsync("EbooksWeeklyDigestTemplate", It.IsAny<object>()))
            .Callback<string, object>((_, model) =>
            {
                upcomingHtml.Add((string)model.GetType().GetProperty("UpcomingEbooksSectionHtml")!.GetValue(model)!);
                ebookHtml.Add((string)model.GetType().GetProperty("EbookListHtml")!.GetValue(model)!);
            })
            .ReturnsAsync("<html></html>");

        var result = await CreateJob(context, books.Object, users.Object, upload.Object, template.Object).WorkAsync();

        Assert.Contains("Ebooks em breve incluídos: 2.", result.Details);
        Assert.Single(upcomingHtml);
        Assert.Contains("Primeiro agendado", upcomingHtml[0]);
        Assert.Contains("Segundo agendado", upcomingHtml[0]);
        Assert.DoesNotContain("Terceiro agendado", upcomingHtml[0]);
        Assert.Contains("Disponível em", upcomingHtml[0]);
        Assert.Contains("Quero ser avisado", upcomingHtml[0]);
        Assert.DoesNotContain("Ver livro digital", upcomingHtml[0]);
        Assert.Single(ebookHtml);
        Assert.Contains("capa.jpg", ebookHtml[0]);
        Assert.Contains("Ler agora", ebookHtml[0]);
    }

    private static NewEbookWeeklyDigest CreateJob(
        ApplicationDbContext context,
        IBookRepository books,
        IUserService users,
        IUploadService upload,
        IEmailTemplate template)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["AwsSqsSettings:IsActive"] = "true",
                ["ServerSettings:FrontendUrl"] = "https://www.sharebook.com.br"
            })
            .Build();
        var queue = new MailSenderLowPriorityQueue(Options.Create(new AwsSqsSettings { IsActive = false }));

        return new NewEbookWeeklyDigest(
            new Mock<IJobHistoryRepository>().Object,
            queue,
            books,
            users,
            configuration,
            template,
            upload,
            NullLoggerFactory.Instance,
            TimeProvider.System);
    }

    private static ApplicationDbContext NewContext()
        => new(new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options);

    private static User NewUser(string email) => new()
    {
        Name = email,
        Email = email,
        Password = "password",
        PasswordSalt = "salt",
        AllowSendingEmail = true
    };

    private static Book NewBook(string title, Category category, BookStatus status, DateTime? approvedAt = null, DateOnly? releaseDate = null) => new()
    {
        Title = title,
        Author = "Autoria",
        Slug = title.ToLowerInvariant().Replace(' ', '-'),
        ImageSlug = $"{title}.jpg",
        Category = category,
        CategoryId = category.Id,
        Type = BookType.Eletronic,
        Status = status,
        ApprovedAt = approvedAt,
        ReleaseDate = releaseDate
    };
}
