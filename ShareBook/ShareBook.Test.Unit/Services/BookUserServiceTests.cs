using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Moq;
using ShareBook.Domain;
using ShareBook.Domain.Common;
using ShareBook.Domain.DTOs;
using ShareBook.Domain.Enums;
using ShareBook.Domain.Exceptions;
using ShareBook.Domain.Validators;
using ShareBook.Repository;
using ShareBook.Repository.UoW;
using ShareBook.Service;
using ShareBook.Service.Muambator;
using ShareBook.Test.Unit.Mocks;
using System;
using System.Linq.Expressions;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace ShareBook.Test.Unit.Services;

public class BookUserServiceTests
{
    private Guid bookId;

    readonly Mock<IBookService> bookServiceMock = new();
    readonly Mock<IBooksEmailService> bookEmailService = new();
    readonly Mock<IUnitOfWork> unitOfWorkMock = new();
    readonly Mock<IBookUsersEmailService> bookUsersEmailService = new();
    readonly Mock<BookUserValidator> bookUserValidator = new();
    readonly Mock<IMuambatorService> muambatorServiceMock = new();
    readonly Mock<IBookRepository> bookRepositoryMock = new();
    readonly Mock<IConfiguration> configurationMock = new();
    readonly Mock<ICurrentUserAccessor> currentUserAccessorMock = new();


    public BookUserServiceTests()
    {
        bookId = new Guid("5489A967-9320-4350-E6FC-08D5CC8498F3");

        configurationMock.Setup(c => c["SharebookSettings:MaxRequestsPerBook"]).Returns("50");

        bookServiceMock.SetReturnsDefault(true);

        bookServiceMock.Setup(s => s.AnyAsync(It.IsAny<Expression<Func<Book, bool>>>())).ReturnsAsync(true);
        bookServiceMock.Setup(s => s.GetBookWithAllUsersAsync(It.IsAny<Guid>())).ReturnsAsync(() =>
        {
            var book = BookMock.GetLordTheRings();
            book.Id = bookId;
            return book;
        });

        var currentUserId = new Guid(new UserMock().GetClaimsUser().Identity!.Name!);
        currentUserAccessorMock.Setup(x => x.UserId).Returns(currentUserId);
        currentUserAccessorMock.Setup(x => x.RequireUserId()).Returns(currentUserId);
    }

    private ApplicationDbContext CreateContext()
    {
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        var context = new ApplicationDbContext(options);
        context.Users.Add(new User
        {
            Id = currentUserAccessorMock.Object.RequireUserId(),
            Name = "Pessoa confirmada",
            Email = "confirmed@example.com",
            Password = "not-used",
            PasswordSalt = "not-used",
            EmailConfirmed = true
        });
        context.SaveChanges();
        return context;
    }

    [Fact]
    public async Task RequestBook()
    {
        await using var context = CreateContext();
        var service = new BookUserService(context,
            bookServiceMock.Object, bookUsersEmailService.Object, muambatorServiceMock.Object, bookRepositoryMock.Object,
            unitOfWorkMock.Object, bookUserValidator.Object, configurationMock.Object, currentUserAccessorMock.Object);


        string reason = "I need this book because I'm learning a new programming language.";

        await service.InsertAsync(bookId, reason);

        var insertedRequest = await context.BookUser.SingleOrDefaultAsync(bu => bu.BookId == bookId);
        Assert.NotNull(insertedRequest);
        Assert.Equal(reason, insertedRequest.Reason);
    }

    [Fact]
    public async Task RequestBook_WithUnconfirmedEmail_IsRejectedBeforeCreatingRequest()
    {
        await using var context = CreateContext();
        var currentUserId = currentUserAccessorMock.Object.RequireUserId();
        var user = await context.Users.SingleAsync(x => x.Id == currentUserId);
        user.EmailConfirmed = false;
        await context.SaveChangesAsync();

        var service = CreateService(context);

        var exception = await Assert.ThrowsAsync<ShareBookException>(() => service.InsertAsync(bookId, "quero muito"));

        Assert.Contains("Confirme seu e-mail", exception.Message);
        Assert.Empty(context.BookUser);
    }

