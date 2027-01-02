using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using ShareBook.Domain;
using ShareBook.Domain.DTOs;
using ShareBook.Domain.Enums;
using ShareBook.Repository;
using ShareBook.Service.Notification;
using ShareBook.Service.Upload;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Text;
using System.Threading.Tasks;

namespace ShareBook.Service;

public class BookUserEmailService(IUserService userService, IEmailService emailService, IEmailTemplate emailTemplate, IPushNotificationService notificationService, IMemoryCache memoryCache, TimeProvider timeProvider,
    IBookRepository bookRepository, IUploadService uploadService, ILogger<BookUserEmailService> logger) : IBookUsersEmailService
{
    private const string BookNoticeDonorTemplate = "BookNoticeDonorTemplate";
    private const string BookDonatedTemplate = "BookDonatedTemplate";
    private const string WinnerSelectionReopenedTemplate = "WinnerSelectionReopenedTemplate";
    private const string BookDonatedTemplateNotifyDonor = "BookDonatedNotifyDonorTemplate";
    private const string BookNoticeDeclinedUsersTemplate = "BookNoticeDeclinedUsersTemplate";
    private const string BookCanceledNoticeUsersTemplate = "BookCanceledNoticeUsersTemplate";
    private const string BookTrackingNumberNoticeWinnerTemplate = "BookTrackingNumberNoticeWinnerTemplate";
    private const string BookDonatedTitle = "Você foi escolhido(a) para receber um livro";
    private const string WinnerSelectionReopenedTitle = "A seleção deste livro foi refeita";
    private const string BookDonatedTitleNotifyDonor = "Agora é hora de combinar a entrega";
    private const string BookNoticeDonorTitle = "Seu livro recebeu uma solicitação";
    private const string BookCanceledTemplate = "BookCanceledTemplate";
    private const string BookCanceledTitle = "Doação cancelada";
    private const string BookTrackingNumberNoticeWinnerTitle = "Seu livro está a caminho";
    private const string BookNoticeInterestedTemplate = "BookNoticeInterestedTemplate";
    private const string BookNoticeInterestedTitle = "Sua solicitação foi registrada";
    private const string DecisionDatePostponedTitle = "A data de escolha do livro mudou";

    private readonly IUserService _userService = userService;
    private readonly IEmailService _emailService = emailService;
    private readonly IEmailTemplate _emailTemplate = emailTemplate;
    private readonly IPushNotificationService _notificationService = notificationService;
    private IMemoryCache _cache = memoryCache;
    private readonly TimeProvider _timeProvider = timeProvider;

    public async Task SendEmailBookDonatedAsync(BookUser bookUser)
    {
        var bookDonated = bookUser.Book;
        if (bookDonated.User == null)
            bookDonated.User = await _userService.FindAsync(bookUser.Book.UserId!);

        if (bookDonated.User != null && bookDonated.User.AllowSendingEmail)
        {
            var vm = new
            {
                Book = bookDonated,
                bookUser.User
            };
            var html = await _emailTemplate.GenerateHtmlFromTemplateAsync(BookDonatedTemplate, vm);
            await _emailService.SendAsync(bookUser.User.Email, bookUser.User.Name, html, BookDonatedTitle, copyAdmins: false, highPriority: true);
        }
    }

    public async Task SendEmailWinnerSelectionReopenedAsync(BookUser bookUser)
    {
        if (bookUser.User == null || !bookUser.User.AllowSendingEmail)
            return;

        var html = await _emailTemplate.GenerateHtmlFromTemplateAsync(WinnerSelectionReopenedTemplate, new
        {
            Book = bookUser.Book,
            User = bookUser.User
        });

        await _emailService.SendAsync(
            bookUser.User.Email,
            bookUser.User.Name,
            html,
            WinnerSelectionReopenedTitle,
            copyAdmins: false,
            highPriority: true);
    }

    public async Task SendEmailBookDonatedNotifyDonorAsync(Book book, User winner)
    {
        if (book.User != null && book.User.AllowSendingEmail)
        {
            var vm = new
            {
                BookTitle = book.Title,
                DonorName = book.User.FirstName,
                Winner = winner
            };
            var html = await _emailTemplate.GenerateHtmlFromTemplateAsync(BookDonatedTemplateNotifyDonor, vm);

            // TODO: não enviar cópia para admins quando esse processo estiver bem amadurecido.
            await _emailService.SendAsync(book.User.Email, book.User.Name, html, BookDonatedTitleNotifyDonor, copyAdmins: true, highPriority: true);
        }
    }

    public async Task SendEmailBookDonorAsync(BookUser bookUser, Book bookRequested)
    {
        // envia no máximo 1 email por hora. Pra não sobrecarregar o doador.
        if (!MaxEmailsDonorValid(bookRequested))
            return;

        //obter o endereço do interessado
        var donatedUser = await this._userService.FindAsync(bookUser.UserId);
        if (bookRequested.User != null && bookRequested.User.AllowSendingEmail)
        {
            var requestsHtml = GenerateInterestedListHtml(bookRequested);

            var vm = new
            {
                RequestsHtml = requestsHtml,
                Donor = new
                {
                    Name = bookRequested.User.FirstName,
                    ChooseDate = string.Format("{0:dd/MM/yyyy}", bookRequested.ChooseDate ?? DateTime.Today.AddDays(30)),
                    BookTitle = bookRequested.Title,
                },
                RequestingUser = new { bookUser.NickName },

            };

            // push notification
            await _notificationService.SendNotificationByEmailAsync(
                bookRequested.User.Email,
                $"Seu livro recebeu uma nova solicitação", $"Pessoa interessada: {vm.RequestingUser.NickName}"
            );

            var html = await _emailTemplate.GenerateHtmlFromTemplateAsync(BookNoticeDonorTemplate, vm);

            // TODO: remover cópia adm quando esse processo estiver amadurecido.
            await _emailService.SendAsync(bookRequested.User.Email, bookRequested.User.Name, html, BookNoticeDonorTitle, copyAdmins: true, highPriority: true);

            EmailsDonorAddCache(bookRequested);
        }
    }

    private string GenerateInterestedListHtml(Book bookRequested)
    {
        var html = new StringBuilder();

        var threeHoursAgo = _timeProvider.GetUtcNow().UtcDateTime.AddMinutes(-180);
        var requests = bookRequested.BookUsers.Where(r => r.CreationDate >= threeHoursAgo).OrderByDescending(r => r.CreationDate);

        foreach (var request in requests)
        {
            html.Append("<div class=\"request-item\">");
            html.Append("<div class=\"nickname\">").Append(WebUtility.HtmlEncode(request.NickName)).Append("</div>");
            html.Append("<div class=\"reason\">").Append(WebUtility.HtmlEncode(request.Reason)).Append("</div>");
            html.Append("</div>");
        }

        var bookUrl = "https://www.sharebook.com.br/book/donate/" + bookRequested.Slug + "?returnUrl=book%2Fdonations";
        html.Append("<p class=\"see-all\">Veja todas as solicitações: <a href=\"").Append(bookUrl).Append("\">")
            .Append(WebUtility.HtmlEncode(bookRequested.Title)).Append("</a>.</p>");

        return html.ToString();
    }

    private bool MaxEmailsDonorValid(Book bookRequested)
    {
        var key = $"BookRequested_{bookRequested.UserId}_{bookRequested.Id}";
        var hasCache = _cache.TryGetValue(key, out bool value);
        return !hasCache;
    }

    private void EmailsDonorAddCache(Book bookRequested)
    {
        var key = $"BookRequested_{bookRequested.UserId}_{bookRequested.Id}";

        var cacheOptions = new MemoryCacheEntryOptions()
            .SetSlidingExpiration(TimeSpan.FromMinutes(60));

        _cache.Set(key, true, cacheOptions);
    }

    public async Task SendEmailBookInterestedAsync(BookUser bookUser, Book book)
    {
        // lazy load depression
        if (bookUser.User == null)
            bookUser.User = (await _userService.FindAsync(bookUser.UserId))!;

        if (bookUser.User != null && bookUser.User.AllowSendingEmail)
        {
            var nameBook = bookUser.Book.Title ?? book.Title;
            var chooseDate = string.Format("{0:dd/MM/yyyy}", book.ChooseDate ?? DateTime.Today.AddDays(30));

            // push notification
            await _notificationService.SendNotificationByEmailAsync(bookUser.User.Email, $"Sua solicitação pelo livro {nameBook} está confirmada", $"No dia {chooseDate} a gente anuncia quem foi escolhido(a). Torça por você!");

            var html = await _emailTemplate.GenerateHtmlFromTemplateAsync(BookNoticeInterestedTemplate, new
            {
                NameBook = BookRequestEmailRecommendations.Encode(nameBook),
                ChooseDate = chooseDate,
                NameInterested = BookRequestEmailRecommendations.Encode(bookUser.User.Name),
                DigitalRecommendationsHtml = await GetDigitalRecommendationsHtmlAsync(book, isResult: false)
            });
            await _emailService.SendAsync(bookUser.User.Email, bookUser.User.Name, html, BookNoticeInterestedTitle);
        }
    }

    public async Task SendEmailDecisionDatePostponedAsync(Book book, IEnumerable<BookUser> interestedUsers)
    {
        var chooseDate = book.ChooseDate?.ToString("dd/MM/yyyy") ?? "em breve";
        var html = await _emailTemplate.GenerateHtmlFromTemplateAsync("BookDecisionDatePostponedTemplate", new
        {
            BookTitle = book.Title,
            ChooseDate = chooseDate
        });

        foreach (var request in interestedUsers.Where(x => x.Status == ShareBook.Domain.Enums.DonationStatus.WaitingAction && x.User != null && x.User.AllowSendingEmail))
        {
            await _emailService.SendAsync(request.User.Email, request.User.Name, html, DecisionDatePostponedTitle);
        }
    }

    /// <summary>
    /// Metodo tem como finalizado fazer tratativas na geração da informação de localidade que será enviado doador
    /// </summary>
    /// <param name="donatedUser"></param>
    /// <returns></returns>
    private string GenerateDonatedLocation(User donatedUser)
    {
        string ND = "N/D";
        if (donatedUser == null) return ND;

        if (donatedUser.Address == null) return ND;


        var address = donatedUser.Address;
        string location = string.Empty;

        if (!string.IsNullOrEmpty(address.City))
            location = address.City.ToUpper();

        if (!string.IsNullOrEmpty(address.State))
            location += $"/{address.State}";            

        return location;

    }

    public async Task SendEmailDonationDeclinedAsync(Book book, BookUser bookUserWinner, List<BookUser> bookUsersDeclined)
    {
        var recipients = bookUsersDeclined.Where(bookUser => bookUser.User.AllowSendingEmail).ToList();
        if (recipients.Count == 0)
            return;

        var recommendationsHtml = await GetDigitalRecommendationsHtmlAsync(book, isResult: true);
        var vm = new
        {
            BookTitle = BookRequestEmailRecommendations.Encode(book.Title),
            ResultWithoutRecommendationsHtml = recommendationsHtml.Length == 0
                ? BookRequestEmailRecommendations.ResultWithoutBooks
                : string.Empty,
            DigitalRecommendationsHtml = recommendationsHtml
        };
        var html = await _emailTemplate.GenerateHtmlFromTemplateAsync(BookNoticeDeclinedUsersTemplate, vm);
        var emailSubject = $"Outra pessoa receberá o livro \"{book.Title}\"";

        foreach (var bookUser in recipients)
            await _emailService.SendAsync(bookUser.User.Email, bookUser.User.Name, html, emailSubject);
    }

    private async Task<string> GetDigitalRecommendationsHtmlAsync(Book book, bool isResult)
    {
        if (book.Type != BookType.Printed)
            return string.Empty;

        try
        {
            var recommendations = await BookRequestEmailRecommendations.FindAsync(book, bookRepository, _cache);
            return BookRequestEmailRecommendations.Render(recommendations, isResult, uploadService);
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Não foi possível montar as sugestões digitais para o livro {BookId}", book.Id);
            return string.Empty;
        }
    }

    public async Task SendEmailDonationCanceledAsync(Book book, List<BookUser> bookUsers)
    {
        var vm = new { book };
        var html = await _emailTemplate.GenerateHtmlFromTemplateAsync(BookCanceledNoticeUsersTemplate, vm);

        foreach (var bookUser in bookUsers)
        {
            if (bookUser.User.AllowSendingEmail)
                await _emailService.SendAsync(bookUser.User.Email, bookUser.User.Name, html, $"A doação do livro \"{book.Title}\" foi cancelada");
        }
        
    }

    public async Task SendEmailBookCanceledToAdminsAndDonorAsync(BookCancelationDTO dto)
    {
        var donor = dto.Book.User;
        if (donor == null)
            return;

        var templateData = new
        {
            Title = dto.Book.Title,
            Donor = donor.Name,
            CanceledBy = dto.CanceledBy,
            Reason = dto.Reason,
            ActionTitle = dto.Book.IsEbook() ? "Livro digital retirado da vitrine" : "Doação cancelada",
            ActionDescription = dto.Book.IsEbook()
                ? $"O livro digital <strong>\"{dto.Book.Title}\"</strong> foi retirado da vitrine e não receberá novos downloads."
                : $"A doação do livro <strong>\"{dto.Book.Title}\"</strong> foi cancelada."
        };

        var html = await _emailTemplate.GenerateHtmlFromTemplateAsync(BookCanceledTemplate, templateData);
        var subject = dto.Book.IsEbook() ? "Livro digital retirado da vitrine" : BookCanceledTitle;
        await _emailService.SendAsync(donor.Email, donor.Name, html, subject, copyAdmins: true, highPriority: true);
    }

    public async Task SendEmailTrackingNumberInformedAsync(BookUser bookUserWinner, Book book)
    {
        if (bookUserWinner.User.AllowSendingEmail)
        {
            var vm = new
            {
                book
            };
            var html = await _emailTemplate.GenerateHtmlFromTemplateAsync(BookTrackingNumberNoticeWinnerTemplate, vm);
            await _emailService.SendAsync(bookUserWinner.User.Email, bookUserWinner.User.Name, html, BookTrackingNumberNoticeWinnerTitle, copyAdmins: false, highPriority: true);
        }
    }

    public async Task SendEmailMaxRequestsAsync(Book bookRequested)
    {
        if (bookRequested.User == null && bookRequested.UserId != null)
            bookRequested.User = await _userService.FindAsync(bookRequested.UserId.Value);

        if (bookRequested.User == null || !bookRequested.User.AllowSendingEmail)
            return;

        var subject = "Sua doação foi um sucesso";
        var body = $@"
            <p>Olá!</p>
            <p>Que notícia boa: o livro <b>{bookRequested.Title}</b> fez sucesso no Sharebook.</p>
            <p>Ele recebeu o número máximo de solicitações e, por isso, saiu automaticamente da vitrine. Poucos livros chegam a esse ponto. Isso mostra que sua doação despertou bastante interesse.</p>
            <p>A data da decisão foi antecipada para <b>amanhã</b>. Você receberá um e-mail com todas as informações.</p>
            <p>Obrigado por ajudar esse livro a encontrar uma nova casa.</p>";
        await _emailService.SendAsync(bookRequested.User.Email, bookRequested.User.Name, body, subject, copyAdmins: true, highPriority: true);
    }
}
