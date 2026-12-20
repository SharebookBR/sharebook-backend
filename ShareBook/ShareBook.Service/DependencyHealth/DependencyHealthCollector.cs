using System.Diagnostics;
using System.Text.Json;
using Amazon;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using Amazon.SQS;
using Amazon.SQS.Model;
using MailKit.Net.Smtp;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ShareBook.Domain;
using ShareBook.Repository;
using ShareBook.Service.AwsSqs;
using ShareBook.Service.EBook;

namespace ShareBook.Service.DependencyHealth;

public sealed class DependencyHealthCollector(
    ApplicationDbContext context,
    IOptions<AwsS3Settings> s3Settings,
    IOptions<AwsSqsSettings> sqsSettings,
    IOptions<EmailSettings> emailSettings,
    IConfiguration configuration,
    TimeProvider timeProvider,
    ILogger<DependencyHealthCollector> logger) : IDependencyHealthCollector
{
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan Retention = TimeSpan.FromDays(90);
    private readonly ApplicationDbContext _context = context;
    private readonly AwsS3Settings _s3Settings = s3Settings.Value;
    private readonly AwsSqsSettings _sqsSettings = sqsSettings.Value;
    private readonly EmailSettings _emailSettings = emailSettings.Value;
    private readonly IConfiguration _configuration = configuration;
    private readonly TimeProvider _timeProvider = timeProvider;
    private readonly ILogger<DependencyHealthCollector> _logger = logger;

    public async Task CollectAsync(CancellationToken cancellationToken = default)
    {
        var observedAt = _timeProvider.GetUtcNow().UtcDateTime;
        var probes = await Task.WhenAll(
            ProbeAsync("s3", "AWS S3", ProbeS3Async, observedAt, cancellationToken),
            ProbeAsync("sqs", "AWS SQS", ProbeSqsAsync, observedAt, cancellationToken),
            ProbeAsync("smtp", "SMTP / Stalwart", ProbeSmtpAsync, observedAt, cancellationToken));

        await _context.DependencyHealthSamples.AddRangeAsync(probes, cancellationToken);
        await _context.SaveChangesAsync(cancellationToken);

        var cutoff = observedAt - Retention;
        await _context.DependencyHealthSamples
            .Where(sample => sample.ObservedAtUtc < cutoff)
            .ExecuteDeleteAsync(cancellationToken);
    }

    private async Task<DependencyHealthSample> ProbeAsync(string dependency, string source,
        Func<CancellationToken, Task<string>> probe, DateTime observedAt, CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(ProbeTimeout);
            var detailsJson = await probe(timeout.Token);
            return new DependencyHealthSample
            {
                Dependency = dependency,
                State = "ok",
                ObservedAtUtc = observedAt,
                LatencyMilliseconds = stopwatch.Elapsed.TotalMilliseconds,
                Source = source,
                DetailsJson = detailsJson
            };
        }
        catch (DisabledDependencyException disabled)
        {
            return new DependencyHealthSample
            {
                Dependency = dependency,
                State = "disabled",
                ObservedAtUtc = observedAt,
                LatencyMilliseconds = null,
                Source = source,
                DetailsJson = "{}",
                FailureCode = disabled.Code
            };
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return Failed(dependency, source, observedAt, stopwatch, "timeout");
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "Dependency probe failed. Dependency={Dependency}", dependency);
            return Failed(dependency, source, observedAt, stopwatch, exception.GetType().Name);
        }
    }

    private static DependencyHealthSample Failed(string dependency, string source, DateTime observedAt,
        Stopwatch stopwatch, string failureCode) => new()
    {
        Dependency = dependency,
        State = "unhealthy",
        ObservedAtUtc = observedAt,
        LatencyMilliseconds = stopwatch.Elapsed.TotalMilliseconds,
        Source = source,
        DetailsJson = "{}",
        FailureCode = failureCode
    };

    private async Task<string> ProbeS3Async(CancellationToken cancellationToken)
    {
        if (!_s3Settings.IsActive)
            throw new DisabledDependencyException("storage_disabled");
        if (string.IsNullOrWhiteSpace(_s3Settings.S3BucketName) || string.IsNullOrWhiteSpace(_s3Settings.S3Region))
            throw new InvalidOperationException("S3 configuration is incomplete.");

        using var client = CreateS3Client();
        var response = await client.ListObjectsV2Async(new ListObjectsV2Request
        {
            BucketName = _s3Settings.S3BucketName,
            MaxKeys = 1
        }, cancellationToken);
        return JsonSerializer.Serialize(new { listed = response.S3Objects.Count });
    }

    private async Task<string> ProbeSqsAsync(CancellationToken cancellationToken)
    {
        if (!_sqsSettings.IsActive)
            throw new DisabledDependencyException("queues_disabled");
        if (string.IsNullOrWhiteSpace(_sqsSettings.QueueBaseUrl) || string.IsNullOrWhiteSpace(_sqsSettings.Region))
            throw new InvalidOperationException("SQS configuration is incomplete.");

        var queueNames = new[]
        {
            _sqsSettings.NewBookQueue,
            _sqsSettings.SendEmailHighPriorityQueue,
            _sqsSettings.SendEmailLowPriorityQueue
        }.Where(name => !string.IsNullOrWhiteSpace(name)).Distinct(StringComparer.Ordinal).ToArray();
        if (queueNames.Length == 0)
            throw new InvalidOperationException("No SQS queues are configured.");

        var regionField = typeof(RegionEndpoint).GetField(_sqsSettings.Region)
            ?? throw new InvalidOperationException("SQS region is invalid.");
        var credentials = new BasicAWSCredentials(_sqsSettings.AccessKey, _sqsSettings.SecretKey);
        using var client = new AmazonSQSClient(credentials, (RegionEndpoint)regionField.GetValue(null)!);
        var responses = await Task.WhenAll(queueNames.Select(async queueName => await client.GetQueueAttributesAsync(
            new GetQueueAttributesRequest
            {
                QueueUrl = $"{_sqsSettings.QueueBaseUrl.TrimEnd('/')}/{queueName}",
                AttributeNames = ["ApproximateNumberOfMessages", "ApproximateNumberOfMessagesNotVisible", "ApproximateNumberOfMessagesDelayed"]
            }, cancellationToken)));
        static long Value(GetQueueAttributesResponse response, string name) => response.Attributes.TryGetValue(name, out var raw)
            && long.TryParse(raw, out var value) ? value : 0;
        return JsonSerializer.Serialize(new
        {
            queues = responses.Length,
            visible = responses.Sum(response => Value(response, "ApproximateNumberOfMessages")),
            inFlight = responses.Sum(response => Value(response, "ApproximateNumberOfMessagesNotVisible")),
            delayed = responses.Sum(response => Value(response, "ApproximateNumberOfMessagesDelayed"))
        });
    }

    private async Task<string> ProbeSmtpAsync(CancellationToken cancellationToken)
    {
        if (!bool.TryParse(_configuration["EmailSettings:IsActive"], out var enabled) || !enabled)
            throw new DisabledDependencyException("email_disabled");
        if (string.IsNullOrWhiteSpace(_emailSettings.EffectiveSmtpHostName) || _emailSettings.EffectiveSmtpPort <= 0
            || string.IsNullOrWhiteSpace(_emailSettings.EffectiveSmtpUsername) || string.IsNullOrWhiteSpace(_emailSettings.EffectiveSmtpPassword))
            throw new InvalidOperationException("SMTP configuration is incomplete.");

        using var client = new SmtpClient { CheckCertificateRevocation = false };
        if (_emailSettings.EffectiveSmtpUseSSL)
            client.ServerCertificateValidationCallback = (_, _, _, _) => true;
        await client.ConnectAsync(_emailSettings.EffectiveSmtpHostName, _emailSettings.EffectiveSmtpPort,
            _emailSettings.EffectiveSmtpUseSSL, cancellationToken);
        await client.AuthenticateAsync(_emailSettings.EffectiveSmtpUsername, _emailSettings.EffectiveSmtpPassword,
            cancellationToken);
        await client.DisconnectAsync(true, cancellationToken);
        return "{}";
    }

    private AmazonS3Client CreateS3Client()
    {
        var region = RegionEndpoint.GetBySystemName(_s3Settings.S3Region);
        return string.IsNullOrWhiteSpace(_s3Settings.S3AccessKey) || string.IsNullOrWhiteSpace(_s3Settings.S3SecretKey)
            ? new AmazonS3Client(region)
            : new AmazonS3Client(new BasicAWSCredentials(_s3Settings.S3AccessKey, _s3Settings.S3SecretKey), region);
    }

    private sealed class DisabledDependencyException(string code) : Exception
    {
        public string Code { get; } = code;
    }
}
