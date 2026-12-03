using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using ShareBook.Domain;
using ShareBook.Domain.Enums;
using ShareBook.Domain.Exceptions;
using ShareBook.Repository;
using ShareBook.Service;
using ShareBook.Service.AwsSqs;
using ShareBook.Service.AwsSqs.Dto;
using ShareBook.Service.Upload;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Text;
using System.Threading.Tasks;

namespace Sharebook.Jobs;

public class NewEbookWeeklyDigest : GenericJob, IJob
{
    private const int MaxEbooksPerDigest = 5;
    private readonly MailSenderLowPriorityQueue _mailSenderLowPriorityQueue;
    private readonly IBookRepository _bookRepository;
    private readonly IUserService _userService;
    private readonly IConfiguration _configuration;
    private readonly IEmailTemplate _emailTemplate;
    private readonly IUploadService _uploadService;

    public NewEbookWeeklyDigest(
        IJobHistoryRepository jobHistoryRepo,
        MailSenderLowPriorityQueue mailSenderLowPriorityQueue,
        IBookRepository bookRepository,
        IUserService userService,
        IConfiguration configuration,
        IEmailTemplate emailTemplate,
        IUploadService uploadService,
        ILoggerFactory loggerFactory,
        TimeProvider timeProvider) : base(jobHistoryRepo, loggerFactory, timeProvider)
    {
        JobName = "NewEbookWeeklyDigest";
        Description = @"Digest semanal de ebooks aprovados nos ultimos 7 dias. Envia UM unico email
                        por usuario interessado nas categorias dos ebooks novos.";
        Interval = Interval.Weekly;
        Active = true;
        BestDayOfWeek = DayOfWeek.Monday;
        BestTimeToExecute = new TimeSpan(9, 0, 0);

        _mailSenderLowPriorityQueue = mailSenderLowPriorityQueue;
        _bookRepository = bookRepository;
        _userService = userService;
        _configuration = configuration;
        _emailTemplate = emailTemplate;
        _uploadService = uploadService;
    }

