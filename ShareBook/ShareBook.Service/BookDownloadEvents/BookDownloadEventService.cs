using Microsoft.EntityFrameworkCore;
using ShareBook.Domain;
using ShareBook.Domain.DTOs;
using ShareBook.Domain.Enums;
using ShareBook.Repository;
using ShareBook.Service.Upload;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace ShareBook.Service.BookDownloadEvents;

public class BookDownloadEventService(
    IBookDownloadEventRepository downloadEventRepository,
    IBookRepository bookRepository,
    IUploadService uploadService,
    TimeProvider timeProvider) : IBookDownloadEventService
{
    private readonly IBookDownloadEventRepository _downloadEventRepository = downloadEventRepository;
    private readonly IBookRepository _bookRepository = bookRepository;
    private readonly IUploadService _uploadService = uploadService;
    private readonly TimeProvider _timeProvider = timeProvider;

    public async Task RecordAsync(Guid bookId, Guid? userId, BookDownloadEventSource source)
    {
        await _downloadEventRepository.InsertAsync(new BookDownloadEvent
        {
            BookId = bookId,
            UserId = userId,
            Source = source,
            DownloadedAtUtc = _timeProvider.GetUtcNow().UtcDateTime
        });
    }

    public Task<int> GetDistinctDownloadedBooksCountAsync(Guid userId)
    {
        return _downloadEventRepository.Get()
            .AsNoTracking()
            .Where(download => download.UserId == userId)
            .Select(download => download.BookId)
            .Distinct()
            .CountAsync();
    }

    public async Task<List<MyDownloadedEbookDTO>> GetDistinctDownloadedEbooksAsync(Guid userId)
    {
        var downloadedBooks = await _downloadEventRepository.Get()
            .AsNoTracking()
            .Where(download => download.UserId == userId)
            .GroupBy(download => download.BookId)
            .Select(downloadsByBook => new
            {
                BookId = downloadsByBook.Key,
                LastDownloadedAtUtc = downloadsByBook.Max(download => download.DownloadedAtUtc)
            })
            .Join(
                _bookRepository.Get().AsNoTracking(),
                download => download.BookId,
                book => book.Id,
                (download, book) => new
                {
                    download.LastDownloadedAtUtc,
                    Book = book
                })
            .Where(result => result.Book.Type == BookType.Eletronic)
            .OrderByDescending(result => result.LastDownloadedAtUtc)
            .Select(result => new MyDownloadedEbookDTO
            {
                Id = result.Book.Id,
                Title = result.Book.Title,
                Author = result.Book.Author,
                Slug = result.Book.Slug,
                ImageSlug = result.Book.ImageSlug,
                ImageVersion = result.Book.ImageVersion
            })
            .ToListAsync();

        return downloadedBooks;
    }

    public async Task<List<HomeShowcaseBookDTO>> GetTopDownloadedEbooksAsync(int days, int limit)
    {
        var take = limit <= 0 ? 15 : limit;
        var downloads = _downloadEventRepository.Get().AsNoTracking();

        if (days > 0)
        {
            var since = _timeProvider.GetUtcNow().UtcDateTime.AddDays(-days);
            downloads = downloads.Where(download => download.DownloadedAtUtc >= since);
        }

        var rankedDownloads = await downloads
            .GroupBy(download => download.BookId)
            .Select(downloadsByBook => new
            {
                BookId = downloadsByBook.Key,
                Count = downloadsByBook.Count(),
                LastDownloadedAtUtc = downloadsByBook.Max(download => download.DownloadedAtUtc)
            })
            .OrderByDescending(download => download.Count)
            .ThenByDescending(download => download.LastDownloadedAtUtc)
            .Take(take)
            .ToListAsync();

        var rankedBookIds = rankedDownloads.Select(download => download.BookId).ToList();
        if (!rankedBookIds.Any())
            return new List<HomeShowcaseBookDTO>();

        var booksById = await _bookRepository.Get()
            .AsNoTracking()
            .Where(book => rankedBookIds.Contains(book.Id)
                        && book.Status == BookStatus.Available
                        && book.Type == BookType.Eletronic)
            .ToDictionaryAsync(book => book.Id);

        return rankedDownloads
            .Where(download => booksById.ContainsKey(download.BookId))
            .Select(download => ToShowcaseBook(booksById[download.BookId], download.Count))
            .ToList();
    }

    private HomeShowcaseBookDTO ToShowcaseBook(Book book, int downloadCount)
    {
        return new HomeShowcaseBookDTO
        {
            Id = book.Id,
            Title = book.Title,
            Author = book.Author,
            Slug = book.Slug,
            ImageUrl = _uploadService.GetImageUrl(book.ImageSlug ?? string.Empty, "Books", book.ImageVersion),
            ThumbnailUrl = _uploadService.GetBookThumbnailUrl(book.ImageSlug ?? string.Empty, book.ImageVersion),
            Type = book.Type.ToString(),
            DownloadCount = downloadCount
        };
    }
}
