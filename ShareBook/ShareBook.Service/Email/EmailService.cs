using MailKit;
using MailKit.Net.Imap;
using MailKit.Net.Smtp;
using MailKit.Search;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MimeKit;
using Polly;
using Polly.Retry;
using ShareBook.Domain;
using ShareBook.Repository;
using ShareBook.Service.AwsSqs;
using ShareBook.Service.AwsSqs.Dto;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace ShareBook.Service;

public class EmailService : IEmailService
{
    private readonly EmailSettings _settings;
    private readonly IUserRepository _userRepository;
    private readonly IConfiguration _configuration;
    private readonly MailSenderLowPriorityQueue _mailSenderLowPriorityQueue;
    private readonly MailSenderHighPriorityQueue _mailSenderHighPriorityQueue;
    private readonly ImapClient _imapClient;
    private readonly ILogger<EmailService> _logger;
    private readonly TimeProvider _timeProvider;


    private readonly ApplicationDbContext _ctx;

    public EmailService(IOptions<EmailSettings> emailSettings, IUserRepository userRepository,
    IConfiguration configuration, MailSenderLowPriorityQueue mailSenderLowPriorityQueue,
    MailSenderHighPriorityQueue mailSenderHighPriorityQueue, ApplicationDbContext ctx, ILogger<EmailService> logger,
    TimeProvider timeProvider)
    {
        _settings = emailSettings.Value;
        _userRepository = userRepository;
        _configuration = configuration;
        _mailSenderLowPriorityQueue = mailSenderLowPriorityQueue;
        _mailSenderHighPriorityQueue = mailSenderHighPriorityQueue;

        _imapClient = new ImapClient();
        _imapClient.CheckCertificateRevocation = false;
        _imapClient.ServerCertificateValidationCallback = (s, c, h, e) => true;
        _ctx = ctx;
        _logger = logger;
        _timeProvider = timeProvider;
    }

    public async Task SendToAdminsAsync(string messageText, string subject)
    {
        var firstAdm = await _userRepository.Get().Where(u => u.Profile == Domain.Enums.Profile.Administrator).FirstOrDefaultAsync();
        if (firstAdm == null)
        {
            _logger.LogWarning("Nenhum administrador cadastrado. Não foi possível enviar o email '{Subject}'.", subject);
            return;
        }
        await SendAsync(firstAdm.Email, firstAdm.Name, messageText, subject, copyAdmins: true, highPriority: true);
    }

    public async Task SendAsync(string emailRecipient, string nameRecipient, string messageText, string subject)
        => await SendAsync(emailRecipient, nameRecipient, messageText, subject, copyAdmins: false, highPriority: true);

    public async Task SendAsync(string emailRecipient, string nameRecipient, string messageText, string subject, bool copyAdmins = false, bool highPriority = true)
    {
        var emailEnabled = bool.Parse(_configuration["EmailSettings:IsActive"] ?? "false");
        if (!emailEnabled)
        {
            _logger.LogInformation("Email desabilitado. Não enviando email para {Email}", emailRecipient);
            return;
        }

        if (!EmailAddressValidator.IsValid(emailRecipient))
        {
            _logger.LogWarning("Email inválido. Não vou enviar nem enfileirar mensagem para {Email}", emailRecipient);
            return;
        }

        var sqsEnabled = bool.Parse(_configuration["AwsSqsSettings:IsActive"] ?? "false");

        if (!sqsEnabled)
        {
            await SendSmtpAsync(emailRecipient, nameRecipient, messageText, subject, copyAdmins);
            return;
        }

        await EnqueueAsync(emailRecipient, nameRecipient, messageText, subject, copyAdmins, highPriority);
    }

    public async Task SendImmediatelyAsync(string emailRecipient, string nameRecipient, string messageText, string subject)
    {
        var emailEnabled = bool.Parse(_configuration["EmailSettings:IsActive"] ?? "false");
        if (!emailEnabled)
        {
            _logger.LogInformation("Email desabilitado. Não enviando confirmação imediata.");
            return;
        }

        if (!EmailAddressValidator.IsValid(emailRecipient))
        {
            _logger.LogWarning("Email inválido. Não vou enviar confirmação imediata.");
            return;
        }

        if (await IsBounceAsync(emailRecipient))
        {
            _logger.LogInformation("Destinatário em bounce. Não vou enviar confirmação imediata.");
            return;
        }

        try
        {
            // Confirmação não pode prender a resposta do cadastro por minutos: tenta uma vez,
            // com teto curto; qualquer falha cai na fila prioritária já existente.
            await SendSmtpAsync(emailRecipient, nameRecipient, messageText, subject, copyAdmins: false,
                timeout: TimeSpan.FromSeconds(10), maxRetryAttempts: 0);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Envio imediato da confirmação falhou; colocando na fila prioritária.");
            await EnqueueAsync(emailRecipient, nameRecipient, messageText, subject, copyAdmins: false, highPriority: true);
        }
    }

