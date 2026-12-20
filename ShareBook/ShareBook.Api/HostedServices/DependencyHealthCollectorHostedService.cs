using ShareBook.Service.DependencyHealth;

namespace ShareBook.Api.HostedServices;

public sealed class DependencyHealthCollectorHostedService(
    IServiceScopeFactory scopeFactory,
    ILogger<DependencyHealthCollectorHostedService> logger) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(15);
    private readonly IServiceScopeFactory _scopeFactory = scopeFactory;
    private readonly ILogger<DependencyHealthCollectorHostedService> _logger = logger;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Delay(TimeSpan.FromSeconds(15), stoppingToken);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var scope = _scopeFactory.CreateScope();
                await scope.ServiceProvider.GetRequiredService<IDependencyHealthCollector>().CollectAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                _logger.LogError(exception, "Dependency health collection crashed before persisting a snapshot.");
            }

            await Task.Delay(Interval, stoppingToken);
        }
    }
}
