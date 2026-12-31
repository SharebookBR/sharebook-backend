using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using AutoMapper;
using ShareBook.Api.AutoMapper;
using ShareBook.Api.ViewModels;
using ShareBook.Domain;
using ShareBook.Domain.Common;
using ShareBook.Domain.Enums;
using ShareBook.Domain.Validators;
using ShareBook.Repository;
using ShareBook.Repository.UoW;
using ShareBook.Service;
using ShareBook.Service.AwsSqs;
using ShareBook.Service.EBook;
using ShareBook.Service.Upload;
using ShareBook.Test.Unit.Mocks;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace ShareBook.Test.Unit.Services;

public class BookServiceTests
{
    readonly Mock<IBookService> bookServiceMock;
    readonly Mock<IUploadService> uploadServiceMock;
    readonly Mock<IEBookService> ebookServiceMock;
    readonly Mock<IBookRepository> bookRepositoryMock;
    readonly Mock<ICategoryRepository> categoryRepositoryMock;
    readonly Mock<IBooksEmailService> bookEmailService;
    readonly Mock<IBookUsersEmailService> bookUsersEmailServiceMock;
    readonly Mock<IUnitOfWork> unitOfWorkMock;
    readonly Mock<IBookUserService> bookUserServiceMock;
    readonly Mock<IConfiguration> configurationMock;

    readonly Mock<NewBookQueue> sqsMock;
    readonly Mock<ICurrentUserAccessor> currentUserAccessorMock;
    readonly Mock<ITagService> tagServiceMock;
    readonly Guid _currentUserId;

    public BookServiceTests()
    {
        // Definindo quais serão as classes mockadas
        bookServiceMock = new Mock<IBookService>();
        uploadServiceMock = new Mock<IUploadService>();
        ebookServiceMock = new Mock<IEBookService>();
        unitOfWorkMock = new Mock<IUnitOfWork>();
        bookRepositoryMock = new Mock<IBookRepository>();
        categoryRepositoryMock = new Mock<ICategoryRepository>();
        bookEmailService = new Mock<IBooksEmailService>();
        bookUsersEmailServiceMock = new Mock<IBookUsersEmailService>();
        bookUserServiceMock = new Mock<IBookUserService>();
        configurationMock = new Mock<IConfiguration>();
        sqsMock = new Mock<NewBookQueue>();
        tagServiceMock = new Mock<ITagService>();
        _currentUserId = new Guid(new UserMock().GetClaimsUser().Identity!.Name!);
        currentUserAccessorMock = new Mock<ICurrentUserAccessor>();
        currentUserAccessorMock.Setup(x => x.UserId).Returns(_currentUserId);
        currentUserAccessorMock.Setup(x => x.RequireUserId()).Returns(_currentUserId);

        bookRepositoryMock.Setup(repo => repo.Get()).Returns(Array.Empty<Book>().AsQueryable());
        bookRepositoryMock.Setup(repo => repo.GetSlugsStartingWithAsync(It.IsAny<string>()))
            .ReturnsAsync(Array.Empty<string>());
        uploadServiceMock.Setup(service => service.UploadImageAsync(It.IsAny<byte[]>(), It.IsAny<string>(), It.IsAny<string>())).ReturnsAsync("Ok Mocked");
        ebookServiceMock.Setup(service => service.UploadPdfAsync(It.IsAny<Book>())).ReturnsAsync("EBooks/test-book.pdf");
        categoryRepositoryMock.Setup(repo => repo.Get()).Returns(new[] { new Category { Id = Guid.NewGuid(), Name = "Leaf" } }.AsQueryable());
        bookServiceMock.Setup(service => service.InsertAsync(It.IsAny<Book>())).ReturnsAsync(() => new Result<Book>(new Book())).Verifiable();
    }

    [Fact]
    public async Task RenewChooseDateNotifiesPeopleWithActiveRequests()
    {
        await using var context = await CreateEmptyContextAsync();
        var interestedUser = NewReleaseInterestUser("reader@example.com");
        var book = new Book
        {
            Title = "Livro em decisão",
            Author = "Autoria",
            ImageSlug = "livro-em-decisao.jpg",
            Status = BookStatus.AwaitingDonorDecision,
            ChooseDate = DateTime.UtcNow.AddDays(-1),
            CategoryId = Guid.NewGuid()
        };
        var request = new BookUser { Book = book, User = interestedUser };
        context.Books.Add(book);
        context.BookUser.Add(request);
        await context.SaveChangesAsync();
        var service = CreateService(new BookRepository(context), context);

        await service.RenewChooseDateAsync(book.Id);

        Assert.Equal(BookStatus.Available, book.Status);
        Assert.True(book.ChooseDate > DateTime.UtcNow.AddDays(9));
        bookUsersEmailServiceMock.Verify(email => email.SendEmailDecisionDatePostponedAsync(
            It.Is<Book>(updated => updated.Id == book.Id && updated.ChooseDate == book.ChooseDate),
            It.Is<IEnumerable<BookUser>>(users => users.Count() == 1 && users.Single().User.Email == "reader@example.com")), Times.Once);
    }

    [Fact]
    public async Task FullSearch_PublicSearch_ShouldReturnOnlyAvailableBooks()
    {
        await using var context = await CreateSearchContextAsync();
        var service = CreateService(new BookRepository(context), context);

        var result = await service.FullSearchAsync("clean", 1, 10, false);

        var book = Assert.Single(result.Items);
        Assert.Equal(BookStatus.Available, book.Status);
        Assert.Equal(1, result.TotalItems);
    }

    [Fact]
    public async Task BySlug_ShouldIncludeDonorInstagram()
    {
        await using var context = await CreateSearchContextAsync();
        var donor = await context.Users.SingleAsync();
        donor.Instagram = "@ana_escreve";
        await context.SaveChangesAsync();
        var service = CreateService(new BookRepository(context), context);

        var book = await service.BySlugAsync("clean-code-available");

        Assert.Equal("@ana_escreve", book!.User!.Instagram);
    }

    [Fact]
    public async Task SwapSlugsAsync_ShouldSwapOnlyTheSlugs_WhenLegacyBookIsResolvedBySlug()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseSqlite(connection)
            .Options;
        await using var context = new ApplicationDbContext(options);
        await context.Database.EnsureCreatedAsync();

