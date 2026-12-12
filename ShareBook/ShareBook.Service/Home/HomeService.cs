using Microsoft.EntityFrameworkCore;
using ShareBook.Domain;
using ShareBook.Domain.DTOs;
using ShareBook.Domain.Enums;
using ShareBook.Repository;
using ShareBook.Service.BookDownloadEvents;
using ShareBook.Service.Upload;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;

namespace ShareBook.Service.Home;

public class HomeService(
    IBookRepository bookRepository,
    ICategoryRepository categoryRepository,
    IUploadService uploadService,
    IBookDownloadEventRepository downloadEventRepository,
    IBookDownloadEventService bookDownloadEventService,
    IHomeShowcasePlanRepository homeShowcasePlanRepository) : IHomeService
{
    private const int FeaturedPrintedBooks = 15;
    private const int ShowcaseCategories = 3;
    private const int BooksPerCategory = 10;
    private const int TopDownloadedBooks = 15;
    private const int WeeklySurpriseMinimumBooks = 10;

    private readonly IBookRepository _bookRepository = bookRepository;
    private readonly ICategoryRepository _categoryRepository = categoryRepository;
    private readonly IUploadService _uploadService = uploadService;
    private readonly IBookDownloadEventRepository _downloadEventRepository = downloadEventRepository;
    private readonly IBookDownloadEventService _bookDownloadEventService = bookDownloadEventService;
    private readonly IHomeShowcasePlanRepository _homeShowcasePlanRepository = homeShowcasePlanRepository;

    public async Task<List<HomeShowcaseBookDTO>> GetFeaturedPrintedBooksAsync()
    {
        var books = await _bookRepository.Get()
            .Where(b => b.Status == BookStatus.Available
                     && b.Type == BookType.Printed)
            .OrderByDescending(b => b.CreationDate)
            .Take(FeaturedPrintedBooks)
            .ToListAsync();

        // Prévias (Scheduled) vêm depois dos disponíveis, da liberação mais próxima para a mais distante.
        var upcoming = await _bookRepository.Get()
            .Where(b => b.Status == BookStatus.Scheduled && b.Type == BookType.Printed)
            .OrderBy(b => b.ReleaseDate)
            .ThenBy(b => b.CreationDate)
            .ToListAsync();

        books.AddRange(upcoming);
        return books.Select(ToShowcaseBook).ToList();
    }

    public async Task<List<HomeShowcaseBookDTO>> GetTopDownloadedEbooksAsync(int days)
    {
        return await _bookDownloadEventService.GetTopDownloadedEbooksAsync(days, TopDownloadedBooks);
    }

    public async Task<List<HomeShowcaseCategoryDTO>> GetCategoriesShowcaseAsync()
    {
        // root categories com ebooks diretos
        var directRootIds = _bookRepository.Get()
            .Where(b => (b.Status == BookStatus.Available || b.Status == BookStatus.Scheduled)
                     && b.Type == BookType.Eletronic
                     && b.Category.ParentCategoryId == null)
            .Select(b => b.CategoryId);

        // root categories com ebooks em subcategorias
        var subRootIds = _bookRepository.Get()
            .Where(b => (b.Status == BookStatus.Available || b.Status == BookStatus.Scheduled)
                     && b.Type == BookType.Eletronic
                     && b.Category.ParentCategoryId != null)
            .Select(b => b.Category.ParentCategoryId!.Value);

        var categoryIds = await directRootIds.Union(subRootIds)
            .Distinct()
            .OrderBy(x => EF.Functions.Random())
            .Take(ShowcaseCategories)
            .ToListAsync();

        if (!categoryIds.Any())
            return new List<HomeShowcaseCategoryDTO>();

        var categoryNames = await _categoryRepository.Get()
            .Where(c => categoryIds.Contains(c.Id))
            .ToDictionaryAsync(c => c.Id, c => c.Name);

        var result = new List<HomeShowcaseCategoryDTO>();

        foreach (var categoryId in categoryIds)
        {
            if (!categoryNames.TryGetValue(categoryId, out var name))
                continue;

            // inclui ebooks diretamente na categoria raiz E em suas subcategorias
            var books = await _bookRepository.Get()
                .Where(b => (b.CategoryId == categoryId || b.Category.ParentCategoryId == categoryId)
                         && (b.Status == BookStatus.Available || b.Status == BookStatus.Scheduled)
                         && b.Type == BookType.Eletronic)
                .OrderBy(b => EF.Functions.Random())
                .Take(BooksPerCategory)
                .ToListAsync();

            result.Add(new HomeShowcaseCategoryDTO
            {
                Id = categoryId,
                Name = name,
                Books = books.Select(ToShowcaseBook).ToList()
            });
        }

        return result;
    }

    public async Task<HomeShowcaseCategoryDTO?> GetWeeklySurpriseCategoryAsync()
    {
        var weekStart = GetWeekStart(DateTime.UtcNow);
        var plannedCategory = await _homeShowcasePlanRepository.Get()
            .Where(plan => plan.WeekStart == weekStart)
            .Select(plan => new
            {
                plan.CategoryId,
                plan.Category.Name,
                ParentName = plan.Category.ParentCategory!.Name
            })
            .SingleOrDefaultAsync();

        if (plannedCategory is not null)
        {
            var plannedBooks = await GetElectronicBooksForCategoryAsync(plannedCategory.CategoryId);
            if (plannedBooks.Count > 0)
            {
                return new HomeShowcaseCategoryDTO
                {
                    Id = plannedCategory.CategoryId,
                    Name = plannedCategory.Name,
                    ParentName = plannedCategory.ParentName,
                    Books = plannedBooks.Select(ToShowcaseBook).ToList()
                };
            }
        }

        var recentDownloadCounts = _downloadEventRepository.Get()
            .Where(download => download.DownloadedAtUtc >= DateTime.UtcNow.AddDays(-30))
            .GroupBy(download => download.BookId)
            .Select(group => new { BookId = group.Key, Count = group.Count() });

        var eligibleCategories = await _bookRepository.Get()
            .Where(book => (book.Status == BookStatus.Available || book.Status == BookStatus.Scheduled)
                && book.Type == BookType.Eletronic
                && book.Category.ParentCategoryId != null
                && book.Category.Name != "Bruxas & Magia"
                && book.Category.Name != "Geral")
            .GroupJoin(
                recentDownloadCounts,
                book => book.Id,
                download => download.BookId,
                (book, downloads) => new { Book = book, RecentDownloads = downloads.Select(download => download.Count).FirstOrDefault() })
            .GroupBy(book => new
            {
                book.Book.CategoryId,
                book.Book.Category.Name,
                ParentName = book.Book.Category.ParentCategory!.Name
            })
            .Where(group => group.Count() >= WeeklySurpriseMinimumBooks
                && group.Sum(book => book.RecentDownloads) > 0)
            .Select(group => new
            {
                Id = group.Key.CategoryId,
                group.Key.Name,
                group.Key.ParentName
            })
            .OrderBy(category => category.Id)
            .ToListAsync();

        if (eligibleCategories.Count == 0)
            return null;

        var now = DateTime.UtcNow;
        var weeklyIndex = (ISOWeek.GetYear(now) * 53 + ISOWeek.GetWeekOfYear(now)) % eligibleCategories.Count;
        var category = eligibleCategories[weeklyIndex];

        var books = await GetElectronicBooksForCategoryAsync(category.Id);

        return new HomeShowcaseCategoryDTO
        {
            Id = category.Id,
            Name = category.Name,
            ParentName = category.ParentName,
            Books = books.Select(ToShowcaseBook).ToList()
        };
    }

    private Task<List<Book>> GetElectronicBooksForCategoryAsync(Guid categoryId)
    {
        return _bookRepository.Get()
            .Where(book => book.CategoryId == categoryId
                && (book.Status == BookStatus.Available || book.Status == BookStatus.Scheduled)
                && book.Type == BookType.Eletronic)
            .OrderBy(book => book.Title)
            .ThenBy(book => book.Id)
            .Take(BooksPerCategory)
            .ToListAsync();
    }

    private static DateOnly GetWeekStart(DateTime utcNow)
    {
        var daysSinceMonday = ((int)utcNow.DayOfWeek + 6) % 7;
        return DateOnly.FromDateTime(utcNow.Date.AddDays(-daysSinceMonday));
    }

    private HomeShowcaseBookDTO ToShowcaseBook(Book book)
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
            ReleaseDate = book.ReleaseDate,
            DownloadCount = book.DownloadCount
        };
    }
}