    private async Task EnqueueAsync(string emailRecipient, string nameRecipient, string messageText, string subject, bool copyAdmins, bool highPriority)
    {
        var queueMessage = new MailSenderbody
        {
            CopyAdmins = copyAdmins,
            Subject = subject,
            BodyHTML = messageText,
            Destinations = new List<Destination>{
                {
                    new Destination {
                        Name = nameRecipient,
                        Email = emailRecipient
                    }
                }
            }
        };

        if (highPriority)
            await _mailSenderHighPriorityQueue.SendMessageAsync(queueMessage);
        else
            await _mailSenderLowPriorityQueue.SendMessageAsync(queueMessage);
    }

    public Task SendSmtpAsync(string emailRecipient, string nameRecipient, string messageText, string subject, bool copyAdmins)
        => SendSmtpAsync(emailRecipient, nameRecipient, messageText, subject, copyAdmins,
            timeout: TimeSpan.FromSeconds(30), maxRetryAttempts: 2);

    private async Task SendSmtpAsync(string emailRecipient, string nameRecipient, string messageText, string subject, bool copyAdmins,
        TimeSpan timeout, int maxRetryAttempts)
    {
        if (!EmailAddressValidator.IsValid(emailRecipient))
        {
            _logger.LogWarning("Email inválido. Não vou tentar envio SMTP para {Email}", emailRecipient);
            return;
        }

        var message = await FormatEmailAsync(emailRecipient, nameRecipient, messageText, subject, copyAdmins);

        var pipelineBuilder = new ResiliencePipelineBuilder();
        if (maxRetryAttempts > 0)
        {
            pipelineBuilder.AddRetry(new RetryStrategyOptions
            {
                MaxRetryAttempts = maxRetryAttempts,
                Delay = TimeSpan.FromSeconds(2),
                BackoffType = DelayBackoffType.Exponential,
                ShouldHandle = new PredicateBuilder().Handle<Exception>(ex =>
                    ex is not SmtpCommandException smtp || !smtp.Message.Contains("Ratelimit")),
                OnRetry = args =>
                {
                    _logger.LogWarning(args.Outcome.Exception,
                        "Tentativa {Attempt} falhou ao enviar e-mail para {Email}. Aguardando para nova tentativa.",
                        args.AttemptNumber + 1, emailRecipient);
                    return default;
                }
            });
        }

        var retryPipeline = pipelineBuilder.Build();

        try
        {
            await retryPipeline.ExecuteAsync(async ct =>
            {
                using var client = new SmtpClient();
                using var cts = new CancellationTokenSource(timeout);

                if (_settings.EffectiveSmtpUseSSL)
                    client.ServerCertificateValidationCallback = (s, c, h, e) => true;

                client.CheckCertificateRevocation = false;

                await client.ConnectAsync(_settings.EffectiveSmtpHostName, _settings.EffectiveSmtpPort, _settings.EffectiveSmtpUseSSL, cts.Token);
                await client.AuthenticateAsync(_settings.EffectiveSmtpUsername, _settings.EffectiveSmtpPassword, cts.Token);

                var envelopeSender = MailboxAddress.Parse(_settings.EffectiveReturnPath);
                var recipients = message.To.Mailboxes
                    .Concat(message.Cc.Mailboxes)
                    .Concat(message.Bcc.Mailboxes)
                    .ToList();
                await client.SendAsync(message, envelopeSender, recipients, cts.Token);
                await client.DisconnectAsync(true, cts.Token);
            });
        }
        catch (SmtpCommandException ex) when (ex.Message.Contains("Ratelimit"))
        {
            // Rate limit é um erro transitório e self-healing — não alarmamos aqui.
            _logger.LogInformation("Rate limit SMTP ao tentar enviar para {Email}.", emailRecipient);
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Falha ao enviar e-mail para {Email} após 3 tentativas", emailRecipient);
            throw;
        }
    }



    private async Task<MimeMessage> FormatEmailAsync(string emailRecipient, string nameRecipient, string messageText, string subject, bool copyAdmins)
    {
        var message = new MimeMessage();
        message.From.Add(new MailboxAddress("Sharebook", _settings.Sender));
        message.To.Add(new MailboxAddress(nameRecipient, emailRecipient));

        if (copyAdmins)
        {
            var adminsEmails = await FormatEmailGetAdminEmailsAsync();
            message.Cc.AddRange(adminsEmails);
        }

        message.Subject = subject;
        message.Body = new TextPart("HTML")
        {
            Text = messageText
        };
        return message;
    }

    private async Task<InternetAddressList> FormatEmailGetAdminEmailsAsync()
    {
        var admins = await _userRepository.Get()
            .Select(u => new User
            {
                Email = u.Email,
                Profile = u.Profile
            }
            )
            .Where(u => u.Profile == Domain.Enums.Profile.Administrator)
            .ToListAsync();

        InternetAddressList list = new InternetAddressList();
        foreach (var admin in admins)
        {
            list.Add(MailboxAddress.Parse(admin.Email));
        }

        return list;
    }

