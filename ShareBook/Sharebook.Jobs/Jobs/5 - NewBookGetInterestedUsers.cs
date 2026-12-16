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
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace Sharebook.Jobs;

public class NewBookGetInterestedUsers : GenericJob, IJob
{
    private readonly MailSenderLowPriorityQueue _mailSenderLowPriorityQueue;
    private readonly IBookRepository _bookRepository;
    private readonly IUserService _userService;
    private readonly IConfiguration _configuration;
    private readonly IPrintedBooksDigestEmailFactory _digestEmailFactory;

    public NewBookGetInterestedUsers(
        IJobHistoryRepository jobHistoryRepo,
        MailSenderLowPriorityQueue mailSenderLowPriorityQueue,
        IUserService userService,
        IConfiguration configuration,
        IPrintedBooksDigestEmailFactory digestEmailFactory,
        ILoggerFactory loggerFactory,
        TimeProvider timeProvider,
        IBookRepository bookRepository) : base(jobHistoryRepo, loggerFactory, timeProvider)
    {
        JobName = "NewBookGetInterestedUsers";
        Description = @"Digest diário de livros físicos aprovados nas últimas 24h. Agrupa por usuário
                        interessado na categoria e envia UM único email com todos os livros relevantes.";
        Interval = Interval.Dayly;
        Active = true;
        BestTimeToExecute = new TimeSpan(8, 0, 0);

        _mailSenderLowPriorityQueue = mailSenderLowPriorityQueue;
        _userService = userService;
        _configuration = configuration;
        _digestEmailFactory = digestEmailFactory;
        _bookRepository = bookRepository;
    }

    public override async Task<JobHistory> WorkAsync()
    {
        var awsSqsEnabled = bool.Parse(_configuration["AwsSqsSettings:IsActive"]!);
        if (!awsSqsEnabled) throw new AwsSqsDisabledException("Serviço aws sqs está desabilitado no appsettings.");

        var since = DateTime.Today.AddDays(-1);

        var newBooks = await _bookRepository.Get()
            .Where(b => b.Type == BookType.Printed
                     && b.Status == BookStatus.Available
                     && b.ApprovedAt >= since)
            .ToListAsync();

        if (!newBooks.Any())
        {
            return new JobHistory()
            {
                JobName = JobName,
                IsSuccess = true,
                Details = "Nenhum livro físico aprovado nas últimas 24h. Não fiz nada."
            };
        }

        // agrupa por usuário: um usuário pode ter interesse em múltiplas categorias
        var userBooks = new Dictionary<Guid, (User User, List<Book> Books)>();

        foreach (var book in newBooks)
        {
            var interestedUsers = await _userService.GetByBookCategoryAffinityAsync(book.CategoryId);

            foreach (var user in interestedUsers)
            {
                if (!userBooks.ContainsKey(user.Id))
                    userBooks[user.Id] = (user, new List<Book>());

                userBooks[user.Id].Books.Add(book);
            }
        }

        if (!userBooks.Any())
        {
            return new JobHistory()
            {
                JobName = JobName,
                IsSuccess = true,
                Details = $"{newBooks.Count} livro(s) encontrado(s), mas nenhum usuário interessado nas categorias."
            };
        }

        var totalEmailsQueued = 0;

        foreach (var (userId, entry) in userBooks)
        {
            if (!EmailAddressValidator.IsValid(entry.User.Email))
            {
                Logger.LogWarning("{Job} ignorou usuário {UserId} por email inválido: {Email}", JobName, entry.User.Id, entry.User.Email);
                continue;
            }

            var digestEmail = await _digestEmailFactory.CreateAsync(entry.User, entry.Books);

            var mailBody = new MailSenderbody
            {
                Subject = digestEmail.Subject,
                BodyHTML = digestEmail.BodyHtml,
                Destinations = new List<Destination>
                {
                    new Destination { Name = entry.User.FirstName, Email = entry.User.Email }
                }
            };

            await _mailSenderLowPriorityQueue.SendMessageAsync(mailBody);
            totalEmailsQueued++;
        }

        return new JobHistory()
        {
            JobName = JobName,
            IsSuccess = true,
            Details = $"{newBooks.Count} livro(s) físico(s) novo(s). {totalEmailsQueued} digest(s) enfileirado(s)."
        };
    }

}
