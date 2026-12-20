namespace ShareBook.Domain;

/// <summary>
/// Fato operacional confirmado fora da API. Backup e restore são eventos, não health checks.
/// </summary>
public class OperationalEvidence
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Kind { get; set; } = string.Empty;
    public DateTime OccurredAtUtc { get; set; }
    public string Source { get; set; } = string.Empty;
    public string? Note { get; set; }
}
