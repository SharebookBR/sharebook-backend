using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using ShareBook.Domain;
using ShareBook.Domain.Enums;
using ShareBook.Repository;
using ShareBook.Service;
using ShareBook.Service.Notification;
using ShareBook.Service.Upload;
using System.Text.RegularExpressions;
using Xunit;

namespace ShareBook.Test.Integration.Tests.BookTests;

public class BookRequestEmailTests
{
    [Fact]
    public async Task BothEmailsRankOnlyReadableDigitalBooksBeforeLimitingAndUseDistinctCampaigns()
    {
        await using var baseFactory = new ShareBookWebAppFactory();
        await using var factory = IsolateDatabase(baseFactory);
        await using var scope = factory.Services.CreateAsyncScope();
        var provider = scope.ServiceProvider;
        // Usa o registro real de DI; resolver ambos detecta um ciclo entre serviços.
        Assert.IsType<BookUserEmailService>(provider.GetRequiredService<IBookUsersEmailService>());
        Assert.IsType<BookService>(provider.GetRequiredService<IBookService>());

        var db = provider.GetRequiredService<ApplicationDbContext>();
        var source = PrintedBook();
        var first = DigitalBook("Atlas das marés", "atlas-das-mares", source.Category);
        first.Author = source.Author;
        first.ImageSlug = "atlas.jpg";
        first.ImageVersion = 5;
        first.Synopsis = "<p>O dr. Nuno estuda\n<em>marés</em> e correntes oceânicas.</p><p>Segunda frase fora do card.</p>";
        var dangerous = DigitalBook("Rota <img onerror=\"alert(1)\">", "rota\" onclick=\"estranho", source.Category);
        dangerous.Author = "Autora <b> & Cia";
        dangerous.ImageSlug = "unsafe";
        dangerous.Synopsis = "<script>segredo /></script><p>Os cartógrafos estudam marés e correntes oceânicas para mapear o litoral &lt;b&gt;antigo&lt;/b&gt;.</p>";

        var books = new[]
        {
            source, first, dangerous,
            DigitalBook("Correntes do Atlântico", "correntes", source.Category),
            DigitalBook("Navegação antiga", "navegacao-antiga", source.Category),
            DigitalBook("Atlas das marés", "agendado", source.Category, BookStatus.Scheduled),
            DigitalBook("Atlas das marés", "cancelado", source.Category, BookStatus.Canceled),
            DigitalBook("Atlas das marés", "fisico", source.Category, type: BookType.Printed),
            DigitalBook("Atlas das marés", "sem-pdf", source.Category, pdf: null),
            DigitalBook("Xadrez estratégico", "xadrez", source.Category, synopsis: "Peões disputam diagonais. Torres defendem o rei.")
        };
        foreach (var equivalent in books.Where(book => book.Title == source.Title))
            equivalent.Author = source.Author;
        db.AddRange(books);
        await db.SaveChangesAsync();

        var (service, mail) = CreateService(provider, provider.GetRequiredService<IBookRepository>());
        var recipient = Request(source);

        await service.SendEmailBookInterestedAsync(recipient, source);
        Assert.Equal("Sua solicitação foi registrada", mail.Subject);
        Assert.Contains("17/01/2027", mail.Html);
        Assert.Contains("Se a pessoa doadora adiar a decisão", mail.Html);
        Assert.Contains("https://www.sharebook.com.br/book/requesteds\">Meus Pedidos", mail.Html);
        Assert.Contains("Livros digitais pra ler enquanto você espera", mail.Html);
        Assert.Contains("Tem livro que dá vontade de ficar mais um pouco naquele universo. Buscamos outras histórias com temas parecidos, que você já pode começar a ler.", mail.Html);
        Assert.Equal(3, Regex.Matches(mail.Html, ">Ler agora<").Count);
        Assert.Contains("/livros/atlas-das-mares?utm_source=sharebook&amp;utm_medium=email&amp;utm_campaign=solicitacao_confirmada\"", mail.Html);
        Assert.Contains("width=\"62\"", mail.Html);
        Assert.Contains("O dr. Nuno estuda marés e correntes oceânicas.", System.Net.WebUtility.HtmlDecode(mail.Html));
        Assert.DoesNotContain("Segunda frase", mail.Html);
        Assert.Contains("Rota &lt;img onerror=&quot;alert(1)&quot;&gt;", mail.Html);
        Assert.Contains("Autora &lt;b&gt; &amp; Cia", mail.Html);
        Assert.Contains("&lt;b&gt;antigo&lt;/b&gt;", mail.Html);
        Assert.Contains("/livros/rota%22%20onclick%3D%22estranho?", mail.Html);
        Assert.DoesNotContain("<script", mail.Html);
        Assert.DoesNotContain("segredo", mail.Html);
        Assert.DoesNotContain("src=\"javascript:", mail.Html);
        foreach (var invalid in new[] { "agendado", "cancelado", "fisico", "sem-pdf", "xadrez" })
            Assert.DoesNotContain($"/livros/{invalid}?", mail.Html);
        Assert.True(mail.Html.IndexOf("Ler agora", StringComparison.Ordinal) < mail.Html.IndexOf("Precisa de ajuda?", StringComparison.Ordinal));

        // Um resultado do cache pode ter acabado de sair da vitrine antes do envio.
        first.Status = BookStatus.Canceled;
        await db.SaveChangesAsync();
        await service.SendEmailDonationDeclinedAsync(source, recipient, [recipient, Request(source, allowEmail: false)]);
        Assert.Equal(2, mail.Sends);
        Assert.Contains("Outra pessoa receberá", mail.Subject);
        Assert.Contains("outra pessoa foi escolhida", mail.Html);
        Assert.Contains("Sua solicitação ajuda", mail.Html);
        Assert.Contains("Livros digitais pra você ler agora", mail.Html);
        Assert.Contains("Sabemos que essa não era a notícia que você esperava. Mas não desanime: sempre tem livro novo no Sharebook. E, pra não te indicar qualquer um, nossa busca foi além do título: cruzou temas e sinopses pra encontrar leituras que têm a ver com o livro que você queria.", mail.Html);
        Assert.Contains("utm_source=sharebook&amp;utm_medium=email&amp;utm_campaign=resultado_solicitacao", mail.Html);
        Assert.DoesNotContain("solicitacao_confirmada", mail.Html);
        Assert.DoesNotContain("/livros/atlas-das-mares?", mail.Html);
        Assert.DoesNotContain("Ver vitrine do Sharebook", mail.Html);
        Assert.DoesNotContain("solicitar outros livros disponíveis", mail.Html);
    }

