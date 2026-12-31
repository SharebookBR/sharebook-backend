using AutoMapper;
using Flurl.Util;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Cors;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Configuration;
using ShareBook.Api.Filters;
using ShareBook.Api.RateLimiting;
using ShareBook.Api.ViewModels;
using ShareBook.Domain;
using ShareBook.Domain.Common;
using ShareBook.Domain.DTOs;
using ShareBook.Domain.Enums;
using ShareBook.Domain.Exceptions;
using ShareBook.Repository.Repository;
using ShareBook.Helper.Image;
using ShareBook.Service;
using ShareBook.Service.Authorization;
using ShareBook.Service.AwsSqs.Dto;
using ShareBook.Service.BookDownloadEvents;
using ShareBook.Service.EBook;
using ShareBook.Service.Recaptcha;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Linq.Expressions;
using System.Net;
using System.Threading;
using System.Threading.Tasks;

namespace ShareBook.Api.Controllers;

[Route("api/[controller]")]
[EnableCors("AllowAllHeaders")]
public class BookController(IBookService bookService,
                      IBookUserService bookUserService,
                      IUserService userService,
                      IMapper mapper,
                      IAccessHistoryService accessHistoryService,
                      IBookDownloadEventService bookDownloadEventService,
                      IEBookService ebookService,
                      IEBookDownloadRateLimiter ebookDownloadRateLimiter,
                      ILogger<BookController> logger,
                      ICurrentUserAccessor currentUserAccessor,
                      IConfiguration configuration,
                      IRecaptchaService recaptchaService) : ControllerBase
{
    private readonly IBookUserService _bookUserService = bookUserService;
    private readonly IBookService _service = bookService;
    private readonly IUserService _userService = userService;
    private readonly IAccessHistoryService _accessHistoryService = accessHistoryService;
    private readonly IBookDownloadEventService _bookDownloadEventService = bookDownloadEventService;
    private readonly IEBookService _ebookService = ebookService;
    private readonly IEBookDownloadRateLimiter _ebookDownloadRateLimiter = ebookDownloadRateLimiter;
    private readonly ILogger<BookController> _logger = logger;
    private readonly ICurrentUserAccessor _currentUserAccessor = currentUserAccessor;
    private readonly IConfiguration _configuration = configuration;
    private readonly IRecaptchaService _recaptchaService = recaptchaService;
    private Expression<Func<Book, object>> _defaultOrder = x => x.Id;
    private readonly IMapper _mapper = mapper;

    protected void SetDefault(Expression<Func<Book, object>> defaultOrder)
    {
        _defaultOrder = defaultOrder;
    }

    #region CRUD

    [HttpGet()]
    [Authorize("Bearer")]
    [AuthorizationFilter(Permissions.Permission.DonateBook)]
    public async Task<PagedList<BookVMAdm>> GetAllAsync() => await PagedAsync(1, 15);

    [HttpGet("{page}/{items}")]
    [Authorize("Bearer")]
    [AuthorizationFilter(Permissions.Permission.DonateBook)]
    public async Task<PagedList<BookVMAdm>> PagedAsync(int page, int items)
    {
        // TODO: parar de usar esse get complicado e fazer uma query linq/ef tradicional usando
        // ThenInclude(). fonte: https://stackoverflow.com/questions/10822656/entity-framework-include-multiple-levels-of-properties
        var books = await _service.GetAsync(
            x => x.CreationDate,
            page,
            items,
            new IncludeList<Book>(x => x.User, x => x.BookUsers),
            descending: true
        );
        var responseVM = _mapper.Map<List<BookVMAdm>>(books.Items);

        return new PagedList<BookVMAdm>()
        {
            Page = page,
            TotalItems = books.TotalItems,
            ItemsPerPage = items,
            Items = responseVM
        };
    }

    [Authorize("Bearer")]
    [AuthorizationFilter(Permissions.Permission.ApproveBook)] // apenas adms
    [ProducesResponseType(typeof(BookVM), 200)]
    [HttpGet("{id}")]
    public async Task<IActionResult> GetByIdAsync(string id)
    {
        var book = await _service.FindAsync(new Guid(id));
        var bookVM = _mapper.Map<BookVMAdm>(book);
        return bookVM != null ? (IActionResult)Ok(bookVM) : NotFound();
    }

    [HttpGet("FreightOptions")]
    public IList<dynamic> FreightOptions()
    {
        var freightOptions = _service.FreightOptions();
        return freightOptions;
    }

    [HttpPost]
    [EnableRateLimiting(ApiRateLimitPolicies.BookCreate)]
    [Authorize("Bearer")]
    [RequestSizeLimit(52428800)]
    public async Task<IActionResult> CreateAsync([FromBody] CreateBookVM createBookVM)
    {
        var user = await GetUserAsync();
        if (user is null)
            return Unauthorized();

        if (!_IsAdmin(user) && !user.EmailConfirmed)
            throw new ShareBookException(ShareBookException.Error.Forbidden, "Confirme seu e-mail antes de cadastrar um livro.");

        if (!_IsAdmin(user) && await _service.IsFirstBookForUserAsync(user.Id))
        {
            var captchaResult = await _recaptchaService.ValidateAsync(createBookVM.RecaptchaReactive ?? string.Empty);
            if (!captchaResult.Success)
                return BadRequest(captchaResult);
        }

        if (!ImageHelper.ProcessingEnabled)
            return ImageProcessingDisabled();

        if (createBookVM.ImageBytes is null || !ImageHelper.IsValidImage(createBookVM.ImageBytes))
            return InvalidImage();

        var book = _mapper.Map<Book>(createBookVM);
        var result = await _service.InsertAsync(book);
        if (!result.Success)
        {
            return BadRequest(result);
        }
        return Ok(new Result { SuccessMessage = "Livro cadastrado com sucesso! Aguarde aprovação." });
    }

    [HttpGet("RequiresCaptchaForCreation")]
    [Authorize("Bearer")]
    public async Task<IActionResult> RequiresCaptchaForCreationAsync()
    {
        var user = await GetUserAsync();
        if (user is null)
            return Unauthorized();

        var required = !_IsAdmin(user) && await _service.IsFirstBookForUserAsync(user.Id);
        return Ok(new { required });
    }

    [HttpPut("{id}")]
    [Authorize("Bearer")]
    [AuthorizationFilter(Permissions.Permission.ApproveBook)]
    [RequestSizeLimit(52428800)]
    public async Task<IActionResult> UpdateAsync(Guid Id, [FromBody] UpdateBookVM updateBookVM)
    {
        if (updateBookVM.ImageBytes is not null && !ImageHelper.ProcessingEnabled)
            return ImageProcessingDisabled();

        if (updateBookVM.ImageBytes is not null && !ImageHelper.IsValidImage(updateBookVM.ImageBytes))
            return InvalidImage();

        updateBookVM.Id = Id;
        var book = _mapper.Map<Book>(updateBookVM);
        var result = await _service.UpdateAsync(book);
        if (!result.Success)
        {
            return BadRequest(result);
        }
        return Ok(new Result { SuccessMessage = "Livro alterado com sucesso!" });
    }

    [HttpPost("SwapSlugs")]
    [Authorize("Bearer")]
    [AuthorizationFilter(Permissions.Permission.ApproveBook)]
    public async Task<Result> SwapSlugsAsync([FromBody] SwapBookSlugsVM model)
    {
        await _service.SwapSlugsAsync(
            model.FirstBookId,
            model.SecondBookId,
            model.FirstSlug,
            model.SecondSlug);
        return new Result("Slugs trocados com sucesso.");
    }

    [Authorize("Bearer")]
    [HttpDelete("{id}")]
    [AuthorizationFilter(Permissions.Permission.DonateBook)]
    public async Task<Result> DeleteAsync(Guid id) => await _service.DeleteAsync(id);

    #endregion CRUD

    #region Ciclo de vida da doação

    [Authorize("Bearer")]
    [HttpPost("Approve/{id}")]
    [AuthorizationFilter(Permissions.Permission.ApproveBook)]
    public async Task<Result> ApproveAsync(string id, [FromBody] ApproveBookVM model)
    {
        await _service.ApproveAsync(new Guid(id), model?.ChooseDate, model?.ReleaseDate);
        return new Result("Livro aprovado com sucesso.");
    }

    [Authorize("Bearer")]
    [AuthorizationFilter(Permissions.Permission.ApproveBook)]
    [HttpPost("Reject/{id}")]
    public async Task<Result> RejectAsync(string id, [FromBody] RejectBookVM model)
    {
        var admin = await GetSessionUserAsync();
        await _service.RejectPendingDonationAsync(new Guid(id), model.Reason, admin?.Name ?? "Administração");
        return new Result("Doação reprovada e pessoa doadora notificada.");
    }

    [Authorize("Bearer")]
    [HttpPost("Received/{bookId}")]
    public async Task<Result> ReceivedAsync(string bookId)
    {
        Guid winnerUserId = _currentUserAccessor.RequireUserId();
        await _service.ReceivedAsync(new Guid(bookId), winnerUserId);
        return new Result("Livro Recebido com sucesso.");
    }

    [Authorize("Bearer")]
    [HttpPost("MarkAsDelivered/{bookId}")]
    public async Task<IActionResult> MarkAsDeliveredAsync(Guid bookId)
    {
        if (!await _IsBookOwnerAsync(bookId)) return Unauthorized();

        await _service.MarkAsDeliveredAsync(bookId);
        return Ok();
    }

    [Authorize("Bearer")]
    [HttpPost("Cancel/{id}")]
    [EnableRateLimiting(ApiRateLimitPolicies.BookCancel)]
    [ProducesResponseType(typeof(Result<CancelBookDonationVM>), 200)]
    public async Task<IActionResult> CancelAsync(string id, [FromQuery] string reason = "")
    {
        if (!await _IsBookOwnerAsync(new Guid(id))) return Unauthorized();

        var cancelationDTO = new BookCancelationDTO
        {
            // BookUserService.CancelAsync valida dto.Book == null e lança NotFound; o "!" só
            // silencia o compilador, não muda o comportamento de defesa em profundidade.
            Book = (await _service.FindAsync(new Guid(id)))!,
            CanceledBy = (await GetSessionUserAsync())?.Name ?? string.Empty,
            Reason = reason
        };

        var returnBook = await _bookUserService.CancelAsync(cancelationDTO);
        var returnBookVm = _mapper.Map<CancelBookDonationVM>(returnBook.Value);
        var result = new Result<CancelBookDonationVM>(returnBookVm);
        return Ok(result);
    }

    [Authorize("Bearer")]
    [HttpPut("Donate/{bookId}")]
    [ProducesResponseType(typeof(Result), 200)]
    public async Task<IActionResult> DonateBookAsync(Guid bookId, [FromBody] DonateBookUserVM donateBookUserVM)
    {
        if (!await _IsBookOwnerAsync(bookId)) return Unauthorized();

        await _bookUserService.DonateBookAsync(bookId, donateBookUserVM.UserId, donateBookUserVM.Note ?? string.Empty);

        var result = new Result
        {
            SuccessMessage = "Livro doado com sucesso!",
        };

        return Ok(result);
    }

    [Authorize("Bearer")]
    [HttpPost("RecordCommunityWinners/{bookId}")]
    [ProducesResponseType(typeof(Result), 200)]
    public async Task<IActionResult> RecordCommunityWinnersAsync(Guid bookId, [FromBody] CommunityWinnersVM model)
    {
        var user = await GetUserAsync();
        if (user == null || (!await _IsBookOwnerAsync(bookId) && !_IsAdmin(user))) return Unauthorized();

        await _bookUserService.RecordCommunityWinnersAsync(bookId, model.UserIds, model.Note ?? string.Empty);
        return Ok(new Result { SuccessMessage = "Pessoas ganhadoras da entrega coletiva registradas com sucesso." });
    }

    [Authorize("Bearer")]
    [HttpPost("ReplaceCommunityWinner/{bookId}")]
    [ProducesResponseType(typeof(Result), 200)]
    public async Task<IActionResult> ReplaceCommunityWinnerAsync(Guid bookId, [FromBody] ReplaceCommunityWinnerVM model)
    {
        var user = await GetUserAsync();
        if (user == null || (!await _IsBookOwnerAsync(bookId) && !_IsAdmin(user))) return Unauthorized();

        await _bookUserService.ReplaceCommunityWinnerAsync(
            bookId,
            model.PreviousUserId,
            model.ReplacementUserId,
            model.Note ?? string.Empty);

        return Ok(new Result { SuccessMessage = "Pessoa ganhadora da entrega coletiva substituída com sucesso." });
    }

    [Authorize("Bearer")]
    [AuthorizationFilter(Permissions.Permission.ApproveBook)]
    [HttpPost("ChangeStatus/{bookId}")]
    public async Task<IActionResult> ChangeStatusAsync(Guid bookId, [FromBody] ChangeBookStatusVM model)
    {
        if (!ModelState.IsValid)
            return BadRequest(ModelState);

        var admin = await GetSessionUserAsync();
        await _bookUserService.ChangeStatusAsync(bookId, model.NewStatus!.Value, model.Reason, admin?.Name ?? "Administração");
        return Ok(new Result("O status do livro foi alterado."));
    }

    [Authorize("Bearer")]
    [ProducesResponseType(typeof(Result), 200)]
    [HttpPost("InformTrackingNumber/{bookId}")]
    public async Task<IActionResult> InformTrackingNumberAsync(Guid bookId, [FromBody] TrackinNumberBookVM trackingNumberBookVM)
    {
        if (!await _IsBookOwnerAsync(bookId)) return Unauthorized();

        await _bookUserService.InformTrackingNumberAsync(bookId, trackingNumberBookVM.TrackingNumber);
        return Ok();
    }

    [Authorize("Bearer")]
    [ProducesResponseType(typeof(Result), 200)]
    [HttpPost("AddAdminNotes")]
    [AuthorizationFilter(Permissions.Permission.ApproveBook)]
    public async Task<IActionResult> AddAdminNotesAsync([FromBody] AddAdminNotesVM vm)
    {
        await _service.AddAdminNotesAsync(vm.BookId, vm.AdminNotes);
        return Ok();
    }

    [Authorize("Bearer")]
    [HttpPut("RenewChooseDate/{bookId}")]
    public async Task<IActionResult> RenewChooseDateAsync(Guid bookId)
    {
        if (!await _IsBookOwnerAsync(bookId))
            return Unauthorized();

        await _service.RenewChooseDateAsync(bookId);
        return Ok();
    }

    [Authorize("Bearer")]
    [ProducesResponseType(typeof(MainUsersVM), 200)]
    [HttpGet("MainUsers/{bookId}")]
    public async Task<IActionResult> MainUsers(Guid bookId)
    {
        var book = await _service.GetBookWithAllUsersAsync(bookId);
        if (book == null) return NotFound();

        var visitorId = _currentUserAccessor.RequireUserId();
        var visitor = await _userService.FindAsync(visitorId);
        if (visitor == null) return Unauthorized();

        var isOperator = book.UserId == visitorId || _IsAdmin(visitor);
        var winnersForVisitor = isOperator
            ? book.WinnerUsers().ToList()
            : book.WinnerUsers().Where(winner => winner.Id == visitorId).ToList();

        if (!isOperator && winnersForVisitor.Count == 0) return Unauthorized();

        var donor = _mapper.Map<UserVM>(book.User);

        var result = new MainUsersVM
        {
            Donor = donor,
            Winners = _mapper.Map<List<UserVM>>(winnersForVisitor)
        };

        var visitorProfile = isOperator ? VisitorProfile.Donor : VisitorProfile.Winner;

        await _accessHistoryService.InsertVisitorAsync(book.User!, visitor, visitorProfile);

        return Ok(result);

    }

    #endregion Ciclo de vida da doação

    #region Busca e navegação

    [HttpGet("Slug/{slug}")]
    [ProducesResponseType(typeof(BookVM), 200)]
    public async Task<IActionResult> GetAsync(string slug)
    {
        var book = await _service.BySlugAsync(slug);
        if (book == null) return NotFound();

        var bookVM = _mapper.Map<BookVM>(book);
        return Ok(bookVM);
    }

    [HttpGet("Recommendations/{bookId:guid}")]
    [ProducesResponseType(typeof(IList<BookVM>), 200)]
    public async Task<IList<BookVM>> RecommendationsAsync(Guid bookId, [FromQuery] int limit = 6)
    {
        var books = await _service.GetRecommendationsAsync(bookId, limit);
        return _mapper.Map<List<BookVM>>(books);
    }

    [HttpGet("Random15Books")]
    public async Task<IList<BookVM>> Random15BooksAsync()
    {
        var books = await _service.Random15BooksAsync();
        return _mapper.Map<List<BookVM>>(books);
    }

    [HttpGet("Newest15EBooks")]
    public async Task<IList<BookVM>> Newest15EBooksAsync()
    {
        var books = await _service.GetNewest15EBooksAsync();
        return _mapper.Map<List<BookVM>>(books);
    }

    [HttpGet("RecentEBooks/{page}/{items}")]
    public async Task<PagedList<BookVM>> RecentEBooksAsync(int page, int items, [FromQuery] int days = 7)
    {
        var booksPaged = await _service.RecentEBooksAsync(page, items, days);
        var booksVM = _mapper.Map<List<BookVM>>(booksPaged.Items);

        return new PagedList<BookVM>()
        {
            Page = page,
            ItemsPerPage = items,
            TotalItems = booksPaged.TotalItems,
            Items = booksVM
        };
    }

    [HttpGet("AvailableEBooksCount")]
    public async Task<IActionResult> AvailableEBooksCountAsync()
    {
        var total = await _service.GetAvailableEBooksCountAsync();
        return Ok(new { total });
    }

    [HttpGet("RecentEBooksCount")]
    public async Task<IActionResult> RecentEBooksCountAsync([FromQuery] int days = 7)
    {
        var total = await _service.GetRecentEBooksCountAsync(days);
        return Ok(new { total });
    }

    [HttpGet("Sitemap")]
    [ProducesResponseType(typeof(IList<SitemapBookDTO>), 200)]
    public async Task<IList<SitemapBookDTO>> SitemapAsync()
    {
        return await _service.GetSitemapBooksAsync();
    }

    [HttpGet("FullSearch/{criteria}/{page}/{items}")]
    public async Task<PagedList<BookVM>> FullSearchAsync(string criteria, int page, int items)
    {
        var books = await _service.FullSearchAsync(criteria, page, items);
        var booksVM = _mapper.Map<List<BookVM>>(books.Items);
        return new PagedList<BookVM>()
        {
            Page = page,
            TotalItems = books.TotalItems,
            ItemsPerPage = items,
            Items = booksVM
        };
    }

    [Authorize("Bearer")]
    [HttpGet("FullSearchAdmin/{criteria}")]
    [AuthorizationFilter(Permissions.Permission.DonateBook)]
    public async Task<PagedList<Book>> FullSearchAdminAsync(string criteria, int page, int items)
    {
        var isAdmin = true;
        return await _service.FullSearchAsync(criteria, page, items, isAdmin);
    }

    [HttpGet("Category/{categoryId}/{page}/{items}")]
    public async Task<CategoryBooksVM> ByCategoryIdAsync(Guid categoryId, int page, int items)
    {
        var result = await _service.ByCategoryIdAsync(categoryId, page, items);
        var booksVM = _mapper.Map<List<BookVM>>(result.Items);

        return new CategoryBooksVM()
        {
            Page = page,
            ItemsPerPage = items,
            TotalItems = result.TotalItems,
            PhysicalBooksCount = result.PhysicalBooksCount,
            EbooksCount = result.EbooksCount,
            Items = booksVM
        };
    }

    [HttpGet("CategoryTree/{categoryId}/{page}/{items}")]
    public async Task<CategoryBooksVM> ByCategoryTreeIdAsync(Guid categoryId, int page, int items)
    {
        var result = await _service.ByCategoryTreeIdAsync(categoryId, page, items);
        var booksVM = _mapper.Map<List<BookVM>>(result.Items);

        return new CategoryBooksVM()
        {
            Page = page,
            ItemsPerPage = items,
            TotalItems = result.TotalItems,
            PhysicalBooksCount = result.PhysicalBooksCount,
            EbooksCount = result.EbooksCount,
            Items = booksVM
        };
    }

    #endregion Busca e navegação

    #region Admin

    [HttpGet("Admin")]
    [Authorize("Bearer")]
    [AuthorizationFilter(Permissions.Permission.DonateBook)]
    public async Task<AdminBooksPagedVM> GetAdminBooksAsync(
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 24,
        [FromQuery] string? search = null,
        [FromQuery] string? status = null,
        [FromQuery] string? bucket = null,
        [FromQuery] string? type = null,
        [FromQuery] Guid? bookId = null)
    {
        var books = await _service.GetAdminBooksAsync(page, pageSize, search, status, bucket, type, bookId);

        var items = _mapper.Map<List<BookVMAdm>>(books.Items);
        for (var index = 0; index < books.Items.Count; index++)
            items[index].MaxRequestsPerBook = BookRequestLimit.GetEffective(books.Items[index], _configuration);

        return new AdminBooksPagedVM
        {
            Page = books.Page,
            ItemsPerPage = books.ItemsPerPage,
            TotalItems = books.TotalItems,
            Summary = new AdminBooksSummaryVM
            {
                All = books.Summary?.All ?? 0,
                NeedsAction = books.Summary?.NeedsAction ?? 0,
                Shipping = books.Summary?.Shipping ?? 0,
                Physical = books.Summary?.Physical ?? 0,
                Ebooks = books.Summary?.Ebooks ?? 0,
                Finished = books.Summary?.Finished ?? 0,
                Available = books.Summary?.Available ?? 0,
                Scheduled = books.Summary?.Scheduled ?? 0
            },
            Items = items
        };
    }

    #endregion Admin

    #region Solicitações

    // TODO: método deprecado. Remover depois que todos usarem o novo 'RequestersList'.
    [Obsolete]
    [Authorize("Bearer")]
    [HttpGet("GranteeUsersByBookId/{bookId}")]
    [AuthorizationFilter(Permissions.Permission.DonateBook)]
    public async Task<IList<User>> GetGranteeUsersByBookIdAsync(string bookId) => await _bookUserService.GetGranteeUsersByBookIdAsync(new Guid(bookId));

    [Authorize("Bearer")]
    [HttpGet("RequestersList/{bookId}")]
    public async Task<IActionResult> GetRequestersListAsync(Guid bookId)
    {
        if (!await _IsBookOwnerAsync(bookId)) return Unauthorized();

        var requesters = await _bookUserService.GetRequestersListAsync(bookId);
        var requestersVM = _mapper.Map<List<RequestersListVM>>(requesters);

        return Ok(requestersVM);
    }

    [Authorize("Bearer")]
    [HttpPost("Request")]
    [ProducesResponseType(typeof(Result), 200)]
    public async Task<IActionResult> RequestBookAsync([FromBody] RequestBookVM requestBookVM)
    {
        User? user = await GetUserAsync();
        if (user == null)
            return Unauthorized();

        if (!_IsAdmin(user) && !user.EmailConfirmed)
            throw new ShareBookException(ShareBookException.Error.Forbidden, "Confirme seu e-mail antes de solicitar um livro.");

        if (await _IsDonatorAsync(requestBookVM.BookId, user) && !_IsAdmin(user)) //Permitido solicitar o próprio livro somente para Admin
            throw new ShareBookException("Não é possível solicitar este livro porque ele foi cadastrado por você.");

        await _bookUserService.InsertAsync(requestBookVM.BookId, requestBookVM.Reason ?? string.Empty);
        return Ok(new Result { SuccessMessage = "Solicitação realizada com sucesso!" });
    }

    [HttpPost("CancelRequest/{requestId}")]
    [Authorize("Bearer")]
    public async Task<IActionResult> CancelRequestAsync(Guid requestId)
    {
        var request = await _bookUserService.GetRequestAsync(requestId);

        if (request == null)
            return NotFound();

        var user = await GetUserAsync();
        if (user == null)
            return Unauthorized();

        if (request.UserId != user.Id)
            return Forbid();

        bool success = await _bookUserService.CancelRequestAsync(request);
        if (!success)
            return BadRequest();

        return Ok(new Result("Solicitação cancelada."));
    }

    [Authorize("Bearer")]
    [HttpGet("Requested/{bookId}")]
    public async Task<Result> RequestedAsync(Guid bookId)
    {
        var result = new Result
        {
            Value = new { bookRequested = await _service.UserRequestedBookAsync(bookId) },
        };

        return result;
    }

    [Authorize("Bearer")]
    [HttpGet("MyRequests/{page}/{items}")]
    public async Task<PagedList<MyBookRequestVM>> MyRequestsAsync(int page, int items)
    {
        var donation = await _bookUserService.GetRequestsByUserAsync(page, items);
        var myBooksRequestsVM = _mapper.Map<List<MyBookRequestVM>>(donation.Items);

        return new PagedList<MyBookRequestVM>()
        {
            Page = page,
            TotalItems = donation.TotalItems,
            ItemsPerPage = items,
            Items = myBooksRequestsVM
        };
    }

    [Authorize("Bearer")]
    [HttpGet("MyDownloadsSummary")]
    public async Task<MyEbookDownloadsSummaryVM> MyDownloadsSummaryAsync()
    {
        var userId = _currentUserAccessor.RequireUserId();
        var downloadedEbooks = await _bookDownloadEventService.GetDistinctDownloadedEbooksAsync(userId);
        return new MyEbookDownloadsSummaryVM
        {
            BooksDownloaded = await _bookDownloadEventService.GetDistinctDownloadedBooksCountAsync(userId),
            Items = downloadedEbooks.Select(book => new MyDownloadedEbookVM
            {
                Id = book.Id,
                Title = book.Title,
                Author = book.Author,
                Slug = book.Slug,
                ImageSlug = book.ImageSlug,
                ImageVersion = book.ImageVersion
            }).ToList()
        };
    }

    #endregion Solicitações

    #region Minhas doações

    [Authorize("Bearer")]
    [HttpGet("MyDonations")]
    public async Task<IList<BookVMAdm>> MyDonationsAsync()
    {
        Guid userId = _currentUserAccessor.RequireUserId();
        var donations = await _service.GetUserDonationsAsync(userId);
        return MapDonationsWithRequestLimit(donations);
    }

    [Authorize("Bearer")]
    [HttpGet("MyDonationsPaged")]
    public async Task<UserDonationsPagedVM> MyDonationsPagedAsync(
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 24,
        [FromQuery] string? search = null,
        [FromQuery] string? bucket = null)
    {
        Guid userId = _currentUserAccessor.RequireUserId();
        var donations = await _service.GetUserDonationsAsync(userId, page, pageSize, search, bucket);

        return new UserDonationsPagedVM
        {
            Page = donations.Page,
            ItemsPerPage = donations.ItemsPerPage,
            TotalItems = donations.TotalItems,
            Summary = new UserDonationsSummaryVM
            {
                WaitingDecision = donations.Summary?.WaitingDecision ?? 0,
                WaitingSend = donations.Summary?.WaitingSend ?? 0,
                Finished = donations.Summary?.Finished ?? 0,
                EbookDownloadsTotal = donations.Summary?.EbookDownloadsTotal ?? 0
            },
            Items = MapDonationsWithRequestLimit(donations.Items)
        };
    }

    private List<BookVMAdm> MapDonationsWithRequestLimit(IList<Book> donations)
    {
        var items = _mapper.Map<List<BookVMAdm>>(donations);
        for (var index = 0; index < donations.Count; index++)
            items[index].MaxRequestsPerBook = BookRequestLimit.GetEffective(donations[index], _configuration);

        return items;
    }

    #endregion Minhas doações

    #region Copyright e download de e-book

    [HttpPost("ReportCopyright/{slug}")]
    [AllowAnonymous]
    [EnableRateLimiting(ApiRateLimitPolicies.ReportCopyright)]
    [ProducesResponseType(typeof(Result), 200)]
    public async Task<IActionResult> ReportCopyrightAsync(string slug, [FromBody] ReportCopyrightVM request)
    {
        var captchaResult = await _recaptchaService.ValidateAsync(request.RecaptchaReactive ?? string.Empty);
        if (!captchaResult.Success)
            return BadRequest(captchaResult);

        await _service.ReportCopyrightAsync(slug);
        return Ok(new Result("Report enviado. Obrigado pela colaboração."));
    }

    [HttpGet("DownloadEBook/{slug}")]
    [AllowAnonymous]
    [Throttle(Name = "DownloadEBook", Seconds = 5, VaryByIp = false, LogBlockedAttempts = true,
        Message = "Muitos downloads em sequência. Tente novamente em alguns segundos.")]
    [ProducesResponseType(typeof(FileContentResult), 200)]
    [ProducesResponseType(302)]
    [ProducesResponseType(404)]
    [ProducesResponseType(429)]
    public async Task<IActionResult> DownloadEBookAsync(string slug)
    {
        var book = await _service.BySlugAsync(slug);

        if (book == null)
            return NotFound(new { message = "Livro não encontrado." });

        if (!book.IsEbook())
            return BadRequest(new { message = "Este livro não é um livro digital." });

        if (book.Status == BookStatus.Canceled)
            return StatusCode(410, new { message = "Este livro digital não está mais disponível." });

        if (string.IsNullOrEmpty(book.EBookPdfPath))
            return NotFound(new { message = "PDF do livro digital não disponível." });

        var downloadUrl = await _ebookService.GetPdfDownloadUrlAsync(book);
        if (!string.IsNullOrEmpty(downloadUrl))
        {
            var rateLimitResult = _ebookDownloadRateLimiter.TryAcquire(
                HttpContext.Connection.RemoteIpAddress ?? IPAddress.None);

            LogRateLimitOutcome(book, slug, rateLimitResult);

            if (!rateLimitResult.IsAllowed)
                return DailyDownloadLimitExceeded(rateLimitResult);

            var userId = await TryGetAuthenticatedUserIdAsync();
            await _bookDownloadEventService.RecordAsync(book.Id, userId, BookDownloadEventSource.Live);
            await _service.IncrementDownloadCountAsync(book.Id);
            return Redirect(downloadUrl);
        }

        // Storage local (retrocompatibilidade com livros cadastrados antes da migração)
        var basePath = Path.GetFullPath(Path.Combine(
            AppDomain.CurrentDomain.BaseDirectory,
            "wwwroot",
            "EbookPdfs"
        ));

        var pdfPath = Path.GetFullPath(Path.Combine(basePath, book.EBookPdfPath));

        if (!pdfPath.StartsWith(basePath))
            return BadRequest(new { message = "Caminho de arquivo inválido." });

        if (!System.IO.File.Exists(pdfPath))
            return NotFound(new { message = "Arquivo PDF não encontrado." });

        var localRateLimitResult = _ebookDownloadRateLimiter.TryAcquire(
            HttpContext.Connection.RemoteIpAddress ?? IPAddress.None);

        LogRateLimitOutcome(book, slug, localRateLimitResult);

        if (!localRateLimitResult.IsAllowed)
            return DailyDownloadLimitExceeded(localRateLimitResult);

        var localUserId = await TryGetAuthenticatedUserIdAsync();
        await _bookDownloadEventService.RecordAsync(book.Id, localUserId, BookDownloadEventSource.Live);
        await _service.IncrementDownloadCountAsync(book.Id);

        var pdfBytes = await System.IO.File.ReadAllBytesAsync(pdfPath);
        var fileName = book.GetPdfFileName();
        return File(pdfBytes, "application/pdf", fileName);
    }

    [HttpPost("DownloadEBookUrl/{slug}")]
    [AllowAnonymous]
    [ProducesResponseType(typeof(DownloadEBookUrlVM), 200)]
    [ProducesResponseType(400)]
    [ProducesResponseType(404)]
    [ProducesResponseType(410)]
    [ProducesResponseType(429)]
    public async Task<IActionResult> GetDownloadEBookUrlAsync(string slug)
    {
        var book = await _service.BySlugAsync(slug);

        if (book == null)
            return NotFound(new { message = "Livro não encontrado." });

        if (!book.IsEbook())
            return BadRequest(new { message = "Este livro não é um livro digital." });

        if (book.Status == BookStatus.Canceled)
            return StatusCode(410, new { message = "Este livro digital não está mais disponível." });

        if (string.IsNullOrEmpty(book.EBookPdfPath))
            return NotFound(new { message = "PDF do livro digital não disponível." });

        var downloadUrl = await _ebookService.GetPdfDownloadUrlAsync(book);
        if (string.IsNullOrEmpty(downloadUrl))
        {
            return Ok(new DownloadEBookUrlVM
            {
                Url = $"{Request.Scheme}://{Request.Host}/api/book/DownloadEBook/{Uri.EscapeDataString(slug)}",
                Tracked = false
            });
        }

        var rateLimitResult = _ebookDownloadRateLimiter.TryAcquire(
            HttpContext.Connection.RemoteIpAddress ?? IPAddress.None);

        LogRateLimitOutcome(book, slug, rateLimitResult);

        if (!rateLimitResult.IsAllowed)
            return DailyDownloadLimitExceeded(rateLimitResult);

        var userId = await TryGetAuthenticatedUserIdAsync();
        await _bookDownloadEventService.RecordAsync(book.Id, userId, BookDownloadEventSource.Live);
        await _service.IncrementDownloadCountAsync(book.Id);

        return Ok(new DownloadEBookUrlVM
        {
            Url = downloadUrl,
            Tracked = true
        });
    }

    private async Task<Guid?> TryGetAuthenticatedUserIdAsync()
    {
        var authenticateResult = await HttpContext.AuthenticateAsync(JwtBearerDefaults.AuthenticationScheme);
        if (!authenticateResult.Succeeded)
            return null;

        if (Guid.TryParse(authenticateResult.Principal?.Identity?.Name, out var userId))
            return userId;

        return null;
    }

    private BadRequestObjectResult InvalidImage()
    {
        var result = new Result();
        result.Messages.Add("A imagem enviada é inválida ou está corrompida.");
        return BadRequest(result);
    }

    private ObjectResult ImageProcessingDisabled()
    {
        var result = new Result();
        result.Messages.Add("O envio de imagens está temporariamente indisponível.");
        return StatusCode(StatusCodes.Status503ServiceUnavailable, result);
    }

    private void LogRateLimitOutcome(Book book, string slug, EBookDownloadRateLimitResult rateLimitResult)
    {
        var outcome = rateLimitResult.IsAllowed ? "Allowed" : "BlockedDailyLimit";

        _logger.LogInformation(
            "Download de ebook: {LogsCategory} {Outcome} {Ip} {Slug} {BookId} {Remaining} {RetryAfterSeconds}",
            RateLimitLogging.EBookDownloadCategory, outcome, HttpContext.Connection.RemoteIpAddress,
            slug, book.Id, rateLimitResult.Remaining, rateLimitResult.RetryAfterSeconds);
    }

    private IActionResult DailyDownloadLimitExceeded(
        EBookDownloadRateLimitResult rateLimitResult)
    {
        Response.Headers["Retry-After"] = rateLimitResult.RetryAfterSeconds.ToString();

        return StatusCode(
            (int)HttpStatusCode.TooManyRequests,
            new
            {
                message = "Limite diário de downloads atingido. Tente novamente mais tarde.",
                retryAfterSeconds = rateLimitResult.RetryAfterSeconds
            });
    }

    #endregion Copyright e download de e-book

    #region Helpers privados

    // apenas doador e adm
    private async Task<bool> _IsBookOwnerAsync(Guid bookId)
    {
        User? user = await GetUserAsync();
        if (user == null)
            return false;

        // Adm
        if (_IsAdmin(user)) return true;

        // Doador
        return await _IsDonatorAsync(bookId, user);
    }

    private async Task<bool> _IsDonatorAsync(Guid bookId, User user)
    {
        if (user == null || user.Id == Guid.Empty) return false;
        Book? book = await _service.GetBookWithAllUsersAsync(bookId);
        if (book == null || book.Id == Guid.Empty) return false;

        return book.UserId == user.Id;
    }

    private async Task<User?> GetUserAsync()
    {
        var userId = _currentUserAccessor.RequireUserId();
        return await _userService.FindAsync(userId);
    }

    private bool _IsAdmin(User user)
    {
        if (user == null || user?.Profile == null) return false;
        return user.Profile.Equals(Domain.Enums.Profile.Administrator);
    }

    // doador, adm e ganhador
    private async Task<bool> _IsBookMainUserAsync(Guid bookId)
    {
        if (await _IsBookOwnerAsync(bookId))
            return true;

        var userId = _currentUserAccessor.RequireUserId();
        var book = await _service.GetBookWithAllUsersAsync(bookId);
        if (book == null)
            return false;

        // Ganhador
        if (book.WinnerUsers().Any(winner => winner.Id == userId)) return true;

        return false;
    }

    private async Task<User?> GetSessionUserAsync()
    {
        var userId = _currentUserAccessor.RequireUserId();
        return await _userService.FindAsync(userId);
    }

    #endregion Helpers privados
}