    public override async Task<JobHistory> WorkAsync()
    {
        var awsSqsEnabled = bool.Parse(_configuration["AwsSqsSettings:IsActive"]!);
        if (!awsSqsEnabled) throw new AwsSqsDisabledException("Servico aws sqs esta desabilitado no appsettings.");

        var since = DateTime.Today.AddDays(-7);
        Logger.LogInformation("{Job} iniciando. Buscando ebooks aprovados desde {Since:yyyy-MM-dd}.", JobName, since);

        var newEbooks = await _bookRepository.Get()
            .Include(b => b.Category)
            .Where(b => b.Type == BookType.Eletronic
                     && b.Status == BookStatus.Available
                     && b.ApprovedAt >= since)
            .ToListAsync();

        Logger.LogInformation("{Job} encontrou {Count} ebook(s) aprovado(s) nos ultimos 7 dias.", JobName, newEbooks.Count);

        if (!newEbooks.Any())
        {
            return new JobHistory()
            {
                JobName = JobName,
                IsSuccess = true,
                Details = "Nenhum ebook aprovado nos ultimos 7 dias. Nao fiz nada."
            };
        }

        // "Em breve" complementa o digest de novidades disponíveis; não é motivo para disparar
        // uma newsletter sem títulos que a pessoa já possa ler.
        var upcomingEbooks = await _bookRepository.Get()
            .Include(b => b.Category)
            .Where(b => b.Type == BookType.Eletronic
                     && b.Status == BookStatus.Scheduled
                     && b.ReleaseDate.HasValue
                     && b.ReleaseDate.Value >= DateOnly.FromDateTime(DateTime.Today))
            .OrderBy(b => b.ReleaseDate)
            .ThenBy(b => b.Title)
            .Take(2)
            .ToListAsync();

        var userEbooks = new Dictionary<Guid, (User User, List<Book> Ebooks, List<Book> UpcomingEbooks)>();
        var usersByCategory = new Dictionary<Guid, IList<User>>();
        var categoryAudienceCount = new Dictionary<Guid, int>();

        var distinctCategoryIds = newEbooks
            .Concat(upcomingEbooks)
            .Select(e => e.CategoryId)
            .Distinct()
            .ToList();

        foreach (var categoryId in distinctCategoryIds)
        {
            var interestedUsers = await _userService.GetByBookCategoryAffinityAsync(categoryId);
            usersByCategory[categoryId] = interestedUsers;
            categoryAudienceCount[categoryId] = interestedUsers.Count;
        }

        var ebooksWithoutAudience = 0;
        var totalAudienceLinks = 0;

        foreach (var ebook in newEbooks)
        {
            usersByCategory.TryGetValue(ebook.CategoryId, out var interestedUsers);
            interestedUsers ??= Array.Empty<User>();

            if (!interestedUsers.Any())
            {
                ebooksWithoutAudience++;
                continue;
            }

            totalAudienceLinks += interestedUsers.Count;

            foreach (var user in interestedUsers)
            {
                if (!userEbooks.ContainsKey(user.Id))
                    userEbooks[user.Id] = (user, new List<Book>(), new List<Book>());

                userEbooks[user.Id].Ebooks.Add(ebook);
            }
        }

        foreach (var ebook in upcomingEbooks)
        {
            usersByCategory.TryGetValue(ebook.CategoryId, out var interestedUsers);
            interestedUsers ??= Array.Empty<User>();

            foreach (var user in interestedUsers)
            {
                if (!userEbooks.ContainsKey(user.Id))
                    userEbooks[user.Id] = (user, new List<Book>(), new List<Book>());

                userEbooks[user.Id].UpcomingEbooks.Add(ebook);
            }
        }

        // A seção de pré-lançamento é complementar: ninguém recebe este digest apenas
        // porque há um título agendado na sua categoria.
        var recipients = userEbooks.Values
            .Where(entry => entry.Ebooks.Any())
            .ToList();

        if (!recipients.Any())
        {
            Logger.LogWarning("{Job} nenhum usuario interessado nas categorias dos ebooks novos.", JobName);
            return new JobHistory()
            {
                JobName = JobName,
                IsSuccess = true,
                Details = $"{newEbooks.Count} ebook(s) encontrado(s), mas nenhum usuario interessado nas categorias."
            };
        }

        var frontendUrl = _configuration["ServerSettings:FrontendUrl"]!;
        var totalRecipients = 0;

        foreach (var entry in recipients)
        {
            if (!EmailAddressValidator.IsValid(entry.User.Email))
            {
                Logger.LogWarning("{Job} ignorou usuário {UserId} por email inválido: {Email}", JobName, entry.User.Id, entry.User.Email);
                continue;
            }

            var selectedEbooks = SelectEbooksForDigest(entry.Ebooks);
            var additionalEbooksCount = Math.Max(0, entry.Ebooks.Count - selectedEbooks.Count);
            var additionalEbooksMessage = additionalEbooksCount > 0
                ? $@"<p style=""font-size:16px;color:#757575;margin:24px 0 0;"">Além destes, chegaram mais {additionalEbooksCount} livros digitais esta semana. <a href=""{frontendUrl}/livros-digitais/novidades"" target=""_blank"" style=""color:#009FC7;font-weight:bold;text-decoration:none;"">Ver todos no site.</a></p>"
                : string.Empty;

            var ebookListHtml = BuildEbookListHtml(selectedEbooks, frontendUrl);
            var upcomingEbooksSectionHtml = BuildUpcomingEbooksSectionHtml(entry.UpcomingEbooks, frontendUrl);
            var unsubscribeToken = _userService.GenerateUnsubscribeToken(entry.User.Id);
            var unsubscribeUrl = $"{frontendUrl}/descadastrar?userId={entry.User.Id}&token={unsubscribeToken}";

            var ebookCount = selectedEbooks.Count;
            var ebookCountMsg = ebookCount == 1
                ? "Há 1 livro digital novo para você esta semana."
                : $"Há {ebookCount} livros digitais novos para você esta semana.";

            var vm = new
            {
                Name = "{name}",
                EbookCount = ebookCount,
                EbookCountMessage = ebookCountMsg,
                EbookListHtml = ebookListHtml,
                AdditionalEbooksMessage = additionalEbooksMessage,
                UpcomingEbooksSectionHtml = upcomingEbooksSectionHtml,
                FrontendUrl = frontendUrl,
                UnsubscribeUrl = unsubscribeUrl
            };

            var bodyHtml = await _emailTemplate.GenerateHtmlFromTemplateAsync("EbooksWeeklyDigestTemplate", vm);

            var mailBody = new MailSenderbody
            {
                Subject = "Novos livros digitais esta semana",
                BodyHTML = bodyHtml,
                Destinations = new List<Destination>
                {
                    new Destination { Name = entry.User.FirstName, Email = entry.User.Email }
                }
            };

            await _mailSenderLowPriorityQueue.SendMessageAsync(mailBody);
            totalRecipients++;
        }

        var ebooksWithAudience = newEbooks.Count - ebooksWithoutAudience;
        var averageEbooksPerDigest = totalRecipients > 0
            ? Math.Round(recipients.Average(x => x.Ebooks.Count), 2)
            : 0;

        var topCategories = newEbooks
            .GroupBy(e => e.CategoryId)
            .Select(g => new
            {
                CategoryName = g.First().Category?.Name ?? "Sem categoria",
                EbooksCount = g.Count(),
                Audience = categoryAudienceCount.TryGetValue(g.Key, out var audience) ? audience : 0
            })
            .OrderByDescending(x => x.Audience)
            .ThenByDescending(x => x.EbooksCount)
            .Take(5)
            .Select(x => $"{x.CategoryName}: {x.EbooksCount} ebook(s), audiencia={x.Audience}")
            .ToList();

        var details = string.Join("\n", new[]
        {
            $"Janela: desde {since:yyyy-MM-dd}.",
            $"Ebooks novos: {newEbooks.Count}.",
            $"Ebooks em breve incluídos: {upcomingEbooks.Count}.",
            $"Categorias distintas: {distinctCategoryIds.Count}.",
            $"Ebooks com audiencia: {ebooksWithAudience}.",
            $"Ebooks sem audiencia: {ebooksWithoutAudience}.",
            $"Vinculos ebook->usuario por categoria: {totalAudienceLinks}.",
            $"Digests enfileirados: {totalRecipients}.",
            $"Media de ebooks por digest: {averageEbooksPerDigest}.",
            $"Top categorias (max 5): {string.Join(" | ", topCategories)}."
        });
        Logger.LogInformation("{Job} concluido. {Details}", JobName, details);

        return new JobHistory()
        {
            JobName = JobName,
            IsSuccess = true,
            Details = details
        };
    }

