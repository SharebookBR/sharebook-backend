using FluentValidation;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using ShareBook.Domain;
using ShareBook.Domain.Common;
using ShareBook.Domain.DTOs;
using ShareBook.Domain.Enums;
using ShareBook.Domain.Exceptions;
using ShareBook.Helper;
using ShareBook.Helper.Extensions;
using ShareBook.Helper.Image;
using ShareBook.Repository;
using ShareBook.Repository.UoW;
using ShareBook.Service.AwsSqs;
using ShareBook.Service.AwsSqs.Dto;
using ShareBook.Service.EBook;
using ShareBook.Service.Generic;
using ShareBook.Service.Upload;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Threading;
using System.Threading.Tasks;

namespace ShareBook.Service;

public partial class BookService(IBookRepository bookRepository,
            ApplicationDbContext context,
            IUnitOfWork unitOfWork, IValidator<Book> validator,
            IUploadService uploadService, IBooksEmailService booksEmailService, IConfiguration configuration,
            NewBookQueue newBookQueue, IEBookService ebookService, ICategoryRepository categoryRepository,
            TimeProvider timeProvider, ICurrentUserAccessor currentUserAccessor, ITagService tagService,
            IBookUsersEmailService? bookUsersEmailService = null,
            IMemoryCache? memoryCache = null) : BaseService<Book>(context, unitOfWork, validator), IBookService
{
    private const int MaxSlugInsertAttempts = 5;
    private readonly ApplicationDbContext _context = context;
    private readonly IUploadService _uploadService = uploadService;
    private readonly IBookRepository _bookRepository = bookRepository;
    private readonly IBooksEmailService _booksEmailService = booksEmailService;
    private readonly IConfiguration _configuration = configuration;
    private readonly IEBookService _ebookService = ebookService;
    private readonly ICategoryRepository _categoryRepository = categoryRepository;
    private readonly TimeProvider _timeProvider = timeProvider;
    private readonly ICurrentUserAccessor _currentUserAccessor = currentUserAccessor;
    private readonly ITagService _tagService = tagService;
    private readonly IBookUsersEmailService? _bookUsersEmailService = bookUsersEmailService;
    private readonly IMemoryCache? _memoryCache = memoryCache;

    private readonly NewBookQueue _newBookQueue = newBookQueue;

    public async Task<bool> IsFirstBookForUserAsync(Guid userId) =>
        !await _repository.AnyAsync(book => book.UserId == userId);

    private async Task<Book> PersistBookUpdateAsync(Book entity)
    {
        _context.Update(entity);

        // imagem e slug são opcionais em alguns fluxos de update; se vierem nulos,
        // não sobrescrevemos o valor já persistido.
        if (entity.ImageSlug == null)
            _context.Entry(entity).Property(x => x.ImageSlug).IsModified = false;

        if (entity.Slug == null)
            _context.Entry(entity).Property(x => x.Slug).IsModified = false;

        _context.Entry(entity).Property(x => x.UserId).IsModified = false;

        await _context.SaveChangesAsync();

        return entity;
    }

    private static bool IsUniqueSlugViolation(Exception exception)
    {
        for (var current = exception; current != null; current = current.InnerException)
        {
            if (current is Npgsql.PostgresException postgresException
                && postgresException.SqlState == Npgsql.PostgresErrorCodes.UniqueViolation
                && postgresException.ConstraintName == "UX_Books_Slug")
            {
                return true;
            }

            if (current is Microsoft.Data.Sqlite.SqliteException sqliteException
                && sqliteException.SqliteErrorCode == 19
                && sqliteException.Message.Contains("Books.Slug", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    public async Task SwapSlugsAsync(Guid firstBookId, Guid secondBookId, string? firstSlug = null, string? secondSlug = null)
    {
        if (firstBookId == Guid.Empty || secondBookId == Guid.Empty)
            throw new ShareBookException("Informe os dois livros para trocar os slugs.");

        if (firstBookId == secondBookId)
            throw new ShareBookException("A troca de slug exige dois livros diferentes.");

        await _unitOfWork.BeginTransactionAsync(System.Data.IsolationLevel.Serializable);
        try
        {
            var firstBook = await _repository.FindAsync(firstBookId)
                ?? await FindBySlugForSwapAsync(firstSlug);
            var secondBook = await _repository.FindAsync(secondBookId)
                ?? await FindBySlugForSwapAsync(secondSlug);

            if (firstBook == null || secondBook == null)
                throw new ShareBookException(ShareBookException.Error.NotFound);

            if (string.IsNullOrWhiteSpace(firstBook.Slug) || string.IsNullOrWhiteSpace(secondBook.Slug))
                throw new ShareBookException("Os dois livros precisam ter slug para a troca.");

            if (firstBook.Slug.Equals(secondBook.Slug, StringComparison.OrdinalIgnoreCase))
                throw new ShareBookException("Os dois livros já usam o mesmo slug.");

            await SwapTrackedBookSlugsAsync(firstBook, secondBook);

            await _unitOfWork.CommitAsync();
        }
        catch
        {
            await _unitOfWork.RollbackAsync();
            throw;
        }
    }

    private Task<Book?> FindBySlugForSwapAsync(string? slug)
    {
        if (string.IsNullOrWhiteSpace(slug))
            return Task.FromResult<Book?>(null);

        return _context.Books.SingleOrDefaultAsync(book => book.Slug == slug);
    }

    private async Task SwapTrackedBookSlugsAsync(Book firstBook, Book secondBook)
    {
        var firstCurrentSlug = firstBook.Slug!;
        var secondCurrentSlug = secondBook.Slug!;

        // O índice de slug é único e imediato. O valor temporário libera o slug
        // do primeiro livro antes de atribuí-lo ao segundo, sem tocar nos demais campos.
        firstBook.Slug = $"slug-swap-{Guid.NewGuid():N}";
        await _context.SaveChangesAsync();

        secondBook.Slug = firstCurrentSlug;
        await _context.SaveChangesAsync();

        firstBook.Slug = secondCurrentSlug;
        await _context.SaveChangesAsync();
    }

    public override async Task<PagedList<Book>> GetAsync<TKey>(
        Expression<Func<Book, bool>> filter,
        Expression<Func<Book, TKey>> order,
        int page,
        int itemsPerPage,
        bool descending = false)
    {
        var skip = (page - 1) * itemsPerPage;
        var query = _repository.Get().Where(filter);
        var total = await query.CountAsync();
        var orderedQuery = descending
            ? query.Include(x => x.BookUsers).Include(x => x.User).OrderByDescending(order)
            : query.Include(x => x.BookUsers).Include(x => x.User).OrderBy(order);

        var result = await orderedQuery
            .Skip(skip)
            .Take(itemsPerPage)
            .ToListAsync();

        return new PagedList<Book>()
        {
            Page = page,
            ItemsPerPage = itemsPerPage,
            TotalItems = total,
            Items = result
        };
    }

    public async Task ApproveAsync(Guid bookId, DateTime? chooseDate = null, DateOnly? releaseDate = null)
    {
        var daysInShowcase = int.Parse(_configuration["SharebookSettings:DaysInShowcase"]!);

        var book = await _repository.Get().Include(b => b.Category).FirstOrDefaultAsync(b => b.Id == bookId);
        if (book == null)
            throw new ShareBookException(ShareBookException.Error.NotFound);

        var nowUtc = _timeProvider.GetUtcNow().UtcDateTime;
        var isScheduled = releaseDate.HasValue && releaseDate.Value > TodaySaoPaulo();

        await _unitOfWork.BeginTransactionAsync(System.Data.IsolationLevel.Serializable);
        try
        {
            book.ApprovedAt = nowUtc;

            if (isScheduled)
            {
                // Para livro físico, a data de escolha informada pelo admin tem prioridade; sem ela,
                // nasce com o calendário do lançamento. Livro digital não tem etapa de escolha.
                book.Status = BookStatus.Scheduled;
                book.ReleaseDate = releaseDate;
                book.ChooseDate = book.IsEbook()
                    ? null
                    : chooseDate?.Date ?? DecisionDateForMonthlyRelease(releaseDate.Value);

                await PromoteCopyToPrimarySlugAsync(book);
                await PersistBookUpdateAsync(book);
                await _unitOfWork.CommitAsync();
                return;
            }

            book.Status = BookStatus.Available;
            book.ReleaseDate = null;
            book.ChooseDate = book.IsEbook()
                ? null
                : chooseDate?.Date ?? DateTime.Today.AddDays(daysInShowcase);

            await PromoteCopyToPrimarySlugAsync(book);
            await PersistBookUpdateAsync(book);
            await _unitOfWork.CommitAsync();
        }
        catch
        {
            await _unitOfWork.RollbackAsync();
            throw;
        }

        await NotifyBookAvailableAsync(book);
    }

    private async Task PromoteCopyToPrimarySlugAsync(Book approvedBook)
    {
        if (!TryGetPrimarySlug(approvedBook.Slug, out var primarySlug))
            return;

        var currentPrimaryBook = await _context.Books
            .SingleOrDefaultAsync(book => book.Slug == primarySlug);
        if (currentPrimaryBook == null)
            return;

        // "Em breve" não pode esconder uma cópia que já pode ser solicitada.
        if (approvedBook.Status == BookStatus.Scheduled && currentPrimaryBook.Status == BookStatus.Available)
            return;

        await SwapTrackedBookSlugsAsync(approvedBook, currentPrimaryBook);
    }

    private static bool TryGetPrimarySlug(string? slug, out string primarySlug)
    {
        primarySlug = string.Empty;
        if (string.IsNullOrWhiteSpace(slug))
            return false;

        var copyMarker = slug.LastIndexOf("_copy", StringComparison.Ordinal);
        if (copyMarker <= 0)
            return false;

        var copyNumber = slug[(copyMarker + "_copy".Length)..];
        if (!int.TryParse(copyNumber, out var parsedCopyNumber) || parsedCopyNumber < 1)
            return false;

        primarySlug = slug[..copyMarker];
        return true;
    }

    public async Task RejectPendingDonationAsync(Guid bookId, string reason, string rejectedBy)
    {
        var normalizedReason = reason?.Trim();
        if (string.IsNullOrWhiteSpace(normalizedReason))
            throw new ShareBookException("Informe a mensagem que será enviada à pessoa doadora.");

        var book = await _repository.Get()
            .Include(b => b.User)
            .FirstOrDefaultAsync(b => b.Id == bookId);
        if (book == null)
            throw new ShareBookException(ShareBookException.Error.NotFound);

        if (book.Status != BookStatus.WaitingApproval)
            throw new ShareBookException("Só é possível reprovar uma doação que esteja aguardando aprovação.");

        book.Status = BookStatus.Canceled;
        book.ChooseDate = null;
        book.ReleaseDate = null;

        var localTime = DateTimeHelper.ConvertDateTimeSaoPaulo(_timeProvider.GetUtcNow().UtcDateTime);
        var auditEntry = $"{localTime:dd/MM/yyyy HH:mm} — Reprovado por {rejectedBy}: {normalizedReason}";
        book.AdminNotes = string.IsNullOrWhiteSpace(book.AdminNotes)
            ? auditEntry
            : $"{book.AdminNotes}\n{auditEntry}";

        await PersistBookUpdateAsync(book);
        await _booksEmailService.SendEmailBookRejectedAsync(book, normalizedReason);
    }

    public async Task<IList<Book>> ReleaseDueScheduledBooksAsync()
    {
        var today = TodaySaoPaulo();

        var due = await _repository.Get()
            .Include(b => b.Category)
            .Where(b => b.Status == BookStatus.Scheduled && b.ReleaseDate != null && b.ReleaseDate <= today)
            .ToListAsync();

        foreach (var book in due)
        {
            var releaseDate = book.ReleaseDate!.Value;
            book.Status = BookStatus.Available;
            book.ReleaseDate = null;
            // ApprovedAt passa a marcar a publicação: o digest diário de novos livros usa esse campo.
            book.ApprovedAt = _timeProvider.GetUtcNow().UtcDateTime;
            // O calendário editorial mensal só vale para livro físico. Usar a data agendada
            // (e não "hoje") preserva o ciclo correto se o job recuperar uma liberação atrasada.
            if (!book.IsEbook())
                book.ChooseDate ??= DecisionDateForMonthlyRelease(releaseDate);
            await PersistBookUpdateAsync(book);

            await NotifyBookAvailableAsync(book);
        }

        return due;
    }

    private DateOnly TodaySaoPaulo()
        => DateOnly.FromDateTime(DateTimeHelper.ConvertDateTimeSaoPaulo(_timeProvider.GetUtcNow().UtcDateTime));

    private static DateTime DecisionDateForMonthlyRelease(DateOnly releaseDate)
        => DateTime.SpecifyKind(
            releaseDate.AddMonths(1).ToDateTime(TimeOnly.MinValue),
            DateTimeKind.Utc);

    private async Task NotifyBookAvailableAsync(Book book)
    {
        // notifica o doador
        await _booksEmailService.SendEmailBookApprovedAsync(book);

        // notifica possíveis interessados.
        await _newBookQueue.SendMessageAsync(new NewBookBody
        {
            BookId = book.Id,
            BookTitle = book.Title,
            CategoryId = book.CategoryId
        });
    }

    public async Task MarkAsDeliveredAsync(Guid bookId)
    {
        var book = await _repository.FindAsync(bookId);
        if (book == null)
            throw new ShareBookException(ShareBookException.Error.NotFound);

        book.Status = BookStatus.Received;
        await PersistBookUpdateAsync(book);
    }

    public async Task ReceivedAsync(Guid bookId, Guid winnerUserId)
    {
        var book = await _repository.Get().Include(f => f.BookUsers)
            .ThenInclude(bu => bu.User)
            .FirstOrDefaultAsync(f => f.Id == bookId);

        if (book == null)
            throw new ShareBookException(ShareBookException.Error.NotFound);

        // Verifica se o usuario é realmente o ganhador do livro
        var winner = book.WinnerUser();
        if (winner == null || winner.Id != winnerUserId)
            throw new ShareBookException(ShareBookException.Error.Forbidden);

        book.Status = BookStatus.Received;
        await PersistBookUpdateAsync(book);

        await _booksEmailService.SendEmailBookReceivedAsync(book);
    }

    public async Task UpdateBookStatusAsync(Guid bookId, BookStatus bookStatus)
    {
        var book = await _repository.FindAsync(bookId);
        if (book == null)
            throw new ShareBookException(ShareBookException.Error.NotFound);

        book.Status = bookStatus;
        await PersistBookUpdateAsync(book);
    }

    public IList<dynamic> FreightOptions()
    {
        var enumValues = new List<dynamic>();
        foreach (FreightOption freightOption in Enum.GetValues(typeof(FreightOption)))
        {
            enumValues.Add(new
            {
                Value = freightOption.ToString(),
                Text = freightOption.Description()
            });
        }
        return enumValues;
    }

    private IList<Book> SetImageUrls(IList<Book> books)
    {
        return books.Select(book =>
        {
            SetImageUrls(book);
            return book;
        }).ToList();
    }

    private void SetImageUrls(Book book)
    {
        // ImageSlug é opcional no domínio (nem todo fluxo tem imagem persistida ainda),
        // mas os dois métodos abaixo só são chamados após o book já ter uma imagem/slug definidos.
        book.ImageUrl = _uploadService.GetImageUrl(book.ImageSlug ?? string.Empty, "Books", book.ImageVersion);
        book.ThumbnailUrl = _uploadService.GetBookThumbnailUrl(book.ImageSlug ?? string.Empty, book.ImageVersion);
    }

    private bool IsLeafCategory(Guid categoryId)
    {
        var hasChildren = _categoryRepository
            .Get()
            .Any(c => c.ParentCategoryId == categoryId);

        return !hasChildren;
    }

    public async Task<IList<Book>> GetAllAsync(int page, int items)
        => await _repository.Get()
            .Include(b => b.User)
            .Include(b => b.BookUsers)
            .OrderBy(b => b.Id)
            .Skip((page - 1) * items)
            .Take(items).ToListAsync();

    public override async Task<Book?> FindAsync(object keyValue)
    {
        var result = await _repository.Get()
            .Include(b => b.User)
            .ThenInclude(u => u!.Address)
            .Include(b => b.Category)
            .Where(b => b.Id == (Guid)keyValue)
            .FirstOrDefaultAsync();

        if (result == null)
            throw new ShareBookException(ShareBookException.Error.NotFound);

        SetImageUrls(result);

        return result;
    }

    public override async Task<Result<Book>> InsertAsync(Book entity)
    {
        entity.UserId = _currentUserAccessor.RequireUserId();

        if (entity.IsEbook())
            entity.ChooseDate = null;

        var result = await ValidateAsync(entity);
        if (result.Success)
        {
            var isLeafCategory = IsLeafCategory(entity.CategoryId);
            if (!isLeafCategory)
            {
                result.Messages.Add("Selecione uma subcategoria final (categoria folha). Categorias-pai não são permitidas para cadastro.");
                return result;
            }
        }

        if (result.Success && entity.IsEbook())
        {
            var isDuplicate = await _repository.AnyAsync(b =>
                b.Type == BookType.Eletronic &&
                b.Title.ToLower().Trim() == entity.Title.ToLower().Trim() &&
                b.Author.ToLower().Trim() == entity.Author.ToLower().Trim());

            if (isDuplicate)
            {
                result.Messages.Add("Já existe um e-book com este título e autor no catálogo.");
                return result;
            }
        }

        if (result.Success)
        {
            for (var attempt = 1; attempt <= MaxSlugInsertAttempts; attempt++)
            {
                entity.Slug = await GetAvailableSlugAsync(entity.Title);
                // ImageName é obrigatório no Insert (BookValidator.ImageName.NotEmpty()), então result.Success
                // já garante que não é nulo/vazio neste ponto.
                entity.ImageSlug = ImageHelper.FormatImageName(entity.ImageName!, entity.Slug!);

                var uploadedPdf = entity.HasPdfToUpload();
                if (uploadedPdf)
                    entity.EBookPdfPath = await _ebookService.UploadPdfAsync(entity);

                try
                {
                    result.Value = await _repository.InsertAsync(entity);
                    break;
                }
                catch (Exception exception) when (IsUniqueSlugViolation(exception) && attempt < MaxSlugInsertAttempts)
                {
                    _context.Entry(entity).State = EntityState.Detached;
                    await DeleteUploadedPdfAfterSlugConflictAsync(entity, uploadedPdf);
                }
                catch (Exception exception) when (IsUniqueSlugViolation(exception))
                {
                    _context.Entry(entity).State = EntityState.Detached;
                    await DeleteUploadedPdfAfterSlugConflictAsync(entity, uploadedPdf);
                    throw new DuplicateBookSlugException(entity.Slug, exception);
                }
            }

            // ImageBytes é obrigatório no Insert (BookValidator.ImageBytes.NotEmpty()).
            await _uploadService.UploadImageAsync(entity.ImageBytes!, entity.ImageSlug!, "Books");
            SetImageUrls(result.Value!);

            result.Value!.ImageBytes = null;
            result.Value.PdfBytes = null;

            // Atribuição mecânica de tags (determinística, sem IA). Best-effort:
            // uma falha aqui não pode impedir o cadastro do livro.
            try
            {
                await _tagService.ApplyMechanicalTagsAsync(result.Value!.Id, entity.Title, entity.Synopsis);
            }
            catch
            {
                // Falha na sugestão mecânica de tags não bloqueia a criação do livro.
            }

            await _booksEmailService.SendEmailNewBookInsertedAsync(entity);
        }
        return result;
    }

    public override async Task<Result> DeleteAsync(params object[] keyValues)
    {
        var book = await _repository.FindAsync(keyValues);
        if (book == null)
            throw new ShareBookException(ShareBookException.Error.NotFound);

        if (!string.IsNullOrWhiteSpace(book.ImageSlug))
        {
            try
            {
                await _uploadService.DeleteFileIfExistsAsync(book.ImageSlug, "Books");
            }
            catch
            {
                // limpeza de arquivo não deve bloquear remoção do registro no banco
            }
        }

        if (book.IsEbook() && !string.IsNullOrWhiteSpace(book.EBookPdfPath))
        {
            try
            {
                await _ebookService.DeletePdfAsync(book);
            }
            catch
            {
                // limpeza de arquivo não deve bloquear remoção do registro no banco
            }
        }

        return await base.DeleteAsync(keyValues);
    }

    public override async Task<Result<Book>> UpdateAsync(Book entity)
    {
        Result<Book> result = Validate(entity, x =>
            x.Title,
            x => x.Author,
            x => x.Id);

        var bookId = entity.Id;

        if (!result.Success) return result;

        var isLeafCategory = IsLeafCategory(entity.CategoryId);
        if (!isLeafCategory)
        {
            result.Messages.Add("Selecione uma subcategoria final (categoria folha). Categorias-pai não são permitidas para cadastro.");
            return result;
        }

        //buscar o book no banco para obter um objeto para ser re-hidratado
        var savedBook = await this._repository.FindAsync(bookId);

        if (savedBook == null)
            throw new ShareBookException(ShareBookException.Error.NotFound);

        if (savedBook.IsEbook() && entity.PdfBytes?.Length > 0)
        {
            var previousPdfPath = savedBook.EBookPdfPath;
            savedBook.PdfBytes = entity.PdfBytes;

            _ebookService.Validate(savedBook);
            var uploadedPdfPath = await _ebookService.UploadPdfAsync(savedBook);

            if (!string.IsNullOrWhiteSpace(uploadedPdfPath))
            {
                savedBook.EBookPdfPath = uploadedPdfPath;

                if (!string.IsNullOrWhiteSpace(previousPdfPath)
                    && !ArePdfPathsEquivalent(previousPdfPath, uploadedPdfPath))
                {
                    await _ebookService.DeletePdfAsync(new Book
                    {
                        EBookPdfPath = previousPdfPath
                    });
                }
            }
        }

        //imagem eh opcional no update
        if (!string.IsNullOrEmpty(entity.ImageName) && entity.ImageBytes?.Length > 0)
        {
            entity.ImageSlug = ImageHelper.FormatImageName(entity.ImageName, savedBook.Slug ?? string.Empty);

            await _uploadService.UploadImageAsync(entity.ImageBytes, entity.ImageSlug, "Books");

            if (!string.IsNullOrWhiteSpace(savedBook.ImageSlug)
                && !savedBook.ImageSlug.Equals(entity.ImageSlug, StringComparison.OrdinalIgnoreCase))
            {
                await _uploadService.DeleteReplacedImageAsync(
                    savedBook.ImageSlug,
                    entity.ImageSlug,
                    "Books");
            }

            savedBook.ImageVersion++;
        }

        //preparar o book para atualização
        savedBook.Author = entity.Author;
        savedBook.FreightOption = entity.FreightOption;
        savedBook.Author = entity.Author;

        // Imagem é opcional no update e o UpdateBookVM não carrega ImageSlug.
        // Copiar cegamente apagava a capa de quem só quis editar texto.
        if (!string.IsNullOrWhiteSpace(entity.ImageSlug))
            savedBook.ImageSlug = entity.ImageSlug;

        savedBook.Title = entity.Title;
        savedBook.CategoryId = entity.CategoryId;

        savedBook.Synopsis = entity.Synopsis;
        savedBook.TrackingNumber = entity.TrackingNumber;
        savedBook.ChooseDate = savedBook.IsEbook()
            ? null
            : entity.ChooseDate?.Date;
        savedBook.MaxRequestsOverride = savedBook.IsEbook()
            ? null
            : entity.MaxRequestsOverride;

        var reachedMaxRequests = await ApplyMaxRequestsOverrideAsync(savedBook);

        result.Value = await PersistBookUpdateAsync(savedBook);
        result.Value!.ImageBytes = null;
        result.Value.PdfBytes = null;
        SetImageUrls(result.Value);

        if (reachedMaxRequests && _bookUsersEmailService != null)
            await _bookUsersEmailService.SendEmailMaxRequestsAsync(savedBook);

        return result;
    }

    private async Task<bool> ApplyMaxRequestsOverrideAsync(Book book)
    {
        if (book.IsEbook() || book.Status != BookStatus.Available)
            return false;

        var requestCount = await _context.BookUser.CountAsync(x => x.BookId == book.Id);
        if (requestCount < BookRequestLimit.GetEffective(book, _configuration))
            return false;

        book.Status = BookStatus.AwaitingDonorDecision;
        book.ChooseDate = DateTime.Today.AddDays(1);
        return true;
    }

    public async Task<bool> UserRequestedBookAsync(Guid bookId)
    {
        var userId = _currentUserAccessor.RequireUserId();
        return await _repository.AnyAsync(x =>
                x.Id == bookId &&
                x.BookUsers.Any(y => y.UserId == userId));
    }


    public async Task<IList<Book>> GetBooksChooseDateIsTodayAsync()
    {
        // limite é o dia de hoje.
        DateTime startDateTime = DateTime.Today; //Today at 00:00:00
        DateTime endDateTime = DateTime.Today.AddDays(1).AddTicks(-1); //Today at 23:59:59

        // livros em que o choosedate é hoje.
        var books = await _repository
            .Get().Include(x => x.User).Include(x => x.BookUsers)
            .Where(x =>
                x.ChooseDate >= startDateTime &&
                x.ChooseDate <= endDateTime
            ).ToListAsync();

        return books;
    }

    public async Task<IList<Book>> GetBooksChooseDateIsLateAsync()
    {
        DateTime today = DateTime.Today;

        var booksLate = await _repository
            .Get().Include(x => x.User).Include(x => x.BookUsers)
            .Where(x => x.ChooseDate < today && x.Status == BookStatus.AwaitingDonorDecision)
            .OrderBy(x => x.ChooseDate)
            .ToListAsync();

        return booksLate;
    }

    /// <summary>
    /// Bom para remover o livro da vitrine.
    /// </summary>
    /// <returns></returns>
    public async Task<IList<Book>> GetBooksChooseDateIsTodayOrLateAsync()
    {
        // limite é o dia de hoje.
        DateTime endDateTime = DateTime.Today.AddDays(1).AddTicks(-1); //Today at 23:59:59

        // livros em que o choosedate é hoje.
        var books = await _repository
            .Get().Include(x => x.User).Include(x => x.BookUsers)
            .Where(x =>
                x.ChooseDate <= endDateTime && x.Status == BookStatus.Available
            ).ToListAsync();

        return books;
    }

    public async Task AddAdminNotesAsync(Guid bookId, string adminNotes)
    {
        var book = await _repository.FindAsync(bookId);
        if (book == null)
            throw new ShareBookException(ShareBookException.Error.NotFound);

        var saoPauloNow = DateTimeHelper.ConvertDateTimeSaoPaulo(_timeProvider.GetUtcNow().UtcDateTime);
        var date = saoPauloNow.ToString("dd/MM/yyyy");
        var lineBreak = (string.IsNullOrEmpty(book.AdminNotes)) ? "" : "\n";
        book.AdminNotes += string.Format("{0}{1} - {2}", lineBreak, date, adminNotes);

        await PersistBookUpdateAsync(book);
    }

    public async Task<Book?> GetBookWithAllUsersAsync(Guid bookId)
    {
        return await _repository
            .Get().Include(x => x.User).ThenInclude(u => u!.Address)
            .Include(x => x.BookUsers).ThenInclude(bu => bu.User).ThenInclude(u => u!.Address)
            .Where(x => x.Id == bookId)
            .FirstOrDefaultAsync();
    }

    public async Task RenewChooseDateAsync(Guid bookId)
    {
        var book = await _repository.FindAsync(bookId);
        if (book == null)
            throw new ShareBookException(ShareBookException.Error.NotFound);

        if (!book.MayChooseWinner())
            throw new ShareBookException(ShareBookException.Error.BadRequest, "Aguarde a data de decisão.");

        book.Status = BookStatus.Available;
        book.ChooseDate = _timeProvider.GetUtcNow().UtcDateTime.AddDays(10);
        await PersistBookUpdateAsync(book);

        if (_bookUsersEmailService != null)
        {
            var interestedUsers = await _context.BookUser
                .Include(x => x.User)
                .Where(x => x.BookId == book.Id && x.Status == DonationStatus.WaitingAction)
                .ToListAsync();
            await _bookUsersEmailService.SendEmailDecisionDatePostponedAsync(book, interestedUsers);
        }
    }

    public async Task ReportCopyrightAsync(string slug)
    {
        var book = await BySlugAsync(slug);
        if (book == null)
            throw new ShareBookException(ShareBookException.Error.NotFound);

        if (!book.IsEbook())
            throw new ShareBookException(ShareBookException.Error.BadRequest, "Report de direitos autorais é aplicável apenas a e-books.");

        await _booksEmailService.SendEmailCopyrightReportAsync(book);
    }

    public async Task IncrementDownloadCountAsync(Guid bookId)
    {
        var book = await _repository.FindAsync(bookId);
        if (book == null)
            throw new ShareBookException(ShareBookException.Error.NotFound);

        book.DownloadCount++;
        await PersistBookUpdateAsync(book);
    }

    #region Private

    private static bool ArePdfPathsEquivalent(string firstPath, string secondPath)
    {
        static string Normalize(string path)
        {
            var normalized = path.Trim().Replace('\\', '/').TrimStart('/');
            return normalized.Contains('/') ? normalized : $"ebooks/{normalized}";
        }

        return string.Equals(Normalize(firstPath), Normalize(secondPath), StringComparison.OrdinalIgnoreCase);
    }

    private async Task<string> GetAvailableSlugAsync(string title)
    {
        var baseSlug = title.GenerateSlug();
        var existingSlugs = await _bookRepository.GetSlugsStartingWithAsync(baseSlug);

        return baseSlug.NextAvailableCopySlug(existingSlugs);
    }

    private async Task DeleteUploadedPdfAfterSlugConflictAsync(Book entity, bool uploadedPdf)
    {
        if (!uploadedPdf || string.IsNullOrWhiteSpace(entity.EBookPdfPath))
            return;

        try
        {
            await _ebookService.DeletePdfAsync(entity);
        }
        catch
        {
            // A disputa de slug não deve impedir a nova tentativa de persistência.
        }
        finally
        {
            entity.EBookPdfPath = null;
        }
    }

    #endregion Private
}
