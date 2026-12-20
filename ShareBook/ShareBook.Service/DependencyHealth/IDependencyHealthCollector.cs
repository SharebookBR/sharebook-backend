namespace ShareBook.Service.DependencyHealth;

public interface IDependencyHealthCollector
{
    Task CollectAsync(CancellationToken cancellationToken = default);
}
