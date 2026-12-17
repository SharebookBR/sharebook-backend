using AutoMapper;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Moq;
using ShareBook.Domain;
using ShareBook.Domain.Common;
using ShareBook.Domain.DTOs;
using ShareBook.Domain.Enums;
using ShareBook.Domain.Validators;
using ShareBook.Infra.CrossCutting.Identity.Interfaces;
using ShareBook.Repository;
using ShareBook.Repository.UoW;
using ShareBook.Service;
using ShareBook.Service.Authorization;
using ShareBook.Service.Onboarding;
using ShareBook.Service.Recaptcha;
using ShareBook.Test.Unit.Mocks;
using System;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace ShareBook.Test.Unit.Services;

public class UserServiceTests
{
    readonly Mock<IUserService> userServiceMock;
    readonly Mock<IApplicationSignInManager> signManagerMock;
    readonly Mock<IUserRepository> userRepositoryMock;
    readonly Mock<IBookRepository> bookRepositoryMock;
    readonly Mock<IUnitOfWork> unitOfWorkMock;
    readonly Mock<IUserEmailService> userEmailServiceMock;
    readonly Mock<IMapper> mapperMock;
    readonly Mock<IRecaptchaService> recaptchaServiceMock;
    readonly Mock<ILogger<UserService>> loggerMock;
    readonly Mock<IConfiguration> configMock;
    readonly Mock<ICurrentUserAccessor> currentUserAccessorMock;
    readonly Mock<IOnboardingJourneyService> onboardingJourneyServiceMock;
    readonly Guid _currentUserId;

    public UserServiceTests()
    {
        // Definindo quais serão as classes mockadas
        userServiceMock = new Mock<IUserService>();
        signManagerMock = new Mock<IApplicationSignInManager>();
        unitOfWorkMock = new Mock<IUnitOfWork>();
        userRepositoryMock = new Mock<IUserRepository>();
        bookRepositoryMock = new Mock<IBookRepository>();
        userEmailServiceMock = new Mock<IUserEmailService>();
        mapperMock = new Mock<IMapper>();
        recaptchaServiceMock = new Mock<IRecaptchaService>();
        loggerMock = new Mock<ILogger<UserService>>();
        configMock = new Mock<IConfiguration>();
        onboardingJourneyServiceMock = new Mock<IOnboardingJourneyService>();

        //Simula login do usuario
        var claimsUser = new UserMock().GetClaimsUser();
        _currentUserId = new Guid(claimsUser.Identity.Name);
        currentUserAccessorMock = new Mock<ICurrentUserAccessor>();
        currentUserAccessorMock.Setup(x => x.UserId).Returns(_currentUserId);
        currentUserAccessorMock.Setup(x => x.RequireUserId()).Returns(_currentUserId);

        userServiceMock.Setup(service => service.InsertAsync(It.IsAny<User>())).Verifiable();
        userServiceMock.Setup(service => service.UpdateAsync(It.IsAny<User>())).Verifiable();
    }

    private static ApplicationDbContext CreateContext(string databaseName = null) => new ApplicationDbContext(
        new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase(databaseName ?? Guid.NewGuid().ToString())
            .Options);

    private UserService CreateService(ApplicationDbContext context, TimeProvider? timeProvider = null)
        => new UserService(userRepositoryMock.Object, bookRepositoryMock.Object, context, unitOfWorkMock.Object,
            new UserValidator(), mapperMock.Object, userEmailServiceMock.Object, recaptchaServiceMock.Object, configMock.Object, timeProvider ?? TimeProvider.System, currentUserAccessorMock.Object, onboardingJourneyServiceMock.Object);

    #region Category affinity

    [Fact]
    public async Task CategoryAffinity_CombinesPrintedRequestsAndAuthenticatedEbookDownloads_WithoutDuplicates()
    {
        await using var context = CreateContext();
        var category = new Category { Id = Guid.NewGuid(), Name = "Ficção" };
        var requester = NewEmailUser("requester@example.com");
        var downloader = NewEmailUser("downloader@example.com");
        var both = NewEmailUser("both@example.com");
        var unsubscribed = NewEmailUser("unsubscribed@example.com", allowSendingEmail: false);
        var printed = NewBook(category, BookType.Printed);
        var ebook = NewBook(category, BookType.Eletronic);

        context.AddRange(category, requester, downloader, both, unsubscribed, printed, ebook);
        await context.SaveChangesAsync();

        context.BookUser.AddRange(
            new BookUser { BookId = printed.Id, UserId = requester.Id },
            new BookUser { BookId = printed.Id, UserId = both.Id });
        context.BookDownloadEvents.AddRange(
            new BookDownloadEvent { BookId = ebook.Id, UserId = downloader.Id },
            new BookDownloadEvent { BookId = ebook.Id, UserId = both.Id },
            new BookDownloadEvent { BookId = ebook.Id, UserId = null },
            new BookDownloadEvent { BookId = ebook.Id, UserId = unsubscribed.Id });
        await context.SaveChangesAsync();

        userRepositoryMock.Setup(repo => repo.Get()).Returns(context.Users);

        var users = await CreateService(context).GetByBookCategoryAffinityAsync(category.Id);

        Assert.Equal(3, users.Count);
        Assert.Contains(users, user => user.Id == requester.Id);
        Assert.Contains(users, user => user.Id == downloader.Id);
        Assert.Contains(users, user => user.Id == both.Id);
        Assert.DoesNotContain(users, user => user.Id == unsubscribed.Id);
    }

