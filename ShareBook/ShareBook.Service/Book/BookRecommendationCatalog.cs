using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using ShareBook.Domain;
using ShareBook.Domain.Enums;

namespace ShareBook.Service;

internal static class BookRecommendationCatalog
{
    private const string RecommendationCandidatesCacheKey = "book-recommendation-candidates";
    internal static readonly TimeSpan CacheDuration = TimeSpan.FromMinutes(10);
    private static readonly SemaphoreSlim RecommendationCandidatesLock = new(1, 1);

    internal static async Task<IReadOnlyList<Book>> GetCandidatesAsync(Func<IQueryable<Book>> getBooks, IMemoryCache? cache)
    {
        if (cache == null)
            return await LoadCandidatesAsync(getBooks);

        if (cache.TryGetValue(RecommendationCandidatesCacheKey, out IReadOnlyList<Book>? cached) && cached != null)
            return cached;

        // Uma única carga por vez: sob rajada, as requisições esperam a primeira em vez de
        // cada uma carregar o catálogo inteiro (era exatamente o que saturava o pool).
        await RecommendationCandidatesLock.WaitAsync();
        try
        {
            if (cache.TryGetValue(RecommendationCandidatesCacheKey, out cached) && cached != null)
                return cached;

            var candidates = await LoadCandidatesAsync(getBooks);
            cache.Set(RecommendationCandidatesCacheKey, candidates, CacheDuration);
            return candidates;
        }
        finally
        {
            RecommendationCandidatesLock.Release();
        }
    }

    // Projeção enxuta para ranquear sem materializar o livro inteiro (e o doador).
    // A PDP também descobre livros em pré-lançamento:
    // a PDP permite registrar interesse antes da liberação.
    private static async Task<IReadOnlyList<Book>> LoadCandidatesAsync(Func<IQueryable<Book>> getBooks)
        => await getBooks()
            .AsNoTracking()
            .Where(book => book.Status == BookStatus.Available || book.Status == BookStatus.Scheduled)
            .Select(book => new Book
            {
                Id = book.Id,
                Title = book.Title,
                Author = book.Author,
                Synopsis = book.Synopsis,
                Type = book.Type,
                Status = book.Status,
                Slug = book.Slug,
                EBookPdfPath = book.EBookPdfPath,
                CreationDate = book.CreationDate,
                CategoryId = book.CategoryId,
                Category = new Category
                {
                    Id = book.Category.Id,
                    Name = book.Category.Name,
                    ParentCategoryId = book.Category.ParentCategoryId,
                    ParentCategory = book.Category.ParentCategory == null
                        ? null
                        : new Category
                        {
                            Id = book.Category.ParentCategory.Id,
                            Name = book.Category.ParentCategory.Name,
                        },
                },
            })
            .ToListAsync();
}