    [Fact]
    public async Task RequestBook_WithCustomLimit_ClosesBookAtCustomLimit()
    {
        await using var context = CreateContext();
        var book = BookMock.GetLordTheRings();
        book.Id = bookId;
        book.MaxRequestsOverride = 1;
        bookServiceMock.Setup(s => s.GetBookWithAllUsersAsync(It.IsAny<Guid>())).ReturnsAsync(book);

        var service = new BookUserService(context,
            bookServiceMock.Object, bookUsersEmailService.Object, muambatorServiceMock.Object, bookRepositoryMock.Object,
            unitOfWorkMock.Object, bookUserValidator.Object, configurationMock.Object, currentUserAccessorMock.Object);

        await service.InsertAsync(bookId, "custom limit");

        Assert.Equal(BookStatus.AwaitingDonorDecision, book.Status);
        bookUsersEmailService.Verify(x => x.SendEmailMaxRequestsAsync(book), Times.Once);
    }

    [Fact]
    public async Task RequestBook_WhenScheduled_IsRejectedAndNothingIsSaved()
    {
        await using var context = CreateContext();
        var book = BookMock.GetLordTheRings();
        book.Id = bookId;
        book.Status = BookStatus.Scheduled;
        bookServiceMock.Setup(s => s.GetBookWithAllUsersAsync(It.IsAny<Guid>())).ReturnsAsync(book);

        var service = CreateService(context);

        var exception = await Assert.ThrowsAsync<ShareBook.Domain.Exceptions.ShareBookException>(() => service.InsertAsync(bookId, "quero muito"));

        Assert.Contains("ainda não foi liberado", exception.Message);
        Assert.Equal(0, await context.BookUser.CountAsync(x => x.BookId == bookId));
    }

    [Fact]
    public async Task RequestBook_WithoutOverride_UsesFallbackLimitOf50()
    {
        await using var context = CreateContext();
        var book = BookMock.GetLordTheRings();
        book.Id = bookId;
        book.MaxRequestsOverride = null;
        bookServiceMock.Setup(s => s.GetBookWithAllUsersAsync(It.IsAny<Guid>())).ReturnsAsync(book);
        configurationMock.Setup(c => c["SharebookSettings:MaxRequestsPerBook"]).Returns((string?)null);
        await AddRequestsAsync(context, bookId, 49);

        var service = CreateService(context);

        await service.InsertAsync(bookId, "fallback limit");

        Assert.Equal(50, await context.BookUser.CountAsync(x => x.BookId == bookId));
        Assert.Equal(BookStatus.AwaitingDonorDecision, book.Status);
        bookUsersEmailService.Verify(x => x.SendEmailMaxRequestsAsync(book), Times.Once);
    }

    [Fact]
    public async Task RequestBook_WithCustomLimit_RemainsAvailableBeforeLimit()
    {
        await using var context = CreateContext();
        var book = BookMock.GetLordTheRings();
        book.Id = bookId;
        book.MaxRequestsOverride = 2;
        bookServiceMock.Setup(s => s.GetBookWithAllUsersAsync(It.IsAny<Guid>())).ReturnsAsync(book);
        await AddRequestsAsync(context, bookId, 0);

        var service = CreateService(context);

        await service.InsertAsync(bookId, "before custom limit");

        Assert.Equal(BookStatus.Available, book.Status);
        bookUsersEmailService.Verify(x => x.SendEmailMaxRequestsAsync(It.IsAny<Book>()), Times.Never);
    }

    [Theory]
    [InlineData(2, 1, true)]
    [InlineData(51, 49, false)]
    [InlineData(51, 50, true)]
    public async Task RequestBook_UsesCustomLimitBelowOrAboveGlobalDefault(int customLimit, int existingRequests, bool shouldClose)
    {
        await using var context = CreateContext();
        var book = BookMock.GetLordTheRings();
        book.Id = bookId;
        book.MaxRequestsOverride = customLimit;
        bookServiceMock.Setup(s => s.GetBookWithAllUsersAsync(It.IsAny<Guid>())).ReturnsAsync(book);
        await AddRequestsAsync(context, bookId, existingRequests);

        var service = CreateService(context);

        await service.InsertAsync(bookId, "custom limit boundary");

        Assert.Equal(existingRequests + 1, await context.BookUser.CountAsync(x => x.BookId == bookId));
        Assert.Equal(shouldClose ? BookStatus.AwaitingDonorDecision : BookStatus.Available, book.Status);
        bookUsersEmailService.Verify(
            x => x.SendEmailMaxRequestsAsync(It.IsAny<Book>()),
            shouldClose ? Times.Once() : Times.Never());
    }