        var user = new User
        {
            Name = "Slug donor",
            Email = "slug-donor@example.com",
            Password = "password",
            PasswordSalt = "salt",
            Address = new Address { City = "Rio", State = "RJ", Country = "Brasil" }
        };
        var category = new Category { Name = "Ficção científica" };
        var historicalBook = new Book
        {
            Title = "Jogos Vorazes legado",
            Author = "Suzanne Collins",
            Slug = "jogos-vorazes",
            ImageSlug = "jogos-vorazes.jpeg",
            Status = BookStatus.Canceled,
            User = user,
            Category = category
        };
        var campaignBook = new Book
        {
            Title = "Jogos Vorazes",
            Author = "Suzanne Collins",
            Slug = "jogos-vorazes_copy1",
            ImageSlug = "jogos-vorazes_copy1.jpg",
            Status = BookStatus.Scheduled,
            User = user,
            Category = category
        };
        context.Books.AddRange(historicalBook, campaignBook);
        await context.SaveChangesAsync();

        var service = CreateService(new BookRepository(context), context, new UnitOfWork(context));

        await service.SwapSlugsAsync(Guid.NewGuid(), campaignBook.Id, historicalBook.Slug);

        context.ChangeTracker.Clear();
        var updatedHistorical = await context.Books.SingleAsync(book => book.Id == historicalBook.Id);
        var updatedCampaign = await context.Books.SingleAsync(book => book.Id == campaignBook.Id);

