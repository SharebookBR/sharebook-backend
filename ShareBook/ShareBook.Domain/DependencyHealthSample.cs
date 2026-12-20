namespace ShareBook.Domain;

/// <summary>
/// Snapshot sanitizado de uma dependência operacional. Não contém segredo, conteúdo de fila,
/// endereço, e-mail, objeto S3 ou código de rastreio.
/// </summary>
public class DependencyHealthSample
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Dependency { get; set; } = string.Empty;
    public string State { get; set; } = string.Empty;
    public DateTime ObservedAtUtc { get; set; }
    public double? LatencyMilliseconds { get; set; }
    public string Source { get; set; } = string.Empty;
    public string DetailsJson { get; set; } = "{}";
    public string? FailureCode { get; set; }
}