    private static User NewEmailUser(string email, bool allowSendingEmail = true) => new()
    {
        Id = Guid.NewGuid(),
        Name = email,
        Email = email,
        Password = "password",
        PasswordSalt = "salt",
        AllowSendingEmail = allowSendingEmail
    };

    private static Book NewBook(Category category, BookType type) => new()
    {
        Id = Guid.NewGuid(),
        Title = $"Livro {Guid.NewGuid():N}",
        Author = "Autor",
        Slug = $"livro-{Guid.NewGuid():N}",
        ImageSlug = $"capa-{Guid.NewGuid():N}.jpg",
        Category = category,
        CategoryId = category.Id,
        Type = type,
        Status = BookStatus.Available
    };

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    #endregion

    #region Register User

    [Fact]
    public async Task RegisterInvalidUser()
    {
        await using var context = CreateContext();
        var service = CreateService(context);

        Result<User> result = await service.InsertAsync(new User()
        {
            Email = "",
            Password = ""
        });
        Assert.NotNull(result);
        Assert.False(result.Success);
    }

    [Fact]
    public async Task RegisterNewUser_CreatesAnUnconfirmedAccount()
    {
        await using var context = CreateContext();
        var mappedUser = new User
        {
            Name = "Pessoa nova",
            Email = "PESSOA.NOVA@EXAMPLE.COM",
            Password = "senha-segura",
            Phone = "11999999999",
            Address = new Address
            {
                Street = "Rua das Flores",
                Number = "10",
                Neighborhood = "Centro",
                PostalCode = "01000-000",
                City = "São Paulo",
                State = "SP",
                Country = "Brasil"
            }
        };

        mapperMock
            .Setup(mapper => mapper.Map<User>(It.IsAny<RegisterUserDTO>()))
            .Returns(mappedUser);
        recaptchaServiceMock
            .Setup(service => service.ValidateAsync(It.IsAny<string>()))
            .ReturnsAsync(new Result());
        onboardingJourneyServiceMock
            .Setup(service => service.EnrollAsync(It.IsAny<User>()))
            .Returns(Task.CompletedTask);

        var result = await CreateService(context).InsertAsync(new RegisterUserDTO
        {
            Name = mappedUser.Name,
            Email = mappedUser.Email,
            Password = mappedUser.Password,
            Age = 30,
            AcceptTermOfUse = true,
            RecaptchaReactive = new string('a', 101)
        });

        Assert.True(result.Success);
        Assert.NotNull(result.Value);
        Assert.False(result.Value!.EmailConfirmed);

        var persistedUser = await context.Users.SingleAsync();
        Assert.False(persistedUser.EmailConfirmed);
        Assert.Equal("pessoa.nova@example.com", persistedUser.Email);
    }

    [Fact]
    public async Task RegisterWithoutAcceptingTerms_IsRejectedBeforeCreatingTheAccount()
    {
        await using var context = CreateContext();

        var result = await CreateService(context).InsertAsync(new RegisterUserDTO
        {
            Name = "Pessoa nova",
            Email = "pessoa@example.com",
            Password = "senha-segura",
            Age = 30,
            AcceptTermOfUse = false,
        });

        Assert.False(result.Success);
        Assert.Contains(result.Messages, message => message.Contains("aceite os Termos de Uso"));
        Assert.Empty(context.Users);
        mapperMock.Verify(mapper => mapper.Map<User>(It.IsAny<RegisterUserDTO>()), Times.Never);
    }

    [Fact]
    public async Task SendEmailConfirmationCode_ExpiresAfterTwentyFourHours()
    {
        await using var context = CreateContext();
        var now = new DateTimeOffset(2026, 12, 9, 23, 0, 0, TimeSpan.Zero);
        var user = NewEmailUser("pessoa@example.com");
        user.EmailConfirmed = false;
        context.Users.Add(user);
        await context.SaveChangesAsync();

        var result = await CreateService(context, new FixedTimeProvider(now))
            .SendEmailConfirmationCodeAsync(user.Email);

        Assert.True(result.Success);
        Assert.Equal(now.UtcDateTime.AddHours(24), user.EmailConfirmationExpiresAt);
        userEmailServiceMock.Verify(service => service.SendEmailConfirmationCodeAsync(user, It.IsAny<string>(), It.IsAny<string>()), Times.Once);
    }
    #endregion

