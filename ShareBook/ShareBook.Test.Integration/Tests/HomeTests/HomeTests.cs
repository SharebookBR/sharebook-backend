using Newtonsoft.Json;
using ShareBook.Domain;
using ShareBook.Domain.DTOs;
using ShareBook.Domain.Enums;
using System.Net;

namespace ShareBook.Test.Integration.Tests.HomeTests;

[Collection(nameof(ShareBookTestsFixture))]
public class HomeTests(ShareBookTestsFixture fixture)
{
    private readonly ShareBookTestsFixture _fixture = fixture;

    [Fact]
    public async Task FeaturedPrintedBooks_ReturnsNewestAvailableBooksBeforeUpcomingBooks()
    {
        var response = await _fixture.ShareBookApiClient.GetAsync("api/home/featured-printed-books");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var responseAsString = await response.Content.ReadAsStringAsync();
        var books = JsonConvert.DeserializeObject<IList<HomeShowcaseBookDTO>>(responseAsString);

        books.Should().NotBeNull();
        books!.Should().OnlyContain(book =>
            book.Type == BookType.Printed.ToString()
            && !string.IsNullOrWhiteSpace(book.Title)
            && !string.IsNullOrWhiteSpace(book.Slug)
            && !string.IsNullOrWhiteSpace(book.ImageUrl)
            && !string.IsNullOrWhiteSpace(book.ThumbnailUrl)
            && book.ImageUrl.EndsWith("?v=1")
            && book.ThumbnailUrl.EndsWith("?v=1"));

        var expectedAvailableSlugs = _fixture.ApplicationDbContext.Books
            .Where(b => b.Status == BookStatus.Available && b.Type == BookType.Printed)
            .OrderByDescending(b => b.CreationDate)
            .Take(15)
            .Select(b => b.Slug);

        var expectedUpcomingSlugs = _fixture.ApplicationDbContext.Books
            .Where(b => b.Status == BookStatus.Scheduled && b.Type == BookType.Printed)
            .OrderBy(b => b.ReleaseDate)
            .ThenBy(b => b.CreationDate)
            .Select(b => b.Slug);

        var expectedSlugs = expectedAvailableSlugs.Concat(expectedUpcomingSlugs).ToList();

        books.Count.Should().Be(expectedSlugs.Count);
        books.Select(book => book.Slug).Should().Equal(expectedSlugs);
    }

    [Fact]
    public async Task TopDownloadedEbooks_ReturnsWindowSpecificCounts()
    {
        var ebooks = _fixture.ApplicationDbContext.Books
            .Where(b => b.Status == BookStatus.Available && b.Type == BookType.Eletronic)
            .Take(2)
            .ToList();

        ebooks.Count.Should().BeGreaterThanOrEqualTo(2);
        _fixture.ApplicationDbContext.BookDownloadEvents.AddRange(
            new BookDownloadEvent { BookId = ebooks[0].Id, DownloadedAtUtc = DateTime.UtcNow.AddDays(-1), Source = BookDownloadEventSource.Live },
            new BookDownloadEvent { BookId = ebooks[0].Id, DownloadedAtUtc = DateTime.UtcNow.AddDays(-1), Source = BookDownloadEventSource.Live },
            new BookDownloadEvent { BookId = ebooks[1].Id, DownloadedAtUtc = DateTime.UtcNow.AddDays(-40), Source = BookDownloadEventSource.Live });
        await _fixture.ApplicationDbContext.SaveChangesAsync();

        var response = await _fixture.ShareBookApiClient.GetAsync("api/home/top-downloaded-ebooks?days=15");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var responseAsString = await response.Content.ReadAsStringAsync();
        var books = JsonConvert.DeserializeObject<IList<HomeShowcaseBookDTO>>(responseAsString);

        books.Should().NotBeNull();
        books!.First().Slug.Should().Be(ebooks[0].Slug);
        books.First().DownloadCount.Should().Be(2);
        books.Should().NotContain(book => book.Slug == ebooks[1].Slug);

        var allTimeResponse = await _fixture.ShareBookApiClient.GetAsync("api/home/top-downloaded-ebooks?days=0");
        var allTimeBooks = JsonConvert.DeserializeObject<IList<HomeShowcaseBookDTO>>(
            await allTimeResponse.Content.ReadAsStringAsync());

        allTimeResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        allTimeBooks.Should().Contain(book => book.Slug == ebooks[1].Slug && book.DownloadCount == 1);
    }