        Assert.Equal("jogos-vorazes_copy1", updatedHistorical.Slug);
        Assert.Equal("jogos-vorazes", updatedCampaign.Slug);
        Assert.Equal(BookStatus.Canceled, updatedHistorical.Status);
        Assert.Equal(BookStatus.Scheduled, updatedCampaign.Status);
        Assert.Equal("jogos-vorazes_copy1.jpg", updatedCampaign.ImageSlug);
    }

    [Fact]
    public async Task ApproveAsync_ShouldPromoteApprovedCopyToPrimarySlug()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseSqlite(connection)
            .Options;
        await using var context = new ApplicationDbContext(options);
        await context.Database.EnsureCreatedAsync();

        var category = new Category { Name = "Ficção científica" };
        var formerPrimary = new Book
        {
            Title = "Jogos Vorazes legado",
            Author = "Suzanne Collins",
            Slug = "jogos-vorazes",
            ImageSlug = "jogos-vorazes.jpeg",
            Status = BookStatus.Received,
            Category = category
        };
        var approvedCopy = new Book
        {
            Title = "Jogos Vorazes",
            Author = "Suzanne Collins",
            Slug = "jogos-vorazes_copy1",
            ImageSlug = "jogos-vorazes_copy1.jpg",
            Status = BookStatus.WaitingApproval,
            Category = category
        };
        context.Books.AddRange(formerPrimary, approvedCopy);
        await context.SaveChangesAsync();

        configurationMock.Setup(configuration => configuration["SharebookSettings:DaysInShowcase"]).Returns("10");
        var service = CreateService(new BookRepository(context), context, new UnitOfWork(context));

        await service.ApproveAsync(approvedCopy.Id, DateTime.UtcNow.AddDays(10));

        context.ChangeTracker.Clear();
        var updatedFormerPrimary = await context.Books.SingleAsync(book => book.Id == formerPrimary.Id);
        var updatedApprovedCopy = await context.Books.SingleAsync(book => book.Id == approvedCopy.Id);

        Assert.Equal("jogos-vorazes_copy1", updatedFormerPrimary.Slug);
        Assert.Equal("jogos-vorazes", updatedApprovedCopy.Slug);
        Assert.Equal(BookStatus.Available, updatedApprovedCopy.Status);
    }

    [Fact]
    public async Task ApproveAsync_ShouldKeepAvailablePrimaryWhenNewCopyIsScheduled()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseSqlite(connection)
            .Options;
        await using var context = new ApplicationDbContext(options);
        await context.Database.EnsureCreatedAsync();

        var category = new Category { Name = "Ficção científica" };
        var availablePrimary = new Book
        {
            Title = "Jogos Vorazes",
            Author = "Suzanne Collins",
            Slug = "jogos-vorazes",
            ImageSlug = "jogos-vorazes.jpg",
            Status = BookStatus.Available,
            Category = category
        };
        var scheduledCopy = new Book
        {
            Title = "Jogos Vorazes",
            Author = "Suzanne Collins",
            Slug = "jogos-vorazes_copy1",
            ImageSlug = "jogos-vorazes_copy1.jpg",
            Status = BookStatus.WaitingApproval,
            Category = category
        };
        context.Books.AddRange(availablePrimary, scheduledCopy);
        await context.SaveChangesAsync();

        configurationMock.Setup(configuration => configuration["SharebookSettings:DaysInShowcase"]).Returns("10");
        var service = CreateService(new BookRepository(context), context, new UnitOfWork(context));

        await service.ApproveAsync(scheduledCopy.Id, releaseDate: DateOnly.FromDateTime(DateTime.UtcNow).AddDays(7));

        context.ChangeTracker.Clear();
        var updatedAvailablePrimary = await context.Books.SingleAsync(book => book.Id == availablePrimary.Id);
        var updatedScheduledCopy = await context.Books.SingleAsync(book => book.Id == scheduledCopy.Id);

        Assert.Equal("jogos-vorazes", updatedAvailablePrimary.Slug);
        Assert.Equal("jogos-vorazes_copy1", updatedScheduledCopy.Slug);
        Assert.Equal(BookStatus.Scheduled, updatedScheduledCopy.Status);
    }

    [Fact]
    public async Task GetNewest15EBooksAsync_ShouldOrderByApprovalDateWithCreationDateFallback()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseSqlite(connection)
            .Options;
        await using var context = new ApplicationDbContext(options);
        await context.Database.EnsureCreatedAsync();
        var user = new User
        {
            Name = "Showcase Donor",
            Email = "showcase@example.com",
            Password = "password",
            PasswordSalt = "salt",
            Address = new Address { City = "Sao Paulo", State = "SP", Country = "Brasil" }
        };
        var category = new Category { Name = "Sociedade & Mundo" };

        context.Books.AddRange(
            new Book
            {
                Title = "Aprovado Agora", Author = "Autora", Slug = "aprovado-agora", ImageSlug = "aprovado-agora.png",
                Status = BookStatus.Available, Type = BookType.Eletronic,
                CreationDate = new DateTime(2026, 1, 1), ApprovedAt = new DateTime(2026, 10, 30),
                User = user, Category = category
            },
            new Book
            {
                Title = "Aprovado Antes", Author = "Autor", Slug = "aprovado-antes", ImageSlug = "aprovado-antes.png",
                Status = BookStatus.Available, Type = BookType.Eletronic,
                CreationDate = new DateTime(2026, 10, 20), ApprovedAt = new DateTime(2026, 10, 29),
                User = user, Category = category
            },
            new Book
            {
                Title = "Legado Sem Data", Author = "Autora", Slug = "legado-sem-data", ImageSlug = "legado-sem-data.png",
                Status = BookStatus.Available, Type = BookType.Eletronic,
                CreationDate = new DateTime(2026, 10, 28),
                User = user, Category = category
            },
            new Book
            {
                Title = "Legado Mais Antigo", Author = "Autor", Slug = "legado-mais-antigo", ImageSlug = "legado-mais-antigo.png",
                Status = BookStatus.Available, Type = BookType.Eletronic,
                CreationDate = new DateTime(2026, 10, 27),
                User = user, Category = category
            });
        await context.SaveChangesAsync();

        // SaveChanges registra auditoria e fixa CreationDate no instante da gravação.
        // Ajustamos os dados de fixture diretamente para exercer o fallback de legados
        // sem passar novamente pela auditoria.
        await context.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE "Books" SET "CreationDate" = {new DateTime(2026, 10, 28)}
            WHERE "Slug" = {"legado-sem-data"}
            """);
        await context.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE "Books" SET "CreationDate" = {new DateTime(2026, 10, 27)}
            WHERE "Slug" = {"legado-mais-antigo"}
            """);
        context.ChangeTracker.Clear();

        var service = CreateService(new BookRepository(context), context);

        var books = await service.GetNewest15EBooksAsync();

        Assert.Equal(
            new[] { "Aprovado Agora", "Aprovado Antes", "Legado Sem Data", "Legado Mais Antigo" },
            books.Select(book => book.Title).ToArray());
    }

    [Fact]
    public async Task FullSearch_PublicSearch_ShouldIncludeUpcomingBooksWithTheirReleaseDate()
    {
        await using var context = await CreateSearchContextAsync();
        var user = await context.Users.FirstAsync();
        var category = await context.Categories.FirstAsync();
        context.Books.AddRange(
            new Book
            {
                Title = "Clean Code Em Breve", Author = "Robert Martin", ImageSlug = "clean-code-em-breve.png",
                Slug = "clean-code-em-breve", Status = BookStatus.Scheduled, Type = BookType.Printed,
                ReleaseDate = new DateOnly(2026, 11, 1), User = user, Category = category
            },
            new Book
            {
                Title = "Clean Code Aguardando Aprovacao", Author = "Robert Martin", ImageSlug = "clean-code-aprovacao.png",
                Slug = "clean-code-aprovacao", Status = BookStatus.WaitingApproval, User = user, Category = category
            });
        await context.SaveChangesAsync();
        var service = CreateService(new BookRepository(context), context);

        var result = await service.FullSearchAsync("clean", 1, 10, false);

        Assert.Equal(new[] { "Clean Code Available", "Clean Code Em Breve" }, result.Items.Select(b => b.Title).OrderBy(t => t).ToArray());
        Assert.Equal(new DateOnly(2026, 11, 1), result.Items.Single(b => b.Status == BookStatus.Scheduled).ReleaseDate);
    }

    [Fact]
    public async Task GetAdminBooksAsync_BookIdFilter_ReturnsOnlyMatchingBook()
    {
        await using var context = await CreateEmptyContextAsync();
        var donor = new User
        {
            Id = _currentUserId,
            Name = "Doadora",
            Email = "doadora@example.com",
            Password = "password",
            PasswordSalt = "salt",
            Address = new Address { City = "Sao Paulo", State = "SP", Country = "Brasil" }
        };
        var category = new Category { Name = "Literatura" };
        var matchingBook = new Book
        {
            Title = "Livro solicitado", Author = "Autora", Slug = "livro-solicitado",
            ImageSlug = "livro-solicitado.jpg", Status = BookStatus.WaitingApproval,
            Type = BookType.Printed, User = donor, Category = category
        };
        var otherBook = new Book
        {
            Title = "Outro livro", Author = "Autora", Slug = "outro-livro",
            ImageSlug = "outro-livro.jpg", Status = BookStatus.WaitingApproval,
            Type = BookType.Printed, User = donor, Category = category
        };
        context.Books.AddRange(matchingBook, otherBook);
        await context.SaveChangesAsync();

        var service = CreateService(new BookRepository(context), context);
        var result = await service.GetAdminBooksAsync(1, 24, bookId: matchingBook.Id);

        Assert.Equal(1, result.TotalItems);
        Assert.Equal(matchingBook.Id, Assert.Single(result.Items).Id);
    }

    [Fact]
    public async Task GetAdminBooksAsync_ScheduledBucket_ShouldOrderByReleaseDateAscending()
    {
        await using var context = await CreateEmptyContextAsync();
        var category = new Category { Name = "Tecnologia" };
        var donor = new User
        {
            Name = "Pessoa doadora",
            Email = "doadora@example.com",
            Password = "password",
            PasswordSalt = "salt",
            Address = new Address { City = "Sao Paulo", State = "SP", Country = "Brasil" }
        };
        context.Books.AddRange(
            new Book
            {
                Title = "Março", Author = "Autora", Slug = "marco", ImageSlug = "marco.jpg",
                Status = BookStatus.Scheduled, Type = BookType.Printed,
                ReleaseDate = new DateOnly(2027, 3, 1), User = donor, Category = category
            },
            new Book
            {
                Title = "Dezembro", Author = "Autor", Slug = "dezembro", ImageSlug = "dezembro.jpg",
                Status = BookStatus.Scheduled, Type = BookType.Printed,
                ReleaseDate = new DateOnly(2026, 12, 1), User = donor, Category = category
            },
            new Book
            {
                Title = "Fevereiro", Author = "Autora", Slug = "fevereiro", ImageSlug = "fevereiro.jpg",
                Status = BookStatus.Scheduled, Type = BookType.Printed,
                ReleaseDate = new DateOnly(2027, 2, 1), User = donor, Category = category
            });
        await context.SaveChangesAsync();

        var service = CreateService(new BookRepository(context), context);

        var result = await service.GetAdminBooksAsync(1, 24, bucket: "scheduled");

        Assert.Equal(new[] { "Dezembro", "Fevereiro", "Março" }, result.Items.Select(book => book.Title).ToArray());
    }

    [Fact]
    public async Task GetUserDonationsAsync_IncludesRequestedReleaseNotificationsRegardlessOfStatus()
    {
        await using var context = await CreateEmptyContextAsync();
        var donor = new User
        {
            Id = _currentUserId,
            Name = "Doadora",
            Email = "doadora@example.com",
            Password = "password",
            PasswordSalt = "salt",
            Address = new Address { City = "Sao Paulo", State = "SP", Country = "Brasil" }
        };
        var category = new Category { Name = "Literatura" };
        var scheduledBook = new Book
        {
            Title = "Em breve",
            Author = "Autora",
            Slug = "em-breve",
            ImageSlug = "em-breve.jpg",
            Status = BookStatus.Scheduled,
            ReleaseDate = new DateOnly(2026, 11, 15),
            Type = BookType.Printed,
            User = donor,
            Category = category
        };
        var availableBook = new Book
        {
            Title = "Disponível",
            Author = "Autor",
            Slug = "disponivel",
            ImageSlug = "disponivel.jpg",
            Status = BookStatus.Available,
            Type = BookType.Printed,
            User = donor,
            Category = category
        };

        context.Books.AddRange(scheduledBook, availableBook);
        await context.SaveChangesAsync();

        context.BookReleaseInterests.AddRange(
            new BookReleaseInterest { BookId = scheduledBook.Id, User = NewReleaseInterestUser("leitor-1@example.com") },
            new BookReleaseInterest { BookId = scheduledBook.Id, User = NewReleaseInterestUser("leitor-2@example.com") },
            new BookReleaseInterest { BookId = availableBook.Id, User = NewReleaseInterestUser("leitor-3@example.com") });
        await context.SaveChangesAsync();

        var service = CreateService(new BookRepository(context), context);

        var result = await service.GetUserDonationsAsync(_currentUserId, 1, 24);

        Assert.Equal(2, result.Items.Single(book => book.Id == scheduledBook.Id).ReleaseInterestCount);
        Assert.Equal(1, result.Items.Single(book => book.Id == availableBook.Id).ReleaseInterestCount);
    }

    [Fact]
    public async Task FullSearch_PublicSearch_ListsPhysicalAvailableThenUpcomingThenDigital()
    {
        await using var context = await CreateSearchContextAsync();
        var user = await context.Users.FirstAsync();
        var category = await context.Categories.FirstAsync();
        var available = await context.Books.FirstAsync(b => b.Status == BookStatus.Available);
        available.Type = BookType.Printed;
        available.CreationDate = new DateTime(2026, 1, 1);
        context.Books.AddRange(
            new Book
            {
                Title = "Clean Code Digital Novissimo", Author = "Robert Martin", ImageSlug = "clean-code-digital.png",
                Slug = "clean-code-digital", Status = BookStatus.Available, Type = BookType.Eletronic,
                CreationDate = new DateTime(2026, 10, 20), User = user, Category = category
            },
            new Book
            {
                Title = "Clean Code Em Breve", Author = "Robert Martin", ImageSlug = "clean-code-em-breve.png",
                Slug = "clean-code-em-breve", Status = BookStatus.Scheduled, Type = BookType.Printed,
                CreationDate = new DateTime(2026, 10, 1), ReleaseDate = new DateOnly(2026, 11, 1), User = user, Category = category
            });
        await context.SaveChangesAsync();
        var service = CreateService(new BookRepository(context), context);

        var result = await service.FullSearchAsync("clean", 1, 10, false);

        Assert.Equal(
            new[] { "Clean Code Available", "Clean Code Em Breve", "Clean Code Digital Novissimo" },
            result.Items.Select(b => b.Title).ToArray());
    }

    [Fact]
    public async Task FullSearch_AdminSearch_ShouldReturnBooksFromAllStatuses()
    {
        await using var context = await CreateSearchContextAsync();
        var service = CreateService(new BookRepository(context), context);

        var result = await service.FullSearchAsync("clean", 1, 10, true);

        Assert.Equal(2, result.Items.Count);
        Assert.Equal(2, result.TotalItems);
        Assert.Contains(result.Items, book => book.Status == BookStatus.Available);
        Assert.Contains(result.Items, book => book.Status == BookStatus.WaitingSend);
    }

    [Fact]
    public async Task SearchProjections_ScheduledBook_ShouldPreserveReleaseDate()
    {
        var releaseDate = new DateOnly(2026, 11, 1);
        await using var context = await CreateEmptyContextAsync();
        context.Books.Add(new Book
        {
            Title = "Calendar Release",
            Author = "Sharebook",
            Slug = "calendar-release",
            ImageSlug = "calendar-release.jpg",
            Status = BookStatus.Scheduled,
            ReleaseDate = releaseDate,
            Type = BookType.Printed,
            User = new User
            {
                Name = "Calendar Donor",
                Email = "calendar@example.com",
                Password = "password",
                PasswordSalt = "salt",
                Address = new Address
                {
                    City = "Sao Paulo",
                    State = "SP",
                    Country = "Brasil"
                }
            },
            Category = new Category { Name = "Fantasy" }
        });
        await context.SaveChangesAsync();

        var service = CreateService(new BookRepository(context), context);

        var bySlug = await service.BySlugAsync("calendar-release");
        var adminSearch = await service.FullSearchAsync("calendar", 1, 10, true);

        Assert.Equal(releaseDate, bySlug?.ReleaseDate);
        Assert.Equal(releaseDate, Assert.Single(adminSearch.Items).ReleaseDate);
    }

    // O UpdateBookVM nao carrega ImageSlug, entao um PUT sem imagem nova chega
    // ao service com ImageSlug nulo. Se o service copiar isso cegamente, o livro
    // perde a capa. Investigado a partir do incidente de 20/08/2026.
    [Fact]
    public async Task UpdateBookWithoutNewImage_ShouldKeepImageSlug()
    {
        var savedBook = BookMock.GetLordTheRings();
        savedBook.Id = Guid.NewGuid();
        savedBook.ImageSlug = "lotr.png";

        await using var context = await CreateEmptyContextAsync();
        context.Books.Add(savedBook);
        await context.SaveChangesAsync();

        var service = CreateService(bookRepositoryMock.Object, context);

        Result<Book> result = await service.UpdateAsync(new Book()
        {
            Id = savedBook.Id,
            Title = savedBook.Title,
            Author = savedBook.Author,
            CategoryId = savedBook.CategoryId,
            Synopsis = savedBook.Synopsis,
            FreightOption = FreightOption.City,
            ImageName = "",
            ImageBytes = null
        });

        Assert.Equal("lotr.png", result.Value.ImageSlug);
        Assert.Equal(1, result.Value.ImageVersion);
    }

    [Fact]
    public async Task UpdateBook_WhenTitleChanges_ShouldKeepPublicSlug()
    {
        var categoryId = Guid.NewGuid();
        var savedBook = BookMock.GetLordTheRings();
        savedBook.Id = Guid.NewGuid();
        savedBook.CategoryId = categoryId;
        savedBook.Slug = "lord-of-the-rings";

        categoryRepositoryMock
            .Setup(repo => repo.Get())
            .Returns(new[] { new Category { Id = categoryId, Name = "Leaf" } }.AsQueryable());

        await using var context = await CreateEmptyContextAsync();
        context.Books.Add(savedBook);
        await context.SaveChangesAsync();

        var service = CreateService(bookRepositoryMock.Object, context);

        var result = await service.UpdateAsync(new Book
        {
            Id = savedBook.Id,
            Title = "The Lord of the Rings",
            Author = savedBook.Author,
            CategoryId = categoryId,
            Synopsis = savedBook.Synopsis,
            FreightOption = FreightOption.City
        });

        Assert.True(result.Success);
        Assert.Equal("lord-of-the-rings", result.Value.Slug);
    }

    [Fact]
    public async Task AddBooksWithSameTitle_ShouldUseCopySuffixes()
    {
        var categoryId = Guid.NewGuid();

        categoryRepositoryMock
            .Setup(repo => repo.Get())
            .Returns(new[] { new Category { Id = categoryId, Name = "Leaf" } }.AsQueryable());

        await using var context = await CreateEmptyContextAsync();
        // GetSlugsStartingWithAsync precisa refletir o estado real do banco entre as duas
        // inserções, por isso usamos o BookRepository de verdade (não o mock) aqui.
        var service = CreateService(new BookRepository(context), context);

        var first = new Book
        {
            Title = "O Pequeno Príncipe",
            Author = "Antoine de Saint-Exupéry",
            ImageName = "first.png",
            ImageBytes = Encoding.UTF8.GetBytes("FIRST"),
            FreightOption = FreightOption.City,
            CategoryId = categoryId,
            Type = BookType.Printed
        };
        var second = new Book
        {
            Title = first.Title,
            Author = first.Author,
            ImageName = "second.png",
            ImageBytes = Encoding.UTF8.GetBytes("SECOND"),
            FreightOption = FreightOption.City,
            CategoryId = categoryId,
            Type = BookType.Printed
        };

        await service.InsertAsync(first);
        await service.InsertAsync(second);

        var insertedSlugs = await context.Books.OrderBy(b => b.CreationDate).Select(b => b.Slug).ToListAsync();
        Assert.Equal(2, insertedSlugs.Count);
        Assert.Equal("o-pequeno-principe", insertedSlugs[0]);
        Assert.Equal("o-pequeno-principe_copy1", insertedSlugs[1]);
    }

    [Fact]
    public async Task AddBook_WhenSlugIsTakenConcurrently_ShouldRetryWithNextCopy()
    {
        var categoryId = Guid.NewGuid();

        categoryRepositoryMock
            .Setup(repo => repo.Get())
            .Returns(new[] { new Category { Id = categoryId, Name = "Leaf" } }.AsQueryable());

        // Este teste depende de uma violação REAL de índice único (a mesma forma que o
        // Postgres/SQLite de produção lança), então usa SQLite de verdade em memória —
        // o provider InMemory do EF Core não aplica a msma exceção.
        await using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options;
        await using var context = new ApplicationDbContext(options);
        await context.Database.EnsureCreatedAsync();

        // SQLite de verdade aplica foreign keys (diferente do provider InMemory), então
        // precisamos de Category e User reais pra satisfazer as FKs de Book.
        var currentUserId = _currentUserId;
        context.Categories.Add(new Category { Id = categoryId, Name = "Leaf" });
        context.Users.Add(new User
        {
            Id = currentUserId,
            Name = "Autor do teste",
            Email = "concurrent-test@example.com",
            Password = "x",
            PasswordSalt = "y"
        });

        // Simula que outra requisição já ocupou o slug "clean-code" entre o cálculo do
        // slug disponível e a tentativa de insert desta requisição.
        context.Books.Add(new Book
        {
            Title = "Clean Code",
            Author = "Robert C. Martin",
            Slug = "clean-code",
            ImageSlug = "clean-code-existing.png",
            FreightOption = FreightOption.City,
            CategoryId = categoryId,
            UserId = currentUserId,
            Type = BookType.Printed
        });
        await context.SaveChangesAsync();

        var service = CreateService(new BookRepository(context), context);

        var result = await service.InsertAsync(new Book
        {
            Title = "Clean Code",
            Author = "Robert C. Martin",
            ImageName = "clean-code.png",
            ImageBytes = Encoding.UTF8.GetBytes("IMAGE"),
            FreightOption = FreightOption.City,
            CategoryId = categoryId,
            Type = BookType.Printed
        });

        Assert.True(result.Success);
        Assert.Equal("clean-code_copy1", result.Value.Slug);
    }

    [Fact]
    public async Task AddBook()
    {
        await using var context = await CreateEmptyContextAsync();
        var service = CreateService(bookRepositoryMock.Object, context);
        Result<Book> result = await service.InsertAsync(new Book()
        {
            Title = "Lord of the Rings",
            Author = "J. R. R. Tolkien",
            ImageName = "lotr.png",
            ImageBytes = Encoding.UTF8.GetBytes("STRINGBASE64"),
            FreightOption = FreightOption.City,
            CategoryId = Guid.NewGuid(),
            Type = BookType.Printed
        });
        Assert.NotNull(result);
        Assert.True(result.Success);
    }

    [Fact]
    public async Task AddEBookWithPdf()
    {
        await using var context = await CreateEmptyContextAsync();
        var service = CreateService(bookRepositoryMock.Object, context);
        Result<Book> result = await service.InsertAsync(new Book()
        {
            Title = "Clean Code",
            Author = "Robert C. Martin",
            ImageName = "clean-code.png",
            ImageBytes = Encoding.UTF8.GetBytes("STRINGBASE64"),
            CategoryId = Guid.NewGuid(),
            Type = BookType.Eletronic,
            PdfBytes = Encoding.UTF8.GetBytes("PDF_CONTENT_BASE64")
        });
        Assert.NotNull(result);
        Assert.True(result.Success);
    }

    [Fact]
    public async Task AddEBookWithoutPdf_ShouldFail()
    {
        await using var context = await CreateEmptyContextAsync();
        var service = CreateService(bookRepositoryMock.Object, context);
        Result<Book> result = await service.InsertAsync(new Book()
        {
            Title = "Clean Code",
            Author = "Robert C. Martin",
            ImageName = "clean-code.png",
            ImageBytes = Encoding.UTF8.GetBytes("STRINGBASE64"),
            CategoryId = Guid.NewGuid(),
            Type = BookType.Eletronic
        });
        Assert.NotNull(result);
        Assert.False(result.Success);
    }

    [Fact]
    public async Task AddPrintedBookWithoutFreight_ShouldFail()
    {
        await using var context = await CreateEmptyContextAsync();
        var service = CreateService(bookRepositoryMock.Object, context);
        Result<Book> result = await service.InsertAsync(new Book()
        {
            Title = "Lord of the Rings",
            Author = "J. R. R. Tolkien",
            ImageName = "lotr.png",
            ImageBytes = Encoding.UTF8.GetBytes("STRINGBASE64"),
            CategoryId = Guid.NewGuid(),
            Type = BookType.Printed
        });
        Assert.NotNull(result);
        Assert.False(result.Success);
    }

    [Fact]
    public async Task EBookShouldNotRequireFreight()
    {
        await using var context = await CreateEmptyContextAsync();
        var service = CreateService(bookRepositoryMock.Object, context);
        Result<Book> result = await service.InsertAsync(new Book()
        {
            Title = "Clean Code",
            Author = "Robert C. Martin",
            ImageName = "clean-code.png",
            ImageBytes = Encoding.UTF8.GetBytes("STRINGBASE64"),
            CategoryId = Guid.NewGuid(),
            Type = BookType.Eletronic,
            PdfBytes = Encoding.UTF8.GetBytes("PDF_CONTENT_BASE64")
        });
        Assert.NotNull(result);
        Assert.True(result.Success);
    }

    [Fact]
    public async Task AddDuplicateEBook_ShouldFail()
    {

        await using var context = await CreateEmptyContextAsync();
        // Simula que já existe um ebook com o mesmo título e autor no banco
        context.Books.Add(new Book
        {
            Title = "Clean Code",
            Author = "Robert C. Martin",
            ImageSlug = "clean-code-existing.png",
            Type = BookType.Eletronic,
            CategoryId = Guid.NewGuid()
        });
        await context.SaveChangesAsync();

        var service = CreateService(bookRepositoryMock.Object, context);

        Result<Book> result = await service.InsertAsync(new Book()
        {
            Title = "Clean Code",
            Author = "Robert C. Martin",
            ImageName = "clean-code.png",
            ImageBytes = Encoding.UTF8.GetBytes("STRINGBASE64"),
            CategoryId = Guid.NewGuid(),
            Type = BookType.Eletronic,
            PdfBytes = Encoding.UTF8.GetBytes("PDF_CONTENT_BASE64")
        });

        Assert.NotNull(result);
        Assert.False(result.Success);
        Assert.Contains("Já existe um e-book com este título e autor no catálogo.", result.Messages);
    }

    [Fact]
    public async Task AddDuplicatePrintedBook_ShouldNotCheckForDuplicateEBook()
    {

        await using var context = await CreateEmptyContextAsync();
        var service = CreateService(bookRepositoryMock.Object, context);

        Result<Book> result = await service.InsertAsync(new Book()
        {
            Title = "Lord of the Rings",
            Author = "J. R. R. Tolkien",
            ImageName = "lotr.png",
            ImageBytes = Encoding.UTF8.GetBytes("STRINGBASE64"),
            FreightOption = FreightOption.City,
            CategoryId = Guid.NewGuid(),
            Type = BookType.Printed
        });

        Assert.NotNull(result);
        Assert.True(result.Success);
    }

    [Fact]
    public async Task InsertBook_WithParentCategory_ShouldFail()
    {
        var parentCategoryId = Guid.NewGuid();

        categoryRepositoryMock
            .Setup(repo => repo.Get())
            .Returns(new[] { new Category { Id = Guid.NewGuid(), ParentCategoryId = parentCategoryId } }.AsQueryable());

        await using var context = await CreateEmptyContextAsync();
        var service = CreateService(bookRepositoryMock.Object, context);

        Result<Book> result = await service.InsertAsync(new Book()
        {
            Title = "Livro Teste",
            Author = "Autor Teste",
            ImageName = "teste.png",
            ImageBytes = Encoding.UTF8.GetBytes("STRINGBASE64"),
            CategoryId = parentCategoryId,
            FreightOption = FreightOption.City,
            Type = BookType.Printed
        });

        Assert.NotNull(result);
        Assert.False(result.Success);
        Assert.Contains("Selecione uma subcategoria final", result.Messages[0]);
    }

    [Fact]
    public async Task UpdateBook_WithParentCategory_ShouldFail()
    {
        var parentCategoryId = Guid.NewGuid();
        var bookId = Guid.NewGuid();

        categoryRepositoryMock
            .Setup(repo => repo.Get())
            .Returns(new[] { new Category { Id = Guid.NewGuid(), ParentCategoryId = parentCategoryId } }.AsQueryable());

        await using var context = await CreateEmptyContextAsync();
        var service = CreateService(bookRepositoryMock.Object, context);

        var result = await service.UpdateAsync(new Book
        {
            Id = bookId,
            Title = "Livro Original",
            Author = "Autor",
            CategoryId = parentCategoryId,
            Synopsis = "x"
        });

        Assert.NotNull(result);
        Assert.False(result.Success);
        Assert.Contains("Selecione uma subcategoria final", result.Messages[0]);
    }

    [Fact]
    public async Task UpdateBook_WhenCoverExtensionChanges_ShouldUploadUsingNewSlugAndDeleteOldFile()
    {
        var bookId = Guid.NewGuid();
        var categoryId = Guid.NewGuid();

        var savedBook = new Book
        {
            Id = bookId,
            Title = "Livro Original",
            Author = "Autor",
            CategoryId = categoryId,
            Synopsis = "x",
            Slug = "livro-original",
            ImageSlug = "livro-original.jpg"
        };

        categoryRepositoryMock
            .Setup(repo => repo.Get())
            .Returns(new[] { new Category { Id = categoryId, Name = "Leaf" } }.AsQueryable());

        await using var context = await CreateEmptyContextAsync();
        context.Books.Add(savedBook);
        await context.SaveChangesAsync();

        uploadServiceMock
            .Setup(service => service.UploadImageAsync(It.IsAny<byte[]>(), It.IsAny<string>(), It.IsAny<string>()))
            .ReturnsAsync("Ok Mocked");

        uploadServiceMock
            .Setup(service => service.DeleteReplacedImageAsync(
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<string>()))
            .Returns(Task.CompletedTask);

        var service = CreateService(bookRepositoryMock.Object, context);

        var result = await service.UpdateAsync(new Book
        {
            Id = bookId,
            Title = "Livro Original",
            Author = "Autor",
            CategoryId = categoryId,
            Synopsis = "x",
            ImageName = "nova-capa.png",
            ImageBytes = Encoding.UTF8.GetBytes("PNG_BYTES")
        });

        Assert.NotNull(result);
        Assert.True(result.Success);
        Assert.Equal(2, result.Value.ImageVersion);

        uploadServiceMock.Verify(service => service.UploadImageAsync(
            It.IsAny<byte[]>(),
            "livro-original.png",
            "Books"), Times.Once);

        uploadServiceMock.Verify(service => service.DeleteReplacedImageAsync(
            "livro-original.jpg",
            "livro-original.png",
            "Books"), Times.Once);
    }

    [Fact]
    public async Task UpdateEBook_WithNewPdf_ShouldUploadUsingSavedSlugAndPersistPath()
    {
        var bookId = Guid.NewGuid();
        var categoryId = Guid.NewGuid();
        var savedBook = new Book
        {
            Id = bookId,
            Title = "Livro Original",
            Author = "Autor",
            CategoryId = categoryId,
            Synopsis = "x",
            Type = BookType.Eletronic,
            Slug = "livro-original",
            ImageSlug = "livro-original.jpg",
            EBookPdfPath = "ebooks/livro-original.pdf"
        };
        var newPdfBytes = Encoding.UTF8.GetBytes("NEW_PDF");

        categoryRepositoryMock
            .Setup(repo => repo.Get())
            .Returns(new[] { new Category { Id = categoryId, Name = "Leaf" } }.AsQueryable());
        byte[] uploadedPdfBytes = Array.Empty<byte>();
        ebookServiceMock
            .Setup(service => service.UploadPdfAsync(It.IsAny<Book>()))
            .Callback<Book>(book => uploadedPdfBytes = book.PdfBytes)
            .ReturnsAsync("ebooks/livro-original.pdf");

        await using var context = await CreateEmptyContextAsync();
        context.Books.Add(savedBook);
        await context.SaveChangesAsync();

        var service = CreateService(bookRepositoryMock.Object, context);

        var result = await service.UpdateAsync(new Book
        {
            Id = bookId,
            Title = savedBook.Title,
            Author = savedBook.Author,
            CategoryId = categoryId,
            Synopsis = savedBook.Synopsis,
            PdfBytes = newPdfBytes
        });

        Assert.True(result.Success);
        Assert.Equal("ebooks/livro-original.pdf", result.Value.EBookPdfPath);
        Assert.Null(result.Value.PdfBytes);
        ebookServiceMock.Verify(service => service.Validate(It.Is<Book>(book =>
            book.Slug == "livro-original")), Times.Once);
        ebookServiceMock.Verify(service => service.UploadPdfAsync(It.Is<Book>(book =>
            book.Slug == "livro-original")), Times.Once);
        Assert.Same(newPdfBytes, uploadedPdfBytes);
    }

    [Fact]
    public async Task UpdateEBook_WithoutNewPdf_ShouldKeepExistingPdf()
    {
        var bookId = Guid.NewGuid();
        var categoryId = Guid.NewGuid();
        var savedBook = new Book
        {
            Id = bookId,
            Title = "Livro Original",
            Author = "Autor",
            CategoryId = categoryId,
            Synopsis = "x",
            Type = BookType.Eletronic,
            Slug = "livro-original",
            ImageSlug = "livro-original.jpg",
            EBookPdfPath = "ebooks/livro-original.pdf"
        };

        categoryRepositoryMock
            .Setup(repo => repo.Get())
            .Returns(new[] { new Category { Id = categoryId, Name = "Leaf" } }.AsQueryable());

        await using var context = await CreateEmptyContextAsync();
        context.Books.Add(savedBook);
        await context.SaveChangesAsync();

        var service = CreateService(bookRepositoryMock.Object, context);

        var result = await service.UpdateAsync(new Book
        {
            Id = bookId,
            Title = savedBook.Title,
            Author = savedBook.Author,
            CategoryId = categoryId,
            Synopsis = savedBook.Synopsis
        });

        Assert.True(result.Success);
        Assert.Equal("ebooks/livro-original.pdf", result.Value.EBookPdfPath);
        ebookServiceMock.Verify(service => service.Validate(It.IsAny<Book>()), Times.Never);
        ebookServiceMock.Verify(service => service.UploadPdfAsync(It.IsAny<Book>()), Times.Never);
    }

    [Fact]
    public async Task UpdatePrintedBook_ShouldPersistCustomLimitAndClearItBackToGlobalDefault()
    {
        var bookId = Guid.NewGuid();
        var categoryId = Guid.NewGuid();
        var savedBook = new Book
        {
            Id = bookId,
            Title = "Livro Original",
            Author = "Autor",
            ImageSlug = "livro-original.jpg",
            CategoryId = categoryId,
            Synopsis = "x",
            Status = BookStatus.Available,
            MaxRequestsOverride = 7
        };

        categoryRepositoryMock
            .Setup(repo => repo.Get())
            .Returns(new[] { new Category { Id = categoryId, Name = "Leaf" } }.AsQueryable());

        await using var context = await CreateEmptyContextAsync();
        context.Books.Add(savedBook);
        await context.SaveChangesAsync();

        var service = CreateService(bookRepositoryMock.Object, context);

        var customResult = await service.UpdateAsync(new Book
        {
            Id = bookId,
            Title = savedBook.Title,
            Author = savedBook.Author,
            CategoryId = categoryId,
            Synopsis = savedBook.Synopsis,
            MaxRequestsOverride = 12
        });

        Assert.True(customResult.Success);
        Assert.Equal(12, (await context.Books.FindAsync(bookId))!.MaxRequestsOverride);

        var defaultResult = await service.UpdateAsync(new Book
        {
            Id = bookId,
            Title = savedBook.Title,
            Author = savedBook.Author,
            CategoryId = categoryId,
            Synopsis = savedBook.Synopsis,
            MaxRequestsOverride = null
        });

        Assert.True(defaultResult.Success);
        Assert.Null((await context.Books.FindAsync(bookId))!.MaxRequestsOverride);
    }

    [Fact]
    public void AdminBookMappings_ShouldLoadAndAcceptCustomRequestLimit()
    {
        var mapperConfiguration = new MapperConfiguration(configuration =>
        {
            configuration.AddProfile<DomainToViewModelMappingProfile>();
            configuration.AddProfile<ViewModelToDomainMappingProfile>();
        }, NullLoggerFactory.Instance);
        var mapper = mapperConfiguration.CreateMapper();

        var adminBook = mapper.Map<BookVMAdm>(new Book
        {
            MaxRequestsOverride = 12,
            ApprovedAt = new DateTime(2026, 11, 1),
            User = new User { Name = "Doador", Address = new Address() },
            Category = new Category { Name = "Leaf" },
            BookTags = new List<BookTag>()
        });
        var updatedBook = mapper.Map<Book>(new UpdateBookVM
        {
            Title = "Livro",
            Author = "Autor",
            MaxRequestsOverride = 18,
            Type = "Printed"
        });

        Assert.Equal(12, adminBook.MaxRequestsOverride);
        Assert.Equal(new DateTime(2026, 11, 1), adminBook.ApprovedAt);
        Assert.Equal(18, updatedBook.MaxRequestsOverride);
    }

    [Fact]
    public void PublicEbookDonorMapping_ShouldExposeNormalizedInstagram()
    {
        var mapperConfiguration = new MapperConfiguration(configuration =>
        {
            configuration.AddProfile<DomainToViewModelMappingProfile>();
        }, NullLoggerFactory.Instance);
        var mapper = mapperConfiguration.CreateMapper();

        var book = mapper.Map<BookVM>(new Book
        {
            Type = BookType.Eletronic,
            User = new User
            {
                Name = "Ana Silva",
                Instagram = "@ana_escreve",
                Address = new Address()
            },
            Category = new Category { Name = "Aventuras e Fantasia" },
            BookTags = new List<BookTag>()
        });

        Assert.Equal("Ana S.", book.Donor!.DisplayName);
        Assert.Equal("https://www.instagram.com/ana_escreve/", book.Donor.Instagram);
    }

    [Fact]
    public async Task DeleteEBook_ShouldTryDeleteAssetsAndDeleteDbRecord()
    {
        var bookId = Guid.NewGuid();
        var savedBook = new Book
        {
            Id = bookId,
            Title = "Cloud",
            Author = "Sharebook",
            Type = BookType.Eletronic,
            ImageSlug = "cloud.jpg",
            EBookPdfPath = "ebooks/cloud.pdf",
            CategoryId = Guid.NewGuid(),
            Synopsis = "x"
        };

        await using var context = await CreateEmptyContextAsync();
        context.Books.Add(savedBook);
        await context.SaveChangesAsync();

        uploadServiceMock.Setup(service => service.DeleteFileIfExistsAsync("cloud.jpg", "Books")).Returns(Task.CompletedTask).Verifiable();
        ebookServiceMock.Setup(service => service.DeletePdfAsync(It.IsAny<Book>())).Returns(Task.CompletedTask).Verifiable();

        var service = CreateService(bookRepositoryMock.Object, context);

        var result = await service.DeleteAsync(bookId);

        Assert.NotNull(result);
        Assert.Null(await context.Books.FindAsync(bookId));
        uploadServiceMock.Verify(service => service.DeleteFileIfExistsAsync("cloud.jpg", "Books"), Times.Once);
        ebookServiceMock.Verify(service => service.DeletePdfAsync(It.Is<Book>(b => b.Id == bookId)), Times.Once);
    }

    [Fact]
    public async Task DeleteBook_ShouldDeleteDbRecordEvenWhenAssetCleanupFails()
    {
        var bookId = Guid.NewGuid();
        var savedBook = new Book
        {
            Id = bookId,
            Title = "Cloud",
            Author = "Sharebook",
            Type = BookType.Eletronic,
            ImageSlug = "cloud.jpg",
            EBookPdfPath = "ebooks/cloud.pdf",
            CategoryId = Guid.NewGuid(),
            Synopsis = "x"
        };

        await using var context = await CreateEmptyContextAsync();
        context.Books.Add(savedBook);
        await context.SaveChangesAsync();

        uploadServiceMock.Setup(service => service.DeleteFileIfExistsAsync(It.IsAny<string>(), It.IsAny<string>())).ThrowsAsync(new Exception("img error"));
        ebookServiceMock.Setup(service => service.DeletePdfAsync(It.IsAny<Book>())).ThrowsAsync(new Exception("pdf error"));

        var service = CreateService(bookRepositoryMock.Object, context);

        var result = await service.DeleteAsync(bookId);

        Assert.NotNull(result);
        Assert.Null(await context.Books.FindAsync(bookId));
    }

    private BookService CreateService(IBookRepository repository, ApplicationDbContext context, IUnitOfWork? unitOfWork = null)
        => new BookService(repository, context,
            unitOfWork ?? unitOfWorkMock.Object, new BookValidator(),
            uploadServiceMock.Object, bookEmailService.Object, configurationMock.Object,
            sqsMock.Object, ebookServiceMock.Object, categoryRepositoryMock.Object, TimeProvider.System, currentUserAccessorMock.Object, tagServiceMock.Object,
            bookUsersEmailServiceMock.Object);

    private static User NewReleaseInterestUser(string email) => new()
    {
        Name = email,
        Email = email,
        Password = "password",
        PasswordSalt = "salt",
        Address = new Address { City = "Sao Paulo", State = "SP", Country = "Brasil" }
    };

    private static async Task<ApplicationDbContext> CreateEmptyContextAsync()
    {
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        return await Task.FromResult(new ApplicationDbContext(options));
    }

    private static async Task<ApplicationDbContext> CreateSearchContextAsync()
    {
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        var context = new ApplicationDbContext(options);

        var user = new User
        {
            Name = "Search Donor",
            Email = "search@example.com",
            Password = "password",
            PasswordSalt = "salt",
            Address = new Address
            {
                City = "Sao Paulo",
                State = "SP",
                Country = "Brasil"
            }
        };
        var category = new Category { Name = "Software" };

        context.Books.AddRange(
            new Book
            {
                Title = "Clean Code Available",
                Author = "Robert Martin",
                ImageSlug = "clean-code-available.png",
                Slug = "clean-code-available",
                Status = BookStatus.Available,
                User = user,
                Category = category
            },
            new Book
            {
                Title = "Clean Code Waiting Send",
                Author = "Robert Martin",
                ImageSlug = "clean-code-waiting-send.png",
                Slug = "clean-code-waiting-send",
                Status = BookStatus.WaitingSend,
                User = user,
                Category = category
            });
        await context.SaveChangesAsync();

        return context;
    }
}
