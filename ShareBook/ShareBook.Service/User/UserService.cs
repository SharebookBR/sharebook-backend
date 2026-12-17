using AutoMapper;
using FluentValidation;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using ShareBook.Domain;
using ShareBook.Domain.Common;
using ShareBook.Domain.DTOs;
using ShareBook.Domain.Enums;
using ShareBook.Domain.Exceptions;
using ShareBook.Helper.Crypto;
using ShareBook.Repository;
using ShareBook.Repository.Repository;
using ShareBook.Repository.UoW;
using ShareBook.Service.Generic;
using ShareBook.Service.Onboarding;
using ShareBook.Service.Recaptcha;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace ShareBook.Service;

public class UserService(IUserRepository userRepository, IBookRepository bookRepository,
    ApplicationDbContext context,
    IUnitOfWork unitOfWork,
    IValidator<User> validator,
    IMapper mapper,
    IUserEmailService userEmailService,
    IRecaptchaService recaptchaService, IConfiguration config, TimeProvider timeProvider, ICurrentUserAccessor currentUserAccessor,
    IOnboardingJourneyService onboardingJourneyService) : BaseService<User>(context, unitOfWork, validator), IUserService
{
    private readonly ApplicationDbContext _context = context;
    private readonly IUserRepository _userRepository = userRepository;
    private readonly IBookRepository _bookRepository = bookRepository;
    private readonly IUserEmailService _userEmailService = userEmailService;
    private readonly IRecaptchaService _recaptchaService = recaptchaService;
    private readonly IConfiguration _config = config;
    private readonly TimeProvider _timeProvider = timeProvider;
    private readonly ICurrentUserAccessor _currentUserAccessor = currentUserAccessor;
    private readonly IOnboardingJourneyService _onboardingJourneyService = onboardingJourneyService;

    private readonly IMapper _mapper = mapper;
    private const string DuplicateEmailMessage = "Este e-mail já está cadastrado. Tente entrar ou use \"Esqueci minha senha\" para recuperar o acesso.";
    private const string InvalidCredentialsMessage = "E-mail ou senha inválidos.";
    private const string PasswordRecoveryAcceptedMessage = "Se houver uma conta com este e-mail, enviaremos as instruções para recuperação da senha.";
    private const string EmailConfirmationCodeSentMessage = "Se sua conta ainda precisar de confirmação, enviaremos um código para o seu e-mail.";
    private static readonly TimeSpan EmailConfirmationLifetime = TimeSpan.FromHours(24);

    #region Public

    public async Task<Result<User>> AuthenticationByEmailAndPasswordAsync(User user)
    {
        var result = Validate(user, x => x.Email, x => x.Password);

        if (!result.Success)
            return AuthenticationFailed(result);

        string decryptedPass = user.Password;

        var normalizedEmail = user.Email?.Trim().ToLowerInvariant();
        var foundUser = await _repository.FindAsync(e => e.Email == normalizedEmail);

        if (foundUser == null)
            return AuthenticationFailed(result);
        user = foundUser;

        if (user.IsBruteForceLogin())
            return AuthenticationFailed(result);

        // persiste última tentativa de login ANTES do SUCESSO ou FALHA pra ter métrica de
        // verificação de brute force.
        user.LastLogin = _timeProvider.GetUtcNow().UtcDateTime;
        await _repository.UpdateAsync(user);

        if (!IsValidPassword(user, decryptedPass))
            return AuthenticationFailed(result);

        if (!user.EmailConfirmed)
        {
            result.Messages.Add("Confirme seu e-mail antes de entrar.");
            return result;
        }

        if (!user.Active)
        {
            result.Messages.Add("Usuário com acesso temporariamente suspenso.");
            return result;
        }

        if (!user.ParentAproved)
        {
            result.Messages.Add($"Usuário menor de idade. Aguardando consentimento dos pais. Foi enviado um email para {user.ParentEmail} em {user.CreationDate?.ToString("dd/MM/yyyy")}.");
            return result;
        }

        result.Value = UserCleanup(user);
        return result;
    }

    public async Task<Result<User>> InsertAsync(RegisterUserDTO userDto)
    {
        if (!userDto.AcceptTermOfUse)
        {
            var termsResult = new Result<User>(new FluentValidation.Results.ValidationResult());
            termsResult.Messages.Add("Para criar sua conta, aceite os Termos de Uso.");
            return termsResult;
        }

        User user = _mapper.Map<User>(userDto);
        Result resultRecaptcha = await _recaptchaService.ValidateAsync(userDto.RecaptchaReactive ?? string.Empty);

        var result = await ValidateAsync(user);
        if (!resultRecaptcha.Success && resultRecaptcha.Messages != null)
            result.Messages.AddRange(resultRecaptcha.Messages);

        if (!result.Success)
            return result;

        // Senha forte não é mais obrigatória.
        // Email já validado (result.Success) neste ponto, então é seguro assumir não-nulo.
        user.Email = user.Email.Trim().ToLowerInvariant();

        // Contas anteriores à confirmação obrigatória foram preservadas como confirmadas.
        // Toda conta criada daqui em diante precisa comprovar acesso ao endereço antes do login.
        user.EmailConfirmed = false;

        if (await _repository.AnyAsync(x => x.Email == user.Email))
            throw new ShareBookException(ShareBookException.Error.Conflict, DuplicateEmailMessage);

        // LGPD - CONSENTIMENTO DOS PAIS.
        if (userDto.Age < 12)
            await ParentAprovalStartFlowAsync(userDto, user);

        if (result.Success)
        {
            user = GetUserEncryptedPass(user);
            try
            {
                var insertedUser = await _repository.InsertAsync(user);
                await _onboardingJourneyService.EnrollAsync(insertedUser);
                result.Value = UserCleanup(insertedUser);
            }
            catch (Exception ex) when (DuplicateEmailExceptionDetector.IsDuplicateEmail(ex))
            {
                throw new ShareBookException(ShareBookException.Error.Conflict, DuplicateEmailMessage);
            }
        }
        return result;
    }

    private async Task ParentAprovalStartFlowAsync(RegisterUserDTO userDto, User user)
    {
        user.ParentAproved = false;
        user.ParentHashCodeAproval = Guid.NewGuid().ToString();

        if (string.IsNullOrEmpty(userDto.ParentEmail))
            throw new ShareBookException("Menor de idade. Obrigatório informar o email do pai ou responsável.");

        await _userEmailService.SendEmailRequestParentAprovalAsync(userDto, user);
    }

    public override async Task<Result<User>> UpdateAsync(User user)
    {
        user.Id = _currentUserAccessor.RequireUserId();
        Result<User> result = Validate(user, x =>
           x.Email,
            x => x.Linkedin!,
            x => x.Name,
            x => x.Phone!,
            x => x.Id);

        if (!result.Success) return result;

        var userAux = await _repository.FindAsync(new IncludeList<User>(x => x.Address), user.Id);

        if (userAux == null)
        {
            result.Messages.Add("Usuário não existe.");
            return result;
        }

        if (await _repository.AnyAsync(u => u.Email == user.Email && u.Id != user.Id))
            result.Messages.Add("Email já existe.");

        if (result.Success)
        {
            userAux.Change(user.Email, user.Name, user.Linkedin, user.Instagram, user.Phone, user.AllowSendingEmail);
            userAux.ChangeAddress(user.Address);

            result.Value = UserCleanup(await _repository.UpdateAsync(userAux));
        }

        return result;
    }

    public override async Task<User?> FindAsync(object keyValue)
    {
        var includes = new IncludeList<User>(x => x.Address);
        return await _repository.FindAsync(includes, keyValue);
    }

    public async Task<Result<User>> ValidOldPasswordAndChangeUserPasswordAsync(User user, string newPassword)
    {
        var resultUserAuth = this.AuthenticationByIdAndPassword(user);

        if (resultUserAuth.Success && resultUserAuth.Value != null)
            await ChangeUserPasswordAsync(resultUserAuth.Value, newPassword);

        return resultUserAuth;
    }

    public async Task<Result<User>> ChangeUserPasswordAsync(User user, string newPassword)
    {
        var result = await ValidateAsync(user);

        // Senha forte não é mais obrigatória. Apenas validação de tamanho.
        if (newPassword.Length < 6 || newPassword.Length > 32)
            throw new ShareBookException("A senha deve ter entre 6 e 32 letras.");

        user.ChangePassword(newPassword);
        user = GetUserEncryptedPass(user);
        user = await _userRepository.UpdatePasswordAsync(user);
        result.Value = UserCleanup(user);

        return result;
    }

    public async Task<Result> GenerateHashCodePasswordAndSendEmailToUserAsync(string email)
    {
        var result = new Result();
        var normalizedEmail = email?.Trim().ToLowerInvariant();
        var user = await _repository.FindAsync(e => e.Email == normalizedEmail);

        if (user == null)
        {
            result.SuccessMessage = PasswordRecoveryAcceptedMessage;
            return result;
        }

        user.GenerateHashCodePassword();
        await _repository.UpdateAsync(user);
        await _userEmailService.SendEmailForgotMyPasswordToUserAsync(user);
        result.SuccessMessage = PasswordRecoveryAcceptedMessage;
        return result;
    }

    private static Result<User> AuthenticationFailed(Result<User> result)
    {
        result.Messages.Clear();
        result.Messages.Add(InvalidCredentialsMessage);
        return result;
    }

    public async Task<Result> ConfirmHashCodePasswordAsync(string hashCodePassword)
    {
        var result = new Result();

        var userConfirmedHashCodePassword = await _repository.FindAsync(e => e.HashCodePassword != null && e.HashCodePassword.Equals(hashCodePassword));

        if (userConfirmedHashCodePassword == null)
            result.Messages.Add("Hash code não encontrado.");
        else if (result.Success && !userConfirmedHashCodePassword.HashCodePasswordIsValid(hashCodePassword))
            result.Messages.Add("Chave errada ou expirada. Por favor gere outra chave");
        else
            result.Value = UserCleanup(userConfirmedHashCodePassword);

        return result;
    }

    public async Task<Result> ConfirmEmailCodeAsync(string email, string code)
    {
        var result = new Result();
        var normalizedEmail = email?.Trim().ToLowerInvariant();
        var user = await _repository.FindAsync(u => u.Email == normalizedEmail);

        if (user == null || !user.EmailConfirmationCodeIsValid(code, _timeProvider.GetUtcNow().UtcDateTime))
        {
            result.Messages.Add("O código é inválido ou expirou. Envie um novo código e tente novamente.");
            return result;
        }

        user.ConfirmEmail();
        await _repository.UpdateAsync(user);
        result.Value = user;
        result.SuccessMessage = "E-mail confirmado. Vamos te levar para a vitrine.";
        return result;
    }

    public async Task<Result> ConfirmEmailLinkAsync(string linkToken)
    {
        var result = new Result();
        if (string.IsNullOrWhiteSpace(linkToken))
        {
            result.Messages.Add("O link é inválido ou expirou. Envie um novo código e tente novamente.");
            return result;
        }

        var tokenHash = User.HashEmailConfirmationLinkToken(linkToken);
        var user = await _repository.FindAsync(u => u.EmailConfirmationLinkToken == tokenHash);

        if (user == null || !user.EmailConfirmationLinkIsValid(linkToken, _timeProvider.GetUtcNow().UtcDateTime))
        {
            result.Messages.Add("O link é inválido ou expirou. Envie um novo código e tente novamente.");
            return result;
        }

        user.ConfirmEmail();
        await _repository.UpdateAsync(user);
        result.Value = user;
        result.SuccessMessage = "E-mail confirmado. Vamos te levar para a vitrine.";
        return result;
    }

    public async Task<Result> SendEmailConfirmationCodeAsync(string email)
    {
        var result = new Result { SuccessMessage = EmailConfirmationCodeSentMessage };
        var normalizedEmail = email?.Trim().ToLowerInvariant();
        var user = await _repository.FindAsync(u => u.Email == normalizedEmail);

        if (user == null || user.EmailConfirmed)
            return result;

        var confirmation = user.GenerateEmailConfirmationTokens(_timeProvider.GetUtcNow().UtcDateTime.Add(EmailConfirmationLifetime));
        await _repository.UpdateAsync(user);
        await _userEmailService.SendEmailConfirmationCodeAsync(user, confirmation.Code, confirmation.LinkToken);
        return result;
    }

    public IList<User> GetAdmins()
    {
        return _userRepository.Get()
            .Where(u => u.Profile == Domain.Enums.Profile.Administrator)
            .ToList();
    }

    #endregion Public

    #region Private

    private Result<User> AuthenticationByIdAndPassword(User user)
    {
        // TODO: Migrate to async
        var result = Validate(user, x => x.Id, x => x.Password);

        string decryptedPass = user.Password;

        var foundUser = _repository.Get()
            .Where(e => e.Id == user.Id)
            .FirstOrDefault();

        if (foundUser == null || !IsValidPassword(foundUser, decryptedPass))
        {
            result.Messages.Add("Senha incorreta");
            return result;
        }

        result.Value = UserCleanup(foundUser);
        return result;
    }

    public bool IsValidPassword(User user, string decryptedPass)
    {
        return user.Password == Hash.Create(decryptedPass, user.PasswordSalt);
    }

    private User GetUserEncryptedPass(User user)
    {
        user.PasswordSalt = Salt.Create();
        user.Password = Hash.Create(user.Password, user.PasswordSalt);
        return user;
    }

    private User UserCleanup(User user)
    {
        user.Password = string.Empty;
        user.PasswordSalt = string.Empty;
        return user;
    }

    public async Task<IList<User>> GetByBookCategoryAffinityAsync(Guid bookCategoryId) =>
        await _userRepository.Get()
            .Where(u => u.AllowSendingEmail &&
                (u.BookUsers.Any(bu => bu.Book.CategoryId == bookCategoryId)
                 || _context.BookDownloadEvents.Any(download =>
                     download.UserId == u.Id && download.Book.CategoryId == bookCategoryId)))
            .ToListAsync();

    public string GenerateUnsubscribeToken(Guid userId)
    {
        var secret = _config["ServerSettings:UnsubscribeSecret"] ?? "dev-unsubscribe-secret";
        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(secret));
        var hash = hmac.ComputeHash(Encoding.UTF8.GetBytes(userId.ToString()));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    public async Task<bool> UnsubscribeAsync(Guid userId, string token)
    {
        var expectedToken = GenerateUnsubscribeToken(userId);
        if (!string.Equals(token, expectedToken, StringComparison.OrdinalIgnoreCase))
            return false;

        var user = await _repository.FindAsync(userId);
        if (user == null) return false;

        user.AllowSendingEmail = false;
        await _repository.UpdateAsync(user);
        await _onboardingJourneyService.CancelAsync(user.Id, "unsubscribed");
        return true;
    }

    public async Task<UserStatsDTO> GetStatsAsync(Guid? userId)
    {
        if (userId == null) throw new ShareBookException(ShareBookException.Error.NotFound, "Usuário não encontrado.");

        var user = await _repository.FindAsync(userId.Value);
        var books = await _bookRepository.Get().Where(b => b.UserId == userId).ToListAsync();

        if (user == null) throw new ShareBookException(ShareBookException.Error.NotFound, "Usuário não encontrado.");

        var stats = new UserStatsDTO
        {
            CreationDate = user.CreationDate,
            TotalLate = books.Count(b => b.ChooseDate < DateTime.Today && b.Status == BookStatus.AwaitingDonorDecision),
            TotalOk = books.Count(b => b.Status == BookStatus.WaitingSend || b.Status == BookStatus.Sent || b.Status == BookStatus.Received),
            TotalCanceled = books.Count(b => b.Status == BookStatus.Canceled),
            TotalWaitingApproval = books.Count(b => b.Status == BookStatus.WaitingApproval),
            TotalAvailable = books.Count(b => b.Status == BookStatus.Available),
        };
        return stats;
    }

    public async Task ParentAprovalAsync(string parentHashCodeAproval)
    {
        var user = await _repository.Get()
            .Where(u => u.ParentHashCodeAproval == parentHashCodeAproval)
            .FirstOrDefaultAsync();

        if (user == null)
            throw new ShareBookException(ShareBookException.Error.NotFound, "Nenhum usuário encontrado.");

        if (user.ParentAproved)
            throw new ShareBookException(ShareBookException.Error.NotFound, "O acesso já foi liberado anteriormente. Tudo certo.");

        user.ParentAproved = true;
        await _repository.UpdateAsync(user);

        await _userEmailService.SendEmailParentAprovedNotifyUserAsync(user);
        await _onboardingJourneyService.EnrollAsync(user);
    }


    #endregion Private
}