    [Fact]
    public async Task WeeklySurpriseCategory_ReturnsAnEligibleSubcategoryWhenAvailable()
    {
        var response = await _fixture.ShareBookApiClient.GetAsync("api/home/weekly-surprise-category");

        response.StatusCode.Should().BeOneOf(HttpStatusCode.OK, HttpStatusCode.NoContent);

        if (response.StatusCode == HttpStatusCode.NoContent)
            return;

        var surprise = JsonConvert.DeserializeObject<HomeShowcaseCategoryDTO>(
            await response.Content.ReadAsStringAsync());

        if (surprise is null)
            return;

        surprise.ParentName.Should().NotBeNullOrWhiteSpace();
        surprise.Name.Should().NotBe("Bruxas & Magia");
        surprise.Name.Should().NotBe("Geral");
        surprise.Books.Should().HaveCountLessThanOrEqualTo(10);
        surprise.Books.Should().OnlyContain(book => book.Type == BookType.Eletronic.ToString());
    }

    [Fact]
    public async Task WeeklySurpriseCategory_UsesTheEditorialPlanForTheCurrentWeekWhenItHasBooks()
    {
        var suffix = Guid.NewGuid().ToString("N");
        var parentCategory = new Category
        {
            Name = $"Editorial plan parent {suffix}",
            CreationDate = DateTime.UtcNow
        };
        var plannedCategory = new Category
        {
            Name = $"Editorial plan category {suffix}",
            ParentCategory = parentCategory,
            CreationDate = DateTime.UtcNow
        };
        var plannedBook = new Book
        {
            Title = "Livro da temporada editorial",
            Author = "Sharebook",
            Slug = $"livro-temporada-{suffix}",
            ImageSlug = "livro-temporada.jpg",
            Status = BookStatus.Available,
            Type = BookType.Eletronic,
            Category = plannedCategory,
            CreationDate = DateTime.UtcNow
        };
        _fixture.ApplicationDbContext.Books.Add(plannedBook);
        await _fixture.ApplicationDbContext.SaveChangesAsync();

        var today = DateTime.UtcNow.Date;
        var daysSinceMonday = ((int)today.DayOfWeek + 6) % 7;
        var weekStart = DateOnly.FromDateTime(today.AddDays(-daysSinceMonday));

        var existingPlans = _fixture.ApplicationDbContext.HomeShowcasePlans
            .Where(plan => plan.WeekStart == weekStart)
            .ToList();
        _fixture.ApplicationDbContext.HomeShowcasePlans.RemoveRange(existingPlans);
        _fixture.ApplicationDbContext.HomeShowcasePlans.Add(new HomeShowcasePlan
        {
            WeekStart = weekStart,
            CategoryId = plannedCategory.Id,
            CreationDate = DateTime.UtcNow
        });
        await _fixture.ApplicationDbContext.SaveChangesAsync();

        var response = await _fixture.ShareBookApiClient.GetAsync("api/home/weekly-surprise-category");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var surprise = JsonConvert.DeserializeObject<HomeShowcaseCategoryDTO>(
            await response.Content.ReadAsStringAsync());

        surprise.Should().NotBeNull();
        surprise!.Id.Should().Be(plannedCategory.Id);
        surprise.Books.Should().NotBeEmpty();
        surprise.Books.Should().OnlyContain(book => book.Type == BookType.Eletronic.ToString());
    }

    [Fact]
    public async Task BookCover_HasTemporaryBrowserCache()
    {
        var response = await _fixture.ShareBookApiClient.GetAsync(
            "Images/Books/a-cabana.jpg",
            HttpCompletionOption.ResponseHeadersRead);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Headers.CacheControl.Should().NotBeNull();
        response.Headers.CacheControl!.Public.Should().BeTrue();
        response.Headers.CacheControl.MaxAge.Should().Be(TimeSpan.FromDays(1));
    }
}
