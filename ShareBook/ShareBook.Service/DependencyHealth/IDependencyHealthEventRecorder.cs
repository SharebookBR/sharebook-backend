namespace ShareBook.Service.DependencyHealth;

/// <summary>
/// Records the outcome of a dependency operation that is initiated by the product itself.
/// It deliberately does not carry customer, message, or tracking data.
/// </summary>
public interface IDependencyHealthEventRecorder
{
    Task RecordAsync(string dependency, string state, string source, string? failureCode = null,
        CancellationToken cancellationToken = default);
}
