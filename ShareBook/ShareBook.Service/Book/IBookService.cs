using ShareBook.Domain;
using ShareBook.Domain.Common;
using ShareBook.Domain.DTOs;
using ShareBook.Domain.Enums;
using ShareBook.Service.Generic;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace ShareBook.Service;

public interface IBookService : IBaseService<Book>
{
    Task ApproveAsync(Guid bookId, DateTime? chooseDate, DateOnly? releaseDate = null);

    /// <summary>Reprova uma doação que ainda está aguardando avaliação administrativa.</summary>
    Task RejectPendingDonationAsync(Guid bookId, string reason, string rejectedBy);

    /// <summary>Promove livros Scheduled com ReleaseDate &lt;= hoje (São Paulo) para Available.</summary>
    Task<IList<Book>> ReleaseDueScheduledBooksAsync();

    Task MarkAsDeliveredAsync(Guid bookId);

    Task ReceivedAsync(Guid bookId, Guid winnerUserId);
    Task UpdateBookStatusAsync(Guid bookId, BookStatus bookStatus);

    IList<dynamic> FreightOptions();

    Task<IList<Book>> Random15BooksAsync();

    Task<IList<Book>> GetNewest15EBooksAsync();

    Task<PagedList<Book>> RecentEBooksAsync(int page, int itemsPerPage, int days = 7);

    Task<int> GetAvailableEBooksCountAsync();

    Task<int> GetRecentEBooksCountAsync(int days = 7);

    Task<IList<SitemapBookDTO>> GetSitemapBooksAsync();

    Task<AdminBooksResultDTO> GetAdminBooksAsync(
        int page,
        int itemsPerPage,
        string? search = null,
        string? status = null,
        string? bucket = null,
        string? type = null,
        Guid? bookId = null);

    Task<PagedList<Book>> FullSearchAsync(string criteria, int page, int itemsPerPage, bool isAdmin = false);

    Task<CategoryBooksResultDTO> ByCategoryIdAsync(Guid categoryId, int page, int items);

    Task<CategoryBooksResultDTO> ByCategoryTreeIdAsync(Guid categoryId, int page, int items);

    Task<IList<Book>> GetAllAsync(int page, int items);

    Task<Book?> BySlugAsync(string slug);

    Task<bool> IsFirstBookForUserAsync(Guid userId);

    /// <summary>Troca os slugs de dois livros sem alterar nenhum outro dado da doação.</summary>
    Task SwapSlugsAsync(Guid firstBookId, Guid secondBookId, string? firstSlug = null, string? secondSlug = null);

    Task<IList<Book>> GetRecommendationsAsync(Guid bookId, int limit = 6);

    Task<bool> UserRequestedBookAsync(Guid bookId);

    Task<IList<Book>> GetUserDonationsAsync(Guid userId);
    Task<UserDonationsResultDTO> GetUserDonationsAsync(
        Guid userId,
        int page,
        int itemsPerPage,
        string? search = null,
        string? bucket = null);

    Task<IList<Book>> GetBooksChooseDateIsTodayAsync();

    Task<IList<Book>> GetBooksChooseDateIsLateAsync();

    Task<IList<Book>> GetBooksChooseDateIsTodayOrLateAsync();

    Task AddAdminNotesAsync(Guid bookId, string adminNotes);

    Task<Book?> GetBookWithAllUsersAsync(Guid bookId);

    Task RenewChooseDateAsync(Guid bookId);
    Task<BookStatsDTO> GetStatsAsync();
    Task ReportCopyrightAsync(string slug);
    Task IncrementDownloadCountAsync(Guid bookId);
}