    [Fact]
    public async Task RequestBook_Ebook_IsRejectedAndNothingIsSaved()
    {
        await using var context = CreateContext();
        var book = BookMock.GetLordTheRings();
        book.Id = bookId;
        book.Type = BookType.Eletronic;
        book.MaxRequestsOverride = 1;
        bookServiceMock.Setup(s => s.GetBookWithAllUsersAsync(It.IsAny<Guid>())).ReturnsAsync(book);
        await AddRequestsAsync(context, bookId, 1);

        var service = CreateService(context);

        var exception = await Assert.ThrowsAsync<ShareBookException>(() => service.InsertAsync(bookId, "ebook request"));

        Assert.Contains("download", exception.Message);
        Assert.Equal(1, await context.BookUser.CountAsync(x => x.BookId == bookId));
        Assert.Equal(BookStatus.Available, book.Status);
        bookUsersEmailService.Verify(x => x.SendEmailMaxRequestsAsync(It.IsAny<Book>()), Times.Never);
        bookUsersEmailService.Verify(x => x.SendEmailBookDonorAsync(It.IsAny<BookUser>(), It.IsAny<Book>()), Times.Never);
        bookUsersEmailService.Verify(x => x.SendEmailBookInterestedAsync(It.IsAny<BookUser>(), It.IsAny<Book>()), Times.Never);
    }

    [Fact]
    public async Task CancelDonation_RequiresMessageAndRegistersTheExactText()
    {
        await using var context = CreateContext();
        var book = BookMock.GetLordTheRings();
        book.Id = bookId;
        book.Type = BookType.Eletronic;
        book.Status = BookStatus.Available;
        book.ReleaseDate = new DateOnly(2026, 12, 1);

        bookServiceMock.Setup(s => s.UpdateAsync(It.IsAny<Book>()))
            .ReturnsAsync(new Result<Book>(book));

        var service = CreateService(context);
        await service.CancelAsync(new BookCancelationDTO
        {
            Book = book,
            CanceledBy = "Admin Sharebook",
            Reason = "  O arquivo será substituído por uma nova edição.  "
        });

        Assert.Equal(BookStatus.Canceled, book.Status);
        Assert.Null(book.ReleaseDate);
        Assert.Contains("Livro digital retirado da vitrine por Admin Sharebook", book.AdminNotes);
        Assert.Contains("O arquivo será substituído por uma nova edição.", book.AdminNotes);
        bookUsersEmailService.Verify(x => x.SendEmailBookCanceledToAdminsAndDonorAsync(
            It.Is<BookCancelationDTO>(dto => dto.Reason == "O arquivo será substituído por uma nova edição.")), Times.Once);
    }

    [Fact]
    public async Task ChangeStatus_ReopensTheOtherRequestsAndLeavesAnAuditComment()
    {
        await using var context = CreateContext();
        var book = BookMock.GetLordTheRings();
        book.Id = bookId;
        book.Status = BookStatus.WaitingSend;

        var previousWinner = new BookUser { BookId = bookId, Book = book, UserId = Guid.NewGuid(), User = new User { Name = "Pessoa anterior", Email = "anterior@example.com", AllowSendingEmail = true } };
        previousWinner.UpdateBookUser(DonationStatus.Donated, "Escolha original");
        var otherRequester = new BookUser { BookId = bookId, Book = book, UserId = Guid.NewGuid(), User = new User { Name = "Outra pessoa", Email = "outra@example.com", AllowSendingEmail = true } };
        otherRequester.UpdateBookUser(DonationStatus.Denied, null);

        context.Books.Add(book);
        context.BookUser.AddRange(previousWinner, otherRequester);
        await context.SaveChangesAsync();

        var service = CreateService(context);
        await service.ChangeStatusAsync(bookId, BookStatus.AwaitingDonorDecision, "A pessoa doadora não conseguiu contato.", "Raffa");

        Assert.Equal(BookStatus.AwaitingDonorDecision, book.Status);
        Assert.Equal(DonationStatus.SelectionReopened, previousWinner.Status);
        Assert.Equal(DonationStatus.WaitingAction, otherRequester.Status);
        Assert.Contains("Status alterado por Raffa", book.AdminNotes);
        Assert.Contains("Aguardando envio → Aguardando decisão da pessoa doadora", book.AdminNotes);
        Assert.Contains("não conseguiu contato", book.AdminNotes);
        bookUsersEmailService.Verify(x => x.SendEmailWinnerSelectionReopenedAsync(previousWinner), Times.Once);
    }

