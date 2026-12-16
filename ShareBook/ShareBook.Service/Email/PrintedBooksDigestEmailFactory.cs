using Microsoft.Extensions.Configuration;
using ShareBook.Domain;
using ShareBook.Service.Upload;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Text;
using System.Threading.Tasks;

namespace ShareBook.Service;

public class PrintedBooksDigestEmailFactory(
    IEmailTemplate emailTemplate,
    IUploadService uploadService,
    IUserService userService,
    IConfiguration configuration) : IPrintedBooksDigestEmailFactory
{
    private const int MaxBooksPerDigest = 5;

    private readonly IEmailTemplate _emailTemplate = emailTemplate;
    private readonly IUploadService _uploadService = uploadService;
    private readonly IUserService _userService = userService;
    private readonly IConfiguration _configuration = configuration;

    public async Task<PrintedBooksDigestEmail> CreateAsync(User user, IReadOnlyCollection<Book> books)
    {
        if (books.Count == 0)
            throw new ArgumentException("O digest precisa de pelo menos um livro.", nameof(books));

        var frontendUrl = _configuration["ServerSettings:FrontendUrl"]!.TrimEnd('/');
        var selectedBooks = books
            .OrderByDescending(book => book.ApprovedAt ?? DateTime.MinValue)
            .ThenBy(book => book.Title)
            .Take(MaxBooksPerDigest)
            .ToList();
        var additionalBooksCount = books.Count - selectedBooks.Count;
        var bookCountMessage = selectedBooks.Count == 1
            ? "Um livro físico novo chegou à vitrine nas categorias que você acompanha."
            : $"Chegaram {selectedBooks.Count} livros físicos nas categorias que você acompanha.";
        var additionalBooksMessage = additionalBooksCount > 0
            ? $@"<p style=""font-size:15px;line-height:1.55;color:#666;margin:22px 0 0;"">Além destes, chegou mais {additionalBooksCount} {FormatBookNoun(additionalBooksCount)} para você descobrir. <a href=""{WebUtility.HtmlEncode(frontendUrl)}"" target=""_blank"" style=""color:#009FC7;font-weight:bold;text-decoration:none;"">Ver todos na vitrine.</a></p>"
            : string.Empty;
        var unsubscribeToken = _userService.GenerateUnsubscribeToken(user.Id);
        var unsubscribeUrl = $"{frontendUrl}/descadastrar?userId={user.Id}&token={unsubscribeToken}";

        var vm = new
        {
            Name = user.FirstName,
            BookCountMessage = bookCountMessage,
            BookListHtml = BuildBookListHtml(selectedBooks, frontendUrl),
            AdditionalBooksMessage = additionalBooksMessage,
            FrontendUrl = frontendUrl,
            UnsubscribeUrl = unsubscribeUrl
        };
        var bodyHtml = await _emailTemplate.GenerateHtmlFromTemplateAsync("PrintedBooksDigestTemplate", vm);
        var subject = selectedBooks.Count == 1
            ? $"{selectedBooks[0].Title} chegou à vitrine"
            : $"{selectedBooks.Count} livros novos chegaram à vitrine";

        return new PrintedBooksDigestEmail(subject, bodyHtml, selectedBooks.Count, additionalBooksCount);
    }

    private static string FormatBookNoun(int count)
        => count == 1 ? "livro físico" : "livros físicos";

    private string BuildBookListHtml(IReadOnlyList<Book> books, string frontendUrl)
    {
        var sb = new StringBuilder();
        foreach (var book in books)
        {
            var bookUrl = $"{frontendUrl}/livros/{Uri.EscapeDataString(book.Slug ?? string.Empty)}";
            var encodedBookUrl = WebUtility.HtmlEncode(bookUrl);
            var title = WebUtility.HtmlEncode(book.Title);
            var author = WebUtility.HtmlEncode(book.Author);
            var coverUrl = _uploadService.GetImageUrl(book.ImageSlug ?? string.Empty, "Books", book.ImageVersion);
            var coverAlt = WebUtility.HtmlEncode($"Capa de {book.Title}");
            var encodedCoverUrl = WebUtility.HtmlEncode(coverUrl);
            var coverHtml = string.IsNullOrWhiteSpace(coverUrl)
                ? string.Empty
                : $@"<td width=""84"" style=""width:84px;padding:0 16px 0 0;vertical-align:top;""><a href=""{encodedBookUrl}"" target=""_blank"" style=""text-decoration:none;""><img src=""{encodedCoverUrl}"" alt=""{coverAlt}"" width=""68"" style=""display:block;width:68px;height:auto;border:0;border-radius:4px;box-shadow:0 4px 10px rgba(0,0,0,0.16);"" /></a></td>";

            sb.Append($@"<table role=""presentation"" width=""100%"" cellpadding=""0"" cellspacing=""0"" border=""0"" style=""width:100%;margin:0 0 16px;background-color:#f7f9fa;border:1px solid #e2e8eb;border-radius:8px;""><tr><td style=""padding:14px;""><table role=""presentation"" width=""100%"" cellpadding=""0"" cellspacing=""0"" border=""0""><tr>{coverHtml}<td style=""vertical-align:top;""><a href=""{encodedBookUrl}"" target=""_blank"" style=""color:#1f2933;font-size:17px;line-height:1.3;font-weight:bold;text-decoration:none;"">{title}</a><div style=""font-size:14px;line-height:1.45;color:#68737d;margin-top:3px;"">{author}</div><div style=""margin-top:12px;""><a href=""{encodedBookUrl}"" target=""_blank"" style=""display:inline-block;background-color:#009FC7;color:#ffffff;font-size:14px;line-height:1;font-weight:bold;text-decoration:none;padding:10px 13px;border-radius:4px;"">Tenho interesse</a></div></td></tr></table></td></tr></table>");
        }

        return sb.ToString();
    }
}