    private static List<Book> SelectEbooksForDigest(List<Book> ebooks)
    {
        if (ebooks.Count <= MaxEbooksPerDigest)
            return ebooks
                .OrderByDescending(x => x.ApprovedAt ?? DateTime.MinValue)
                .ThenBy(x => x.Title)
                .ToList();

        var selected = new List<Book>(MaxEbooksPerDigest);
        var categoryQueues = ebooks
            .GroupBy(x => x.CategoryId)
            .OrderByDescending(x => x.Count())
            .ThenBy(x => x.First().Category?.Name ?? string.Empty)
            .Select(x => new Queue<Book>(x
                .OrderByDescending(book => book.ApprovedAt ?? DateTime.MinValue)
                .ThenBy(book => book.Title)))
            .ToList();

        while (selected.Count < MaxEbooksPerDigest && categoryQueues.Any())
        {
            for (int i = 0; i < categoryQueues.Count && selected.Count < MaxEbooksPerDigest; i++)
            {
                var queue = categoryQueues[i];
                if (!queue.Any())
                    continue;

                selected.Add(queue.Dequeue());
            }

            categoryQueues = categoryQueues
                .Where(x => x.Any())
                .ToList();
        }

        return selected;
    }

    private static string BuildEbookListHtml(List<Book> ebooks, string frontendUrl)
    {
        var sb = new StringBuilder();
        for (int i = 0; i < ebooks.Count; i++)
        {
            var ebook = ebooks[i];
            var borderBottom = i < ebooks.Count - 1 ? "border-bottom:1px solid #f0f0f0;" : "";
            sb.Append($@"<tr style=""{borderBottom}"">
                <td style=""padding:14px 0;vertical-align:middle;"">
                    <a href=""{frontendUrl}/livros/{ebook.Slug}"" style=""color:#009FC7;font-weight:bold;text-decoration:none;font-size:16px;"">{ebook.Title}</a><br>
                    <span style=""color:#aaa;font-size:14px;"">{ebook.Author}</span>
                </td>
                <td style=""padding:14px 0;vertical-align:middle;text-align:right;white-space:nowrap;"">
                    <a href=""{frontendUrl}/livros/{ebook.Slug}"" style=""background-color:#009FC7;color:white;text-decoration:none;font-size:14px;font-weight:bold;padding:8px 16px;border-radius:3px;display:inline-block;"">Ver livro digital</a>
                </td>
            </tr>");
        }
        return sb.ToString();
    }

    private string BuildUpcomingEbooksSectionHtml(List<Book> ebooks, string frontendUrl)
    {
        if (!ebooks.Any())
            return string.Empty;

        var culture = CultureInfo.GetCultureInfo("pt-BR");
        var sb = new StringBuilder(@"<section style=""margin:36px 0 0;padding-top:28px;border-top:1px solid #e8e8e8;"">
            <h3 style=""color:#222;font-size:21px;line-height:1.35;margin:0 0 10px;"">Em breve</h3>
            <p style=""font-size:16px;color:#757575;margin:0 0 16px;"">Estes livros ainda não estão disponíveis para leitura. Peça o aviso e nós te escrevemos no dia da liberação.</p>");

        foreach (var ebook in ebooks.OrderBy(b => b.ReleaseDate).ThenBy(b => b.Title))
        {
            var releaseDate = ebook.ReleaseDate!.Value.ToDateTime(TimeOnly.MinValue)
                .ToString("d 'de' MMMM", culture);
            var coverUrl = _uploadService.GetImageUrl(ebook.ImageSlug ?? string.Empty, "Books", ebook.ImageVersion);
            var bookUrl = $"{frontendUrl}/livros/{Uri.EscapeDataString(ebook.Slug ?? string.Empty)}";
            var title = WebUtility.HtmlEncode(ebook.Title);
            var author = WebUtility.HtmlEncode(ebook.Author);
            var coverHtml = string.IsNullOrWhiteSpace(coverUrl)
                ? string.Empty
                : $@"<td style=""width:72px;padding:0 14px 14px 0;vertical-align:top;""><img src=""{WebUtility.HtmlEncode(coverUrl)}"" alt=""Capa de {title}"" width=""58"" style=""display:block;border-radius:3px;"" /></td>";

            sb.Append($@"<table width=""100%"" cellpadding=""0"" cellspacing=""0"" border=""0"" style=""margin:16px 0;"">
                <tr>
                    {coverHtml}
                    <td style=""padding:0 0 14px;vertical-align:top;"">
                        <a href=""{bookUrl}"" style=""color:#009FC7;font-weight:bold;text-decoration:none;font-size:16px;"">{title}</a><br>
                        <span style=""color:#757575;font-size:14px;"">{author}</span><br>
                        <strong style=""color:#222;font-size:14px;"">Disponível em {releaseDate}</strong><br>
                        <a href=""{bookUrl}"" style=""color:#009FC7;font-weight:bold;text-decoration:none;font-size:14px;"">Quero ser avisado</a>
                    </td>
                </tr>
            </table>");
        }

        sb.Append("</section>");
        return sb.ToString();
    }
}