    [Fact]
    public async Task ChangeStatus_ReactivatesCanceledEbookWithoutChangingRequestsOrSendingEmail()
    {
        await using var context = CreateContext();
        var book = BookMock.GetLordTheRings();
        book.Id = bookId;
        book.Type = BookType.Eletronic;
        book.Status = BookStatus.Canceled;
        book.EBookPdfPath = "ebooks/existing.pdf";
        book.ApprovedAt = new DateTime(2026, 12, 20, 12, 0, 0, DateTimeKind.Utc);
        book.AdminNotes = "Registro anterior";
        var historicalRequest = new BookUser { BookId = bookId, Book = book, UserId = Guid.NewGuid() };
        historicalRequest.UpdateBookUser(DonationStatus.Denied, "Nota original");
        context.Books.Add(book);
        context.BookUser.Add(historicalRequest);
        await context.SaveChangesAsync();

        await CreateService(context).ChangeStatusAsync(bookId, BookStatus.Available, "  PDF revisado.  ", "Raffa");

        context.ChangeTracker.Clear();
        var persisted = await context.Books.SingleAsync(x => x.Id == bookId);
        Assert.Equal(BookStatus.Available, persisted.Status);
        Assert.Equal("ebooks/existing.pdf", persisted.EBookPdfPath);
        Assert.Equal(new DateTime(2026, 12, 20, 12, 0, 0, DateTimeKind.Utc), persisted.ApprovedAt);
        Assert.StartsWith("Registro anterior\n", persisted.AdminNotes);
        Assert.Contains("Status alterado por Raffa: Cancelado → Disponível. Motivo: PDF revisado.", persisted.AdminNotes);
        var request = await context.BookUser.SingleAsync(x => x.BookId == bookId && x.UserId == historicalRequest.UserId);
        Assert.Equal(DonationStatus.Denied, request.Status);
        Assert.Equal("Nota original", request.Note);
        bookUsersEmailService.VerifyNoOtherCalls();
        bookEmailService.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData(BookType.Printed, BookStatus.Canceled, "ebooks/existing.pdf")]
    [InlineData(BookType.Eletronic, BookStatus.Canceled, null)]
    [InlineData(BookType.Eletronic, BookStatus.WaitingSend, "ebooks/existing.pdf")]
    public async Task ChangeStatus_RefusesReactivationOutsideEligibleEbooks(BookType type, BookStatus status, string? pdfPath)
    {
        await using var context = CreateContext();
        var book = BookMock.GetLordTheRings();
        book.Id = bookId;
        book.Type = type;
        book.Status = status;
        book.EBookPdfPath = pdfPath;
        context.Books.Add(book);
        await context.SaveChangesAsync();

        await Assert.ThrowsAsync<ShareBookException>(() =>
            CreateService(context).ChangeStatusAsync(bookId, BookStatus.Available, "PDF revisado.", "Raffa"));

        Assert.Equal(status, book.Status);
        bookUsersEmailService.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task ChangeStatus_RejectsAnUnsupportedTransition()
    {
        await using var context = CreateContext();
        var book = BookMock.GetLordTheRings();
        book.Id = bookId;
        book.Status = BookStatus.WaitingSend;
        context.Books.Add(book);
        await context.SaveChangesAsync();

        var service = CreateService(context);

        var exception = await Assert.ThrowsAsync<ShareBookException>(() =>
            service.ChangeStatusAsync(bookId, BookStatus.Sent, "Teste de transição não permitida.", "Raffa"));

        Assert.Contains("Aguardando envio", exception.Message);
        bookUsersEmailService.Verify(x => x.SendEmailWinnerSelectionReopenedAsync(It.IsAny<BookUser>()), Times.Never);
    }

    [Fact]
    public async Task ReplaceCommunityWinner_SwapsOnlyTheSelectedExtraWinner()
    {
        await using var context = CreateContext();
        var book = BookMock.GetLordTheRings();
        book.Id = bookId;
        book.Status = BookStatus.Sent;

        var originalWinner = new BookUser { BookId = bookId, Book = book, UserId = Guid.NewGuid() };
        originalWinner.UpdateBookUser(DonationStatus.Donated, "Escolha original");
        var extraWinner = new BookUser { BookId = bookId, Book = book, UserId = Guid.NewGuid() };
        extraWinner.UpdateBookUser(DonationStatus.DonatedExtra, "Entrega coletiva");
        var replacement = new BookUser { BookId = bookId, Book = book, UserId = Guid.NewGuid() };
        replacement.UpdateBookUser(DonationStatus.Denied, string.Empty);

        context.Books.Add(book);
        context.BookUser.AddRange(originalWinner, extraWinner, replacement);
        await context.SaveChangesAsync();

        var service = CreateService(context);
        await service.ReplaceCommunityWinnerAsync(bookId, extraWinner.UserId, replacement.UserId, "Dados de entrega inconsistentes; troca aprovada pela pessoa doadora.");

        Assert.Equal(DonationStatus.Donated, originalWinner.Status);
        Assert.Equal(DonationStatus.Denied, extraWinner.Status);
        Assert.Equal(DonationStatus.DonatedExtra, replacement.Status);
        Assert.Contains("Entrega coletiva: uma pessoa ganhadora foi substituída", book.AdminNotes);
        Assert.Equal(2, book.WinnerCount());
        bookUsersEmailService.Verify(x => x.SendEmailWinnerSelectionReopenedAsync(It.IsAny<BookUser>()), Times.Never);
    }

    [Fact]
    public async Task ReplaceCommunityWinner_RejectsAnAlreadyAttendedReplacement()
    {
        await using var context = CreateContext();
        var book = BookMock.GetLordTheRings();
        book.Id = bookId;
        book.Status = BookStatus.Sent;

        var extraWinner = new BookUser { BookId = bookId, Book = book, UserId = Guid.NewGuid() };
        extraWinner.UpdateBookUser(DonationStatus.DonatedExtra, "Entrega coletiva");
        var alreadyAttended = new BookUser { BookId = bookId, Book = book, UserId = Guid.NewGuid() };
        alreadyAttended.UpdateBookUser(DonationStatus.DonatedExtra, "Entrega coletiva");

        context.Books.Add(book);
        context.BookUser.AddRange(extraWinner, alreadyAttended);
        await context.SaveChangesAsync();

        var service = CreateService(context);
        var exception = await Assert.ThrowsAsync<ShareBookException>(() =>
            service.ReplaceCommunityWinnerAsync(bookId, extraWinner.UserId, alreadyAttended.UserId, "Troca testada."));

        Assert.Contains("não ter sido atendida", exception.Message);
        Assert.Equal(DonationStatus.DonatedExtra, extraWinner.Status);
        Assert.Equal(DonationStatus.DonatedExtra, alreadyAttended.Status);
    }

    private BookUserService CreateService(ApplicationDbContext context)
        => new(context,
            bookServiceMock.Object, bookUsersEmailService.Object, muambatorServiceMock.Object, bookRepositoryMock.Object,
            unitOfWorkMock.Object, bookUserValidator.Object, configurationMock.Object, currentUserAccessorMock.Object);

    private static async Task AddRequestsAsync(ApplicationDbContext context, Guid requestedBookId, int count)
    {
        for (var index = 0; index < count; index++)
        {
            context.BookUser.Add(new BookUser
            {
                BookId = requestedBookId,
                UserId = Guid.NewGuid(),
                Reason = $"Existing request {index}"
            });
        }

        await context.SaveChangesAsync();
    }
}