    public async Task TestAsync(string email, string name)
    {
        var subject = "Teste de envio do Sharebook";
        var message = $"<p>Olá, {name}!</p><p>Este é um e-mail de teste do Sharebook. Se ele chegou, o envio está funcionando.</p><p>Um abraço,<br>Equipe Sharebook<br><small>Compartilhando conhecimento</small></p>";
        await this.SendSmtpAsync(email, name, message, subject, copyAdmins: false);
    }

    public async Task<IList<string>> ProcessBounceMessagesAsync()
    {
        var log = new List<string>();

        if (string.IsNullOrEmpty(_settings.BounceFolder))
        {
            log.Add("Não foi possível processar os emails bounce porque o 'BounceFolder' não está configurado.");
            return log;
        }

        await _imapClient.ConnectAsync(_settings.EffectiveImapHostName, _settings.ImapPort, _settings.EffectiveImapUseSSL);
        await _imapClient.AuthenticateAsync(_settings.EffectiveImapUsername, _settings.EffectiveImapPassword);

        var bounceFolder = await GetBounceFolderAsync();
        if (bounceFolder == null)
        {
            log.Add($"Não foi possível processar os emails bounce porque a pasta '{_settings.BounceFolder}' não foi encontrada.");
            return log;
        }

        await bounceFolder.OpenAsync(FolderAccess.ReadWrite);

        var uniqueIds = await bounceFolder.SearchAsync(SearchQuery.All);
        var items = await bounceFolder.FetchAsync(uniqueIds, MessageSummaryItems.UniqueId | MessageSummaryItems.Size | MessageSummaryItems.Flags);

        foreach (var item in items)
        {
            var message = await bounceFolder.GetMessageAsync(item.UniqueId);
            var body = BounceMessageContentExtractor.Extract(message);
            var bounce = new MailBounce(message.Subject ?? string.Empty, body);

            if (bounce.IsBounce)
            {
                log.Add($"Email bounce processado:  subject: {message.Subject}, errorCode: {bounce.ErrorCode}");
                await _ctx.MailBounces.AddAsync(bounce);
                await bounceFolder.AddFlagsAsync(item.UniqueId, MessageFlags.Deleted, true);
            }
            else if (AutoReplyMessageDetector.IsAutoReply(message))
            {
                log.Add($"Autoreply ignorado e apagado: subject: {message.Subject}");
                await bounceFolder.AddFlagsAsync(item.UniqueId, MessageFlags.Deleted, true);
            }
            else
            {
                log.Add($"Não vou processar nem apagar porque NÃO É um email bounce:  subject: {message.Subject}");
            }

        }

        await _ctx.SaveChangesAsync();

        // Remove os emails bounce no server
        await bounceFolder.ExpungeAsync();

        await _imapClient.DisconnectAsync(true);

        return log;
    }

    private async Task<IMailFolder?> GetBounceFolderAsync()
    {
        if (string.Equals(_settings.BounceFolder, "INBOX", StringComparison.OrdinalIgnoreCase))
            return _imapClient.Inbox;

        var personal = await _imapClient.GetFolderAsync(_imapClient.PersonalNamespaces[0].Path);
        foreach (var folder in await personal.GetSubfoldersAsync(false))
            if (folder.Name == _settings.BounceFolder)
                return folder;

        return null;
    }

    public async Task<IList<MailBounce>> GetBouncesAsync(string email)
    {
        return await _ctx.MailBounces
            .AsNoTracking()
            .Where(m => m.Email == email)
            .ToListAsync();
    }

    public async Task<bool> IsBounceAsync(string email)
    {
        if (await _ctx.MailBounces
            .AsNoTracking()
            .AnyAsync(bounce => bounce.Email == email && !bounce.IsSoft))
            return true;

        var now = _timeProvider.GetUtcNow().UtcDateTime;
        var ninetyDaysAgo = now.AddDays(-90);
        var recentSoftBounceDates = await _ctx.MailBounces
            .AsNoTracking()
            .Where(bounce => bounce.Email == email
                && bounce.IsSoft
                && bounce.CreationDate > ninetyDaysAgo
                && bounce.CreationDate <= now)
            .OrderByDescending(bounce => bounce.CreationDate)
            .Select(bounce => bounce.CreationDate!.Value)
            .Take(4)
            .ToListAsync();

        if (recentSoftBounceDates.Count == 0)
            return false;

        var blockPeriod = recentSoftBounceDates.Count switch
        {
            1 => TimeSpan.FromHours(24),
            2 => TimeSpan.FromHours(72),
            3 => TimeSpan.FromDays(7),
            _ => TimeSpan.FromDays(30),
        };

        return now < recentSoftBounceDates[0].Add(blockPeriod);
    }
}