    [Fact]
    public async Task WeakCandidatesDoNotFillExtraCards()
    {
        await using var baseFactory = new ShareBookWebAppFactory();
        await using var factory = IsolateDatabase(baseFactory);
        await using var scope = factory.Services.CreateAsyncScope();
        var provider = scope.ServiceProvider;
        var db = provider.GetRequiredService<ApplicationDbContext>();
        var source = PrintedBook();
        var good = DigitalBook("Navegação no estuário", "estuário", source.Category,
            synopsis: $"Marés e correntes oceânicas orientam cartógrafos. {new string('x', 230)}.");
        var weak = DigitalBook("Xadrez estratégico", "xadrez", source.Category, synopsis: "Peões disputam diagonais. Torres defendem o rei.");
        weak.Author = source.Author;
        db.AddRange(source, weak, good);
        await db.SaveChangesAsync();

        var (service, mail) = CreateService(provider, provider.GetRequiredService<IBookRepository>());
        await service.SendEmailBookInterestedAsync(Request(source, allowEmail: false), source);
        Assert.Equal(0, mail.Sends);
        await service.SendEmailBookInterestedAsync(Request(source), source);
        Assert.Single(Regex.Matches(mail.Html, ">Ler agora<"));
        Assert.Contains("Marés e correntes oceânicas orientam cartógrafos.", System.Net.WebUtility.HtmlDecode(mail.Html));
        Assert.DoesNotContain("/livros/xadrez?", mail.Html);

        good.Status = BookStatus.Canceled;
        await db.SaveChangesAsync();
        await service.SendEmailBookInterestedAsync(Request(source), source);
        AssertNoCards(mail.Html);
    }

