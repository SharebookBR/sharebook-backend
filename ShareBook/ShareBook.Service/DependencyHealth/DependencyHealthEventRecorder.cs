using Microsoft.Extensions.Logging;
using ShareBook.Domain;
using ShareBook.Repository;

namespace ShareBook.Service.DependencyHealth;

public sealed class DependencyHealthEventRecorder(
    ApplicationDbContext context,
    TimeProvider timeProvider,
    ILogger<DependencyHealthEventRecorder> logger) : IDependencyHealthEventRecorder
{
    private readonly ApplicationDbContext _context = context;
    private readonly TimeProvider _timeProvider = timeProvider;
    private readonly ILogger<DependencyHealthEventRecorder> _logger = logger;

    public async Task RecordAsync(string dependency, string state, string source, string? failureCode = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            _context.DependencyHealthSamples.Add(new DependencyHealthSample
            {
                Dependency = dependency,
                State = state,
                Source = source,
                ObservedAtUtc = _timeProvider.GetUtcNow().UtcDateTime,
                DetailsJson = "{}",
                FailureCode = failureCode
            });
            await _context.SaveChangesAsync(cancellationToken);
        }
        catch (Exception exception)
        {
            // Dependency telemetry must never change the result of the product operation it observes.
            _logger.LogWarning(exception, "Could not persist dependency event. Dependency={Dependency}", dependency);
        }
    }
}
