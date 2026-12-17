using AutoMapper;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Cors;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using ShareBook.Api.RateLimiting;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Configuration;
using ShareBook.Api.Filters;
using ShareBook.Api.ViewModels;
using ShareBook.Domain;
using ShareBook.Domain.Common;
using ShareBook.Domain.DTOs;
using ShareBook.Domain.Exceptions;
using ShareBook.Infra.CrossCutting.Identity;
using ShareBook.Infra.CrossCutting.Identity.Interfaces;
using ShareBook.Repository;
using ShareBook.Service;
using ShareBook.Service.Lgpd;
using ShareBook.Service.Recaptcha;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace ShareBook.Api.Controllers;

[Route("api/[controller]")]
[EnableCors("AllowAllHeaders")]
public class AccountController(IUserService userService,
    IApplicationSignInManager signManager,
    IMapper mapper,
    IConfiguration configuration,
    IAccessHistoryRepository historyRepository,
    ILgpdService lgpdService,
    ICurrentUserAccessor currentUserAccessor,
    IUnsubscribeRateLimiter unsubscribeRateLimiter,
    IRecaptchaService recaptchaService,
    ILoginCaptchaChallenge loginCaptchaChallenge,
    IPasswordRecoveryRateLimiter passwordRecoveryRateLimiter,
    IEmailConfirmationRateLimiter emailConfirmationRateLimiter,
    IEmailConfirmationCodeRateLimiter emailConfirmationCodeRateLimiter) : ControllerBase
{
    private readonly IUserService _userService = userService;
    private readonly IApplicationSignInManager _signManager = signManager;
    private readonly IMapper _mapper = mapper;
    private readonly IConfiguration _configuration = configuration;
    private readonly IAccessHistoryRepository _historyRepository = historyRepository;
    private readonly ILgpdService _lgpdService = lgpdService;
    private readonly ICurrentUserAccessor _currentUserAccessor = currentUserAccessor;
    private readonly IUnsubscribeRateLimiter _unsubscribeRateLimiter = unsubscribeRateLimiter;
    private readonly IRecaptchaService _recaptchaService = recaptchaService;
    private readonly ILoginCaptchaChallenge _loginCaptchaChallenge = loginCaptchaChallenge;
    private readonly IPasswordRecoveryRateLimiter _passwordRecoveryRateLimiter = passwordRecoveryRateLimiter;
    private readonly IEmailConfirmationRateLimiter _emailConfirmationRateLimiter = emailConfirmationRateLimiter;
    private readonly IEmailConfirmationCodeRateLimiter _emailConfirmationCodeRateLimiter = emailConfirmationCodeRateLimiter;

    #region GET

    [HttpGet]
    [Authorize("Bearer")]
    public async Task<UserVM> GetAsync() 
    {
        var id = _currentUserAccessor.RequireUserId();
        var user = await _userService.FindAsync(id);

        var userVM = _mapper.Map<UserVM>(user);
        return userVM;
    }

    [Authorize("Bearer")]
    [HttpGet("Profile")]
    public async Task<object> ProfileAsync() 
    {
        var id = _currentUserAccessor.RequireUserId();
        var user = await _userService.FindAsync(id);
        if (user == null)
            throw new ShareBookException(ShareBookException.Error.NotFound, "Usuário não encontrado.");
        return new { profile = user.Profile.ToString() };
    }

    [Authorize("Bearer")]
    [HttpGet("WhoAccessed/{userId:Guid}")]
    [ProducesResponseType(typeof(AccessHistoryVM), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> WhoAccessedMyProfile(Guid userId) 
    {
        if (!ModelState.IsValid) return BadRequest(ModelState);

        if (userId == Guid.Empty) return BadRequest(ModelState);

        if (_currentUserAccessor.RequireUserId() != userId)
            throw new ShareBookException(ShareBookException.Error.Forbidden);

        var whoAccessHistory = _mapper.Map<IEnumerable<AccessHistory>, IEnumerable<AccessHistoryVM>>(
            await _historyRepository.GetWhoAccessedMyProfileAsync(userId));

        if (whoAccessHistory is null) return NotFound(userId);

        return Ok(whoAccessHistory);
    }

    #endregion GET

    #region POST

    [HttpPost("Unsubscribe")]
    public async Task<IActionResult> UnsubscribeAsync([FromBody] UnsubscribeVM request)
    {
        var rateLimitResult = _unsubscribeRateLimiter.TryAcquire();
        if (!rateLimitResult.IsAllowed)
        {
            Response.Headers["Retry-After"] = rateLimitResult.RetryAfterSeconds.ToString();
            return StatusCode(StatusCodes.Status429TooManyRequests, new
            {
                message = "Aguarde alguns segundos antes de tentar novamente.",
                retryAfterSeconds = rateLimitResult.RetryAfterSeconds
            });
        }

        var success = await _userService.UnsubscribeAsync(request.UserId, request.Token);
        return Ok(new { success });
    }

    [HttpPost("Register")]
    [EnableRateLimiting(ApiRateLimitPolicies.Register)]
    [ProducesResponseType(typeof(object), 200)]
    [ProducesResponseType(409)]
    public async Task<IActionResult> Post([FromBody] RegisterUserDTO registerUserDto)
    {
        var result = await _userService.InsertAsync(registerUserDto);

        if (result.Success)
        {
            var message = registerUserDto.Age < 12
                ? "Cadastro realizado. Confira seu e-mail e peça ao responsável para confirmar o consentimento. Vamos avisar quando seu acesso estiver liberado."
                : "Cadastro realizado. Confira seu e-mail para confirmar sua conta.";
            return Ok(new Result(message));
        }
            

        return Conflict(result);
    }

    [HttpPost("Login")]
    [EnableRateLimiting(ApiRateLimitPolicies.Login)]
    [ProducesResponseType(typeof(object), 200)]
    [ProducesResponseType(404)]
    public async Task<IActionResult> LoginAsync(
        [FromBody] LoginUserVM loginUserVM,
        [FromServices] SigningConfigurations signingConfigurations,
        [FromServices] TokenConfigurations tokenConfigurations,
        [FromHeader(Name = "x-requested-with")] string client,
        [FromHeader(Name = "client-version")] string clientVersion)
    {

        if (!ModelState.IsValid)
            return BadRequest(ModelState);

        // mensagem amigável para usuários mobile antigos
        if (!IsValidClientVersion(client, clientVersion))
            throw new ShareBookException("Não é possível entrar porque seu aplicativo está desatualizado. Atualize o aplicativo na Google Play para continuar.");

        if (_loginCaptchaChallenge.IsRequired(loginUserVM.Email))
        {
            var captchaResult = await _recaptchaService.ValidateAsync(loginUserVM.RecaptchaReactive ?? string.Empty);
            if (!captchaResult.Success)
                return BadRequest(captchaResult);
        }

        var user = _mapper.Map<User>(loginUserVM);
        var result = await _userService.AuthenticationByEmailAndPasswordAsync(user);

        if (result.Success)
        {
            _loginCaptchaChallenge.Clear(loginUserVM.Email);
            var response = new Result
            {
                Value = _signManager.GenerateTokenAndSetIdentity(result.Value!, signingConfigurations, tokenConfigurations)
            };

            return Ok(response);
        }

        if (_loginCaptchaChallenge.RegisterFailure(loginUserVM.Email))
            result.Messages.Add("Resolva o reCAPTCHA antes da próxima tentativa.");

        return NotFound(result);
    }

    [HttpPost("ForgotMyPassword")]
    [EnableRateLimiting(ApiRateLimitPolicies.ForgotPassword)]
    [ProducesResponseType(typeof(Result), 200)]
    [ProducesResponseType(429)]
    public async Task<IActionResult> ForgotMyPasswordAsync([FromBody] ForgotMyPasswordVM forgotMyPasswordVM)
    {
        var captchaResult = await _recaptchaService.ValidateAsync(forgotMyPasswordVM.RecaptchaReactive);
        if (!captchaResult.Success)
            return BadRequest(captchaResult);

        var rateLimitResult = _passwordRecoveryRateLimiter.TryAcquire(forgotMyPasswordVM.Email);
        if (!rateLimitResult.IsAllowed)
        {
            Response.Headers.RetryAfter = rateLimitResult.RetryAfterSeconds.ToString();
            return StatusCode(StatusCodes.Status429TooManyRequests, new
            {
                message = "Aguarde alguns minutos antes de pedir outra recuperação para este e-mail.",
                retryAfterSeconds = rateLimitResult.RetryAfterSeconds
            });
        }

        var result = await _userService.GenerateHashCodePasswordAndSendEmailToUserAsync(forgotMyPasswordVM.Email);
        return Ok(result);
    }

    [HttpPost("ResendEmailConfirmation")]
    [EnableRateLimiting(ApiRateLimitPolicies.ResendEmailConfirmation)]
    [ProducesResponseType(typeof(Result), 200)]
    [ProducesResponseType(429)]
    public async Task<IActionResult> ResendEmailConfirmationAsync([FromBody] ResendEmailConfirmationVM model)
    {
        var rateLimitResult = _emailConfirmationRateLimiter.TryAcquire(model.Email);
        if (!rateLimitResult.IsAllowed)
            return Ok(new Result("Se sua conta ainda precisar de confirmação, enviaremos um código para o seu e-mail."));

        var result = await _userService.SendEmailConfirmationCodeAsync(model.Email);
        return Ok(result);
    }

    [HttpPost("Anonymize")]
    [Authorize("Bearer")]
    public async Task<IActionResult> AnonymizeAsync([FromBody] UserAnonymizeDTO dto)
    {
        var userIdFromSession = _currentUserAccessor.RequireUserId();
        if(dto.UserId != userIdFromSession)
            throw new ShareBookException(ShareBookException.Error.Forbidden, "Você não tem permissão para remover esse conta.");

        await _lgpdService.AnonymizeAsync(dto);
        return Ok(new Result("Sua conta foi removida com sucesso."));
    }

    #endregion POST

    #region PUT

    [HttpPut]
    [Authorize("Bearer")]
    [ProducesResponseType(typeof(Result<User>), 200)]
    [ProducesResponseType(409)]
    public async Task<IActionResult> UpdateAsync([FromBody] UpdateUserVM updateUserVM, [FromServices] SigningConfigurations signingConfigurations, [FromServices] TokenConfigurations tokenConfigurations)
    {
        if (!ModelState.IsValid)
            return BadRequest(ModelState);

        var user = _mapper.Map<User>(updateUserVM);

        user.Id = _currentUserAccessor.RequireUserId();

        var result = await _userService.UpdateAsync(user);

        if (!result.Success)
            return Conflict(result);

        return Ok(_signManager.GenerateTokenAndSetIdentity(result.Value!, signingConfigurations, tokenConfigurations));
    }

    [Authorize("Bearer")]
    [HttpPut("ChangePassword")]
    public async Task<Result<User>> ChangePasswordAsync([FromBody] ChangePasswordUserVM changePasswordUserVM)
    {
        var user = new User() { Password = changePasswordUserVM.OldPassword };
        user.Id = _currentUserAccessor.RequireUserId();
        return await _userService.ValidOldPasswordAndChangeUserPasswordAsync(user, changePasswordUserVM.NewPassword);
    }

    [HttpPut("ChangeUserPasswordByHashCode")]
    [ProducesResponseType(typeof(Result<User>), 200)]
    [ProducesResponseType(404)]
    public async Task<IActionResult> ChangeUserPasswordByHashCodeAsync([FromBody] ChangeUserPasswordByHashCodeVM changeUserPasswordByHashCodeVM)
    {
        var result = await _userService.ConfirmHashCodePasswordAsync(changeUserPasswordByHashCodeVM.HashCodePassword);
        if (!result.Success)
            return NotFound(result);
        var newPassword = changeUserPasswordByHashCodeVM.NewPassword;
        var confirmedUser = result.Value as User;
        if (confirmedUser == null)
            return NotFound(result);

        var user = await _userService.FindAsync(confirmedUser.Id);
        if (user == null)
            return NotFound(result);
        user.Password = newPassword;

        var resultChangePasswordUser = await _userService.ChangeUserPasswordAsync(user, newPassword);

        if (!resultChangePasswordUser.Success)
            return BadRequest(resultChangePasswordUser);

        return Ok(resultChangePasswordUser);
    }

    [HttpPut("ParentAproval")]
    public async Task<IActionResult> ParentAprovalAsync([FromBody] ParentAprovalVM parentAprovalVM)
    {
        var ParentHashCodeAproval = parentAprovalVM.ParentHashCodeAproval;

        if (string.IsNullOrEmpty(ParentHashCodeAproval) || !Guid.TryParse(ParentHashCodeAproval, out _))
            throw new ShareBookException("Código inválido.");
        
        await _userService.ParentAprovalAsync(ParentHashCodeAproval);
        return Ok();
    }

    [HttpPut("ConfirmEmail")]
    [EnableRateLimiting(ApiRateLimitPolicies.ConfirmEmailCode)]
    [ProducesResponseType(typeof(Result), 200)]
    [ProducesResponseType(typeof(Result), 400)]
    public async Task<IActionResult> ConfirmEmailAsync(
        [FromBody] ConfirmEmailVM model,
        [FromServices] SigningConfigurations signingConfigurations,
        [FromServices] TokenConfigurations tokenConfigurations)
    {
        var rateLimitResult = _emailConfirmationCodeRateLimiter.TryAcquire(model.Email);
        if (!rateLimitResult.IsAllowed)
            return BadRequest(new Result("O código é inválido ou expirou. Envie um novo código e tente novamente."));

        var result = await _userService.ConfirmEmailCodeAsync(model.Email, model.Code);
        if (!result.Success || result.Value is not User user)
            return BadRequest(result);

        result.Value = _signManager.GenerateTokenAndSetIdentity(user, signingConfigurations, tokenConfigurations);
        return Ok(result);
    }

    [HttpPut("ConfirmEmailLink")]
    [EnableRateLimiting(ApiRateLimitPolicies.ConfirmEmailCode)]
    [ProducesResponseType(typeof(Result), 200)]
    [ProducesResponseType(typeof(Result), 400)]
    public async Task<IActionResult> ConfirmEmailLinkAsync(
        [FromBody] ConfirmEmailLinkVM model,
        [FromServices] SigningConfigurations signingConfigurations,
        [FromServices] TokenConfigurations tokenConfigurations)
    {
        var result = await _userService.ConfirmEmailLinkAsync(model.Token);
        if (!result.Success || result.Value is not User user)
            return BadRequest(result);

        result.Value = _signManager.GenerateTokenAndSetIdentity(user, signingConfigurations, tokenConfigurations);
        return Ok(result);
    }

    #endregion PUT

    private bool IsValidClientVersion(string client, string clientVersion)
    {
        switch (client)
        {
            case "web":
                return true;

            // mobile android
            case "com.makeztec.sharebook":
                var minVersion = _configuration["ClientSettings:AndroidMinVersion"] ?? string.Empty;
                return Helper.ClientVersionValidation.IsValidVersion(clientVersion, minVersion);

            default:
                return false;
        }
    }

    private async Task<User?> GetSessionUserAsync()
    {
        var userId = _currentUserAccessor.RequireUserId();
        return await _userService.FindAsync(userId);
    }
}