    [Fact]
    public async Task SameCategoryAcceptsLooserAffinityThanOtherCategories()
    {
        await using var baseFactory = new ShareBookWebAppFactory();
        await using var factory = IsolateDatabase(baseFactory);
        await using var scope = factory.Services.CreateAsyncScope();
        var provider = scope.ServiceProvider;
        var db = provider.GetRequiredService<ApplicationDbContext>();
        var source = PrintedBook();
        const string loose = "Marés e correntes aparecem num diário de viagem sobre feiras, receitas, jardins, violinos, "
            + "pontes, telescópios, cerâmica, abelhas, relógios, montanhas e bibliotecas.";
        var sameCategory = DigitalBook("Diário de viagem", "mesma-categoria", source.Category, synopsis: loose);
        var otherCategory = DigitalBook("Caderno de passeio", "outra-categoria",
            new() { Id = Guid.NewGuid(), Name = "Culinária" }, synopsis: loose);
        db.AddRange(source, sameCategory, otherCategory);
        await db.SaveChangesAsync();

        var (service, mail) = CreateService(provider, provider.GetRequiredService<IBookRepository>());
        await service.SendEmailBookInterestedAsync(Request(source), source);

        Assert.Contains("/livros/mesma-categoria?", mail.Html);
        Assert.DoesNotContain("/livros/outra-categoria?", mail.Html);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NoRecommendationsOrRankingFailureStillSendsBothTransactionalEmails(bool failure)
    {
        await using var baseFactory = new ShareBookWebAppFactory();
        await using var factory = IsolateDatabase(baseFactory);
        await using var scope = factory.Services.CreateAsyncScope();
        var provider = scope.ServiceProvider;
        var db = provider.GetRequiredService<ApplicationDbContext>();
        var source = PrintedBook();
        source.Title = "<script>{DigitalRecommendationsHtml}</script>";
        db.Add(source);
        await db.SaveChangesAsync();

        var repository = provider.GetRequiredService<IBookRepository>();
        var (service, mail) = CreateService(provider, failure ? new FailingRepository() : repository);
        var recipient = Request(source);

        await service.SendEmailBookInterestedAsync(recipient, source);
        Assert.Equal(1, mail.Sends);
        AssertNoCards(mail.Html);
        Assert.DoesNotContain("<script>", mail.Html);
        Assert.Contains("&lt;script&gt;&#123;DigitalRecommendationsHtml&#125;&lt;/script&gt;", mail.Html);
        Assert.DoesNotContain("Sabemos que", mail.Html);

        await service.SendEmailDonationDeclinedAsync(source, recipient, [recipient]);
        Assert.Equal(2, mail.Sends);
        AssertNoCards(mail.Html);
        Assert.DoesNotContain("<script>", mail.Html);
        var news = mail.Html.IndexOf("outra pessoa foi escolhida", StringComparison.Ordinal);
        var message = mail.Html.IndexOf("Sabemos que essa não era a notícia que você esperava. Mas não desanime: sempre tem livro novo no Sharebook.", StringComparison.Ordinal);
        Assert.True(news >= 0 && message > news);
        Assert.True(message < mail.Html.IndexOf("Sua solicitação ajuda", StringComparison.Ordinal));
        Assert.DoesNotContain("nossa busca foi além", mail.Html);
        Assert.DoesNotContain("Ver vitrine", mail.Html);
        Assert.Contains("https://www.sharebook.com.br/contact-us", mail.Html);
    }

    private static WebApplicationFactory<ShareBook.Api.Program> IsolateDatabase(ShareBookWebAppFactory factory)
    {
        var databaseName = $"BookRequestEmailTests-{Guid.NewGuid()}";
        return factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            services.AddDbContext<ApplicationDbContext>(options => options.UseInMemoryDatabase(databaseName))));
    }

    private static void AssertNoCards(string html)
    {
        Assert.DoesNotContain("Livros digitais pra", html);
        Assert.DoesNotContain("Ler agora", html);
        Assert.DoesNotContain("utm_campaign", html);
        Assert.DoesNotContain("role=\"presentation\"", html);
        Assert.DoesNotContain("{DigitalRecommendationsHtml}", html);
        Assert.DoesNotContain("{ResultWithoutRecommendationsHtml}", html);
    }

    private static (BookUserEmailService Service, RecordingEmail Mail) CreateService(IServiceProvider provider, IBookRepository repository)
    {
        var mail = new RecordingEmail();
        var service = new BookUserEmailService(
            provider.GetRequiredService<IUserService>(), mail, new EmailTemplate(),
            provider.GetRequiredService<IPushNotificationService>(),
            provider.GetRequiredService<IMemoryCache>(), TimeProvider.System, repository,
            new ThumbnailUploadService(), NullLogger<BookUserEmailService>.Instance);
        return (service, mail);
    }

    private static Book PrintedBook() => new()
    {
        Id = Guid.NewGuid(),
        Title = "Atlas das marés",
        Author = "André Navarro",
        Synopsis = "Os cartógrafos estudam marés e correntes oceânicas para mapear o litoral.",
        Category = new() { Id = Guid.NewGuid(), Name = "Navegação" },
        Status = BookStatus.Available,
        Slug = "atlas-impresso",
        ImageSlug = "atlas-impresso.jpg",
        ChooseDate = new DateTime(2027, 1, 17)
    };

    private static Book DigitalBook(string title, string slug, Category category, BookStatus status = BookStatus.Available,
        BookType type = BookType.Eletronic, string? pdf = "book.pdf",
        string synopsis = "Cartógrafos investigam marés e correntes oceânicas no litoral.")
        => new() { Id = Guid.NewGuid(), Title = title, Slug = slug, EBookPdfPath = pdf, Type = type, Status = status,
            Category = category, Synopsis = synopsis, Author = "Outro nome", ImageSlug = "digital.jpg" };

    private static BookUser Request(Book book, bool allowEmail = true)
        => new() { Book = book, User = new() { Name = "Leitora", Email = "leitora@example.invalid", AllowSendingEmail = allowEmail } };

    private sealed class ThumbnailUploadService : IUploadService
    {
        public string? GetBookThumbnailUrl(string imageName, int imageVersion)
            => imageName == "unsafe" ? "javascript:alert(1)" : $"https://images.example.invalid/{imageName}?v={imageVersion}";
        public string? GetBookThumbnailUrl(string imageName) => throw new NotSupportedException();
        public string? GetImageUrl(string imageName, string lastDirectory) => throw new NotSupportedException();
        public string? GetImageUrl(string imageName, string lastDirectory, int imageVersion) => throw new NotSupportedException();
        public Task<string> UploadImageAsync(byte[] imageBytes, string imageName, string lastDirectory) => throw new NotSupportedException();
        public Task<string> UploadPdfAsync(byte[] imageBytes, string imageName, string lastDirectory) => throw new NotSupportedException();
        public Task DeleteFileIfExistsAsync(string fileName, string lastDirectory) => throw new NotSupportedException();
        public Task DeleteReplacedImageAsync(string oldFileName, string newFileName, string lastDirectory) => throw new NotSupportedException();
        public Task<BookThumbnailBackfillResult> BackfillBookThumbnailsAsync(bool overwrite = false, int offset = 0,
            int batchSize = 50, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class RecordingEmail : IEmailService
    {
        public int Sends { get; private set; }
        public string Html { get; private set; } = string.Empty;
        public string Subject { get; private set; } = string.Empty;

        public Task SendToAdminsAsync(string messageText, string subject) => throw new NotSupportedException();
        public Task SendImmediatelyAsync(string emailRecipient, string nameRecipient, string messageText, string subject) => throw new NotSupportedException();
        public Task SendSmtpAsync(string emailRecipient, string nameRecipient, string messageText, string subject, bool copyAdmins) => throw new NotSupportedException();
        public Task TestAsync(string email, string name) => throw new NotSupportedException();
        public Task<IList<string>> ProcessBounceMessagesAsync() => throw new NotSupportedException();
        public Task<IList<MailBounce>> GetBouncesAsync(string email) => throw new NotSupportedException();
        public Task<bool> IsBounceAsync(string email) => throw new NotSupportedException();

        public Task SendAsync(string emailRecipient, string nameRecipient, string messageText, string subject)
            => SendAsync(emailRecipient, nameRecipient, messageText, subject, false, true);

        public Task SendAsync(string emailRecipient, string nameRecipient, string messageText, string subject, bool copyAdmins, bool highPriority)
        {
            Sends++;
            Html = messageText;
            Subject = subject;
            return Task.CompletedTask;
        }
    }

    private sealed class FailingRepository : IBookRepository
    {
        public IQueryable<Book> Get() => throw new InvalidOperationException("Catálogo indisponível");
        public Task<ShareBook.Domain.Common.PagedList<Book>> GetAsync<TKey>(System.Linq.Expressions.Expression<Func<Book, bool>> filter,
            System.Linq.Expressions.Expression<Func<Book, TKey>> order) => throw new NotSupportedException();
        public Task<Book> UpdateAsync(Book entity) => throw new NotSupportedException();
        public Task<IList<string>> GetSlugsStartingWithAsync(string baseSlug) => throw new NotSupportedException();
        public IQueryable<Book> FullTextSearch(string normalizedCriteria, bool includeUnavailable) => throw new NotSupportedException();
    }
}