    #region Update User

    [Fact]
    public async Task UpdateValidUser()
    {
        // ChangeAddress() troca a instância de Address por uma nova (reaproveitando o Id
        // antigo) e o UpdateAsync depende do EF fazer o fixup dessa troca via chave —
        // o provider InMemory não resolve esse padrão da mesma forma que um provider
        // relacional de verdade (Postgres em produção), por isso usamos SQLite aqui.
        await using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options;
        await using var context = new ApplicationDbContext(options);
        await context.Database.EnsureCreatedAsync();

        context.Users.Add(new User
        {
            Id = _currentUserId,
            Name = "Sergio (antes do update)",
            Email = "sergio.antigo@example.com",
            Password = "x",
            PasswordSalt = "y",
            Address = new Address
            {
                PostalCode = "00000-000",
                Street = "Rua antiga",
                Number = "1",
                City = "São Paulo",
                Country = "Brasil",
                State = "SP",
                Neighborhood = "Antigo"
            }
        });
        await context.SaveChangesAsync();

        var service = CreateService(context);

        Result<User> result = await service.UpdateAsync(new User()
        {
            Email = "sergioprates.student@gmail.com",
            Linkedin = "https://www.linkedin.com/in/sergiopratesdossantos/",
            Name = "Sergio1",
            Phone = "584558999",
            Address = new Address()
            {
                PostalCode = "04473-140",
                Street = "Av sharebook",
                Number = "5",
                City = "São Paulo",
                Country = "Brasil",
                State = "SP",
                Neighborhood = "Interlagos"
            }
        });

        Assert.NotNull(result);
        Assert.True(result.Success);
    }

    [Fact]
    public async Task UpdateInvalidUser()
    {
        await using var context = CreateContext();
        var service = CreateService(context);

        Result<User> result = await service.UpdateAsync(new User()
        {
            Email = "",
            Linkedin = "",
            Name = "",
            Phone = "",
        });

        Assert.NotNull(result);
        Assert.False(result.Success);
    }

    [Fact]
    public async Task UpdateUserNotExists()
    {
        await using var context = CreateContext();
        var service = CreateService(context);

        Result<User> result = await service.UpdateAsync(new User()
        {
            Email = "sss@sss.com",
            Linkedin = ""
        });

        Assert.NotNull(result);
        Assert.False(result.Success);
    }

    #endregion

    #region Login User
    [Fact]
    public async Task LoginValidUser()
    {
        await using var context = CreateContext();
        context.Users.Add(UserMock.GetGrantee());
        await context.SaveChangesAsync();

        var service = CreateService(context);
        Result<User> result = await service.AuthenticationByEmailAndPasswordAsync(new User()
        {
            Email = "walter@sharebook.com",
            Password = "123456"
        });
        Assert.NotNull(result);
        Assert.Empty(result.Value.Password);
        Assert.Empty(result.Value.PasswordSalt);
        Assert.NotEmpty(result.Value.Name);
        Assert.True(result.Success);
    }

    [Fact]
    public async Task LoginInvalidPassword()
    {
        await using var context = CreateContext();
        context.Users.Add(UserMock.GetGrantee());
        await context.SaveChangesAsync();

        var service = CreateService(context);
        Result<User> result = await service.AuthenticationByEmailAndPasswordAsync(new User()
        {
            Email = "walter@sharebook.com",
            Password = "wrongpassword"
        });
        Assert.Equal("E-mail ou senha inválidos.", result.Messages[0]);
        Assert.False(result.Success);
    }

    [Fact]
    public async Task LoginInvalidEmail()
    {
        await using var context = CreateContext();
        context.Users.Add(UserMock.GetGrantee());
        await context.SaveChangesAsync();

        var service = CreateService(context);
        Result<User> result = await service.AuthenticationByEmailAndPasswordAsync(new User()
        {
            Email = "joao@sharebook.com",
            Password = "wrongpassword"
        });
        Assert.Equal("E-mail ou senha inválidos.", result.Messages[0]);
        Assert.False(result.Success);
    }

    [Fact]
    public async Task LoginUnconfirmedEmail_DoesNotCreateAnAuthenticatedSession()
    {
        await using var context = CreateContext();
        var user = UserMock.GetGrantee();
        user.EmailConfirmed = false;
        context.Users.Add(user);
        await context.SaveChangesAsync();

        var service = CreateService(context);
        var result = await service.AuthenticationByEmailAndPasswordAsync(new User
        {
            Email = "walter@sharebook.com",
            Password = "123456"
        });

        Assert.False(result.Success);
        Assert.Equal("Confirme seu e-mail antes de entrar.", result.Messages[0]);
    }
    #endregion
}
