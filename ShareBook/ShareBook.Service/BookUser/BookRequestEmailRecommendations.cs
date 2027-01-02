using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using ShareBook.Domain;
using ShareBook.Domain.Enums;
using ShareBook.Repository;
using ShareBook.Service.Upload;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace ShareBook.Service;

internal static class BookRequestEmailRecommendations
{
    private const int MaxCards = 3;
    private const int MaxSentenceLength = 180;
    private const string ResultIntro = "Sabemos que essa não era a notícia que você esperava. Mas não desanime: sempre tem livro novo no Sharebook.";
    private static readonly Regex NonContent = new(@"<(script|style)\b[^>]*>.*?(?:</\1\s*>|\z)|<!--.*?(?:-->|\z)", RegexOptions.IgnoreCase | RegexOptions.Singleline);
    private static readonly Regex BlockTags = new(@"</?(?:p|br|div|li|blockquote|h[1-6])\b[^>]*>", RegexOptions.IgnoreCase);
    private static readonly Regex Tags = new(@"<[^>]*>");
    private static readonly Regex Space = new(@"[^\S\n]+");
    private static readonly Regex SentenceEnding = new(@"[.!?]+[»”""’')\]]*(?=\s|$)");
    private static readonly Regex Abbreviation = new(@"(?:\b(?:sr|sra|srta|dr|dra|prof|profa|etc|ex|pág|vol|ed|n|vs)|\b\p{L})\.$", RegexOptions.IgnoreCase);

    internal static async Task<IReadOnlyList<Book>> FindAsync(Book book, IBookRepository repository, IMemoryCache cache)
    {
        var key = ("request-email-recommendation-ids", book.Id);

        if (!cache.TryGetValue(key, out IReadOnlyList<Guid>? ids) || ids is null)
        {
            var source = await repository.Get().AsNoTracking()
                .Include(candidate => candidate.Category).ThenInclude(category => category.ParentCategory)
                .FirstOrDefaultAsync(candidate => candidate.Id == book.Id);
            if (source is null)
                return [];

            var candidates = await BookRecommendationCatalog.GetCandidatesAsync(repository.Get, cache);
            ids = BookRecommendationRanker.RankForRequestEmail(source, candidates, MaxCards)
                .Select(candidate => candidate.Id)
                .ToArray();
            cache.Set(key, ids, BookRecommendationCatalog.CacheDuration);
        }

        if (ids.Count == 0)
            return [];

        // Recheca o estado atual antes de montar links a partir de IDs cacheados.
        var books = await repository.Get().AsNoTracking()
            .Where(candidate => ids.Contains(candidate.Id) && candidate.Type == BookType.Eletronic
                && candidate.Status == BookStatus.Available)
            .Select(candidate => new Book
            {
                Id = candidate.Id,
                Title = candidate.Title,
                Author = candidate.Author,
                Synopsis = candidate.Synopsis,
                Slug = candidate.Slug,
                EBookPdfPath = candidate.EBookPdfPath,
                ImageSlug = candidate.ImageSlug,
                ImageVersion = candidate.ImageVersion
            })
            .ToDictionaryAsync(candidate => candidate.Id);

        return ids.Where(books.ContainsKey).Select(id => books[id])
            .Where(candidate => !string.IsNullOrWhiteSpace(candidate.Slug) && !string.IsNullOrWhiteSpace(candidate.EBookPdfPath))
            .ToArray();
    }

    internal static string Render(IReadOnlyList<Book> books, bool isResult, IUploadService upload)
    {
        if (books.Count == 0)
            return string.Empty;

        var title = isResult ? "Livros digitais pra você ler agora" : "Livros digitais pra ler enquanto você espera";
        var intro = isResult
            ? ResultIntro + " E, pra não te indicar qualquer um, nossa busca foi além do título: cruzou temas e sinopses pra encontrar leituras que têm a ver com o livro que você queria."
            : "Tem livro que dá vontade de ficar mais um pouco naquele universo. Buscamos outras histórias com temas parecidos, que você já pode começar a ler.";
        var campaign = isResult ? "resultado_solicitacao" : "solicitacao_confirmada";

        var html = new StringBuilder();
        html.Append("<div style=\"margin:25px 0;\"><div class=\"info-title\">").Append(title)
            .Append("</div><p>").Append(intro).Append("</p>");

        foreach (var book in books)
        {
            var link = $"https://www.sharebook.com.br/livros/{Uri.EscapeDataString(book.Slug!)}?utm_source=sharebook&utm_medium=email&utm_campaign={campaign}";
            var thumbnail = string.IsNullOrWhiteSpace(book.ImageSlug) ? null : upload.GetBookThumbnailUrl(book.ImageSlug, book.ImageVersion);
            html.Append("<table role=\"presentation\" width=\"100%\" cellpadding=\"0\" cellspacing=\"0\" style=\"background:#f8f9fa;border:1px solid #e4e8ec;border-radius:8px;margin:0 0 12px;\"><tr>");
            if (Uri.TryCreate(thumbnail, UriKind.Absolute, out var cover) && cover.Scheme is "https" or "http")
            {
                html.Append("<td width=\"62\" valign=\"top\" style=\"padding:12px 0 12px 12px;\">")
                    .Append("<img src=\"").Append(Encode(cover.AbsoluteUri))
                    .Append("\" width=\"62\" alt=\"\" style=\"display:block;width:62px;height:auto;border-radius:4px;\"></td>");
            }

            html.Append("<td valign=\"top\" style=\"padding:12px;overflow-wrap:anywhere;\"><strong>")
                .Append(Encode(book.Title)).Append("</strong><br>").Append(Encode(book.Author));

            var sentence = ShortSentence(book.Synopsis);
            if (sentence != null)
                html.Append("<p style=\"margin:6px 0;\">").Append(Encode(sentence)).Append("</p>");

            html.Append("<div style=\"margin-top:6px;\"><a href=\"").Append(Encode(link))
                .Append("\">Ler agora</a></div></td></tr></table>");
        }

        return html.Append("</div>").ToString();
    }

    internal static string ResultWithoutBooks => $"<div class=\"intro\">{ResultIntro}</div>";

    // Protege texto/atributos e evita que a interpolação sequencial trate metadados como placeholders.
    internal static string Encode(string? text)
        => (WebUtility.HtmlEncode(text) ?? string.Empty).Replace("{", "&#123;").Replace("}", "&#125;");

    internal static string PlainSynopsis(string? synopsis)
    {
        var html = NonContent.Replace(synopsis ?? string.Empty, string.Empty);
        // Quebra de linha de formatação não é fim de frase; marque só blocos da sinopse.
        html = html.Replace("\r", " ").Replace("\n", " ");
        return WebUtility.HtmlDecode(Tags.Replace(BlockTags.Replace(html, "\n"), string.Empty));
    }

    private static string? ShortSentence(string? synopsis)
    {
        foreach (var paragraph in PlainSynopsis(synopsis).Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var text = Space.Replace(paragraph, " ");
            foreach (Match ending in SentenceEnding.Matches(text))
            {
                var end = ending.Index + ending.Length;
                if (end > MaxSentenceLength)
                    break;

                var sentence = text[..end];
                // Abreviações não encerram frases; reticências podem sinalizar texto já truncado.
                if (ending.Value.StartsWith("...", StringComparison.Ordinal))
                    break;
                if (!Abbreviation.IsMatch(sentence) && sentence.Count(char.IsLetter) >= 15)
                    return sentence;
            }
        }

        return null;
    }
}
