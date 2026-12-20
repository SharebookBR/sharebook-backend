using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.DependencyInjection;
using ShareBook.Repository;

namespace ShareBook.Api.Engineering;

public sealed record Signal<T>(string State, string Source, DateTimeOffset CheckedAt, T? Data) where T : class;
public sealed record ApiTraffic(long Requests, long ServerErrors, long RateLimited);
public sealed record NumericMetric(double Value);
public sealed record ApiLatency(double? P50Milliseconds, double? P95Milliseconds, double? P99Milliseconds);
public sealed record ApiRuntime(double? CpuCores, double? WorkingSetBytes, double? AllocationBytesPerSecond);
public sealed record ApiTrendPoint(DateTimeOffset At, double RequestsPerSecond, double? P95Milliseconds,
    double ServerErrorsPerSecond, double RateLimitedPerSecond);
public sealed record ApiRouteMetric(string Route, double Requests, double? P95Milliseconds,
    double ServerErrors, bool IsInternal);
public sealed record ApiHttpStatusPoint(DateTimeOffset At, double SuccessfulResponsesPerSecond,
    double RedirectionsPerSecond, double ClientErrorsPerSecond, double ServerErrorsPerSecond);
public sealed record ApiGc(double? Gen0CollectionsPerMinute, double? Gen1CollectionsPerMinute,
    double? Gen2CollectionsPerMinute, double? HeapBytes, double? LargeObjectHeapBytes,
    double? PinnedObjectHeapBytes, double? FragmentationBytes, double? CommittedBytes,
    double? PausePercent);
public sealed record DatabasePressure(double? Connections, double? ActiveSessions,
    double? WaitingSessions, double? Locks);
public sealed record DatabaseEfficiency(double? CacheHitPercent, double? Deadlocks,
    double? Rollbacks, double? SizeBytes);
public sealed record DatabaseTrendPoint(DateTimeOffset At, double? Connections,
    double? CacheHitPercent, double? SizeBytes);
public sealed record DatabaseStatement(string QueryId, double TotalSeconds, double Calls,
    double? AverageMilliseconds, string? QueryPreview);
public sealed record DatabaseStatementDetail(string QueryId, string Query);
public sealed record LabeledMetric(string Label, double Value);
public sealed record ApiExperience(Signal<ApiLatency> Latency, Signal<ApiRuntime> Runtime,
    Signal<IReadOnlyList<ApiTrendPoint>> Trend, Signal<IReadOnlyList<ApiRouteMetric>> Routes,
    Signal<IReadOnlyList<ApiHttpStatusPoint>> HttpStatusHistory, Signal<ApiGc> Gc);
public sealed record DatabaseExperience(Signal<DatabasePressure> Pressure,
    Signal<DatabaseEfficiency> Efficiency, Signal<IReadOnlyList<DatabaseTrendPoint>> Trend,
    Signal<IReadOnlyList<DatabaseStatement>> Statements);
public sealed record InfrastructureCapacity(double? CpuPercent, double? MemoryTotalBytes,
    double? MemoryAvailableBytes, double? SwapTotalBytes, double? SwapFreeBytes, double? DiskTotalBytes,
    double? DiskAvailableBytes, double? IoWaitPercent, double? Load1, double? Load5, double? Load15);
public sealed record InfrastructureTrendPoint(DateTimeOffset At, double? CpuPercent, double? MemoryUsedBytes,
    double? DiskUsedBytes, double? NetworkReceiveBytesPerSecond, double? NetworkTransmitBytesPerSecond);
public sealed record ContainerUsage(string Name, double? CpuPercent, double? MemoryBytes,
    double? NetworkReceiveBytesPerSecond, double? NetworkTransmitBytesPerSecond, double? IoBytesPerSecond,
    DateTimeOffset? StartedAt);
public sealed record InfrastructureExperience(Signal<InfrastructureCapacity> Capacity,
    Signal<IReadOnlyList<InfrastructureTrendPoint>> Trend, Signal<IReadOnlyList<ContainerUsage>> Containers);
public sealed record DbCheck(string Status, double DurationMs);
public sealed record MetricPoint(DateTimeOffset At, double Value);
public sealed record DependencySignal(string Name, string Impact, string State, string Source, DateTimeOffset CheckedAt)
{
    public double? LatencyMilliseconds { get; init; }
    public int ChecksInWindow { get; init; }
    public int FailedChecksInWindow { get; init; }
    public IReadOnlyDictionary<string, double> Measures { get; init; } = new Dictionary<string, double>();
    public string? Note { get; init; }
}
public sealed record EngineeringSnapshot(DateTimeOffset From, DateTimeOffset To,
    Signal<ApiTraffic> Api, Signal<NumericMetric> Latency, Signal<DbCheck> Database,
    Signal<IReadOnlyList<MetricPoint>> Cpu, Signal<IReadOnlyList<MetricPoint>> Memory,
    IReadOnlyList<DependencySignal> Dependencies, Signal<NumericMetric> LastBackup, Signal<NumericMetric> LastRestore,
    ApiExperience ApiExperience, DatabaseExperience DatabaseExperience, InfrastructureExperience InfrastructureExperience);

public sealed class EngineeringTelemetry(IHttpClientFactory factory, IConfiguration configuration,
    HealthCheckService healthChecks, TimeProvider timeProvider, IMemoryCache cache,
    IServiceScopeFactory? scopeFactory = null)
{
    private const string PrometheusSource = "Grafana Prometheus";
    private const string ProductRouteSelector = "service_name=\"sharebook-api\",http_route!~\"api/Operations/.*|.*JobExecutor.*\"";
    private const string AllApiSelector = "service_name=\"sharebook-api\"";
    private const string DatabaseSelector = "service_name=\"sharebook-postgres\",datname=\"sharebook\"";
    private const string HostSelector = "service_name=\"sharebook-vps\"";
    private const string ContainerSelector = "service_name=\"sharebook-containers\",name!=\"\",name!=\"/\"";
    private static readonly (string Key, string Name, string Impact, string Note)[] Dependencies =
    [
        ("s3", "S3 / PDFs", "Entrega dos ebooks", "Checagem read-only do bucket usado pelos PDFs."),
        ("sqs", "Filas SQS", "Envio assíncrono de e-mail", "Mostra a fila apenas quando ela está ativa nesta produção."),
        ("smtp", "SMTP / Stalwart", "Confirmações e avisos", "Conecta e autentica sem enviar mensagem."),
        ("tracking", "Muambator / Correios", "Rastreios e CEP", "Integração orientada a evento; aguarda uma operação real de rastreio.")
    ];
    private readonly SemaphoreSlim[] _windows = [new(1), new(1), new(1)];

    public async Task<EngineeringSnapshot> ReadAsync(int hours, CancellationToken ct)
    {
        var index = hours switch {1 => 0, 24 => 1, 168 => 2, _ => throw new ArgumentOutOfRangeException(nameof(hours))};
        var key = $"engineering-overview:{hours}";
        var gate = _windows[index];
        if (cache.TryGetValue<EngineeringSnapshot>(key, out var cached) && cached is not null) return cached;
        await gate.WaitAsync(ct);
        try
        {
            if (cache.TryGetValue<EngineeringSnapshot>(key, out cached) && cached is not null) return cached;
            var to = timeProvider.GetUtcNow();
            var from = to.AddHours(-hours);
            var step = Math.Max(60_000, hours * 20_000);
            var api = ReadTraffic(hours, to, ct);
            var db = ReadDb(to, ct);
            var cpu = ReadHost("cpu", "percent", 1, from, to, step, ct);
            var memory = ReadHost("memory", "available", 1d / (1024 * 1024 * 1024), from, to, step, ct);
            var apiExperience = ReadApiExperience(hours, from, to, ct);
            var databaseExperience = ReadDatabaseExperience(hours, from, to, ct);
            var infrastructureExperience = ReadInfrastructureExperience(hours, from, to, ct);
            var latency = ReadProm("ApiP95Milliseconds", hours, to, ct);
            var backup = ReadOperationalEvidence("backup", to, ct);
            var restore = ReadOperationalEvidence("restore", to, ct);
            var dependencies = ReadDependencies(hours, from, to, ct);
            await Task.WhenAll(api, db, cpu, memory, apiExperience, databaseExperience, infrastructureExperience, latency, dependencies, backup, restore);
            var snapshot = new EngineeringSnapshot(from, to, await api, await latency, await db,
                await cpu, await memory, await dependencies, await backup, await restore, await apiExperience,
                await databaseExperience, await infrastructureExperience);
            cache.Set(key, snapshot, TimeSpan.FromSeconds(45));
            return snapshot;
        }
        finally { gate.Release(); }
    }

    private async Task<Signal<NumericMetric>> ReadProm(string metric, int hours, DateTimeOffset to, CancellationToken ct)
    {
        var query = configuration[$"EngineeringDashboard:Prometheus:Queries:{metric}"];
        if (string.IsNullOrWhiteSpace(query)) return new("noData", PrometheusSource, to, null);
        query = query.Replace("{hours}", hours.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal);
        return await QueryPromScalar(query, to, ct);
    }

    private async Task<IReadOnlyList<DependencySignal>> ReadDependencies(int hours, DateTimeOffset from,
        DateTimeOffset to, CancellationToken ct)
    {
        const string source = "Coletor operacional da API";
        if (scopeFactory is null)
            return Dependencies.Select(d => new DependencySignal(d.Name, d.Impact, "noData", source, to)
            { Note = d.Note }).ToList();

        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var keys = Dependencies.Select(d => d.Key).ToArray();
        var samplesInWindow = await db.DependencyHealthSamples.AsNoTracking()
            .Where(sample => keys.Contains(sample.Dependency) && sample.ObservedAtUtc >= from.UtcDateTime
                && sample.ObservedAtUtc <= to.UtcDateTime)
            .ToListAsync(ct);
        var latest = await db.DependencyHealthSamples.AsNoTracking()
            .Where(sample => keys.Contains(sample.Dependency))
            .GroupBy(sample => sample.Dependency)
            .Select(group => group.OrderByDescending(sample => sample.ObservedAtUtc).First())
            .ToListAsync(ct);
        var latestByDependency = latest.ToDictionary(sample => sample.Dependency, StringComparer.Ordinal);

        return Dependencies.Select(dependency =>
        {
            if (dependency.Key == "tracking")
            {
                var enabled = bool.TryParse(configuration["Muambator:IsActive"], out var active) && active;
                if (latestByDependency.TryGetValue(dependency.Key, out var tracking))
                {
                    var trackingSamples = samplesInWindow.Where(sample => sample.Dependency == dependency.Key).ToList();
                    return new DependencySignal(dependency.Name, dependency.Impact, tracking.State, tracking.Source,
                        new DateTimeOffset(DateTime.SpecifyKind(tracking.ObservedAtUtc, DateTimeKind.Utc)))
                    {
                        ChecksInWindow = trackingSamples.Count,
                        FailedChecksInWindow = trackingSamples.Count(sample => sample.State == "unhealthy"),
                        Note = dependency.Note
                    };
                }
                return new DependencySignal(dependency.Name, dependency.Impact, enabled ? "noData" : "disabled",
                    "Muambator (evento operacional)", to) { Note = dependency.Note };
            }

            if (!latestByDependency.TryGetValue(dependency.Key, out var current))
                return new DependencySignal(dependency.Name, dependency.Impact, "noData", source, to)
                { Note = "Ainda não há uma coleta concluída para esta dependência." };

            var samples = samplesInWindow.Where(sample => sample.Dependency == dependency.Key).ToList();
            return new DependencySignal(dependency.Name, dependency.Impact, current.State, current.Source,
                new DateTimeOffset(DateTime.SpecifyKind(current.ObservedAtUtc, DateTimeKind.Utc)))
            {
                LatencyMilliseconds = current.LatencyMilliseconds,
                ChecksInWindow = samples.Count,
                FailedChecksInWindow = samples.Count(sample => sample.State == "unhealthy"),
                Measures = ReadMeasures(current.DetailsJson),
                Note = current.State == "disabled" ? DisabledNote(dependency.Key) : dependency.Note
            };
        }).ToList();
    }

    private async Task<Signal<NumericMetric>> ReadOperationalEvidence(string kind, DateTimeOffset to,
        CancellationToken ct)
    {
        const string source = "Registro operacional";
        if (scopeFactory is null) return new("noData", source, to, null);
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var latest = await db.OperationalEvidences.AsNoTracking()
            .Where(evidence => evidence.Kind == kind)
            .OrderByDescending(evidence => evidence.OccurredAtUtc)
            .FirstOrDefaultAsync(ct);
        return latest is null
            ? new("noData", source, to, null)
            : new("ok", latest.Source, new DateTimeOffset(DateTime.SpecifyKind(latest.OccurredAtUtc, DateTimeKind.Utc)),
                new(latest.OccurredAtUtc.Subtract(DateTime.UnixEpoch).TotalSeconds));
    }

    private static IReadOnlyDictionary<string, double> ReadMeasures(string detailsJson)
    {
        try
        {
            using var document = JsonDocument.Parse(detailsJson);
            return document.RootElement.EnumerateObject()
                .Where(property => property.Value.ValueKind == JsonValueKind.Number && property.Value.TryGetDouble(out _))
                .ToDictionary(property => property.Name, property => property.Value.GetDouble(), StringComparer.Ordinal);
        }
        catch (JsonException)
        {
            return new Dictionary<string, double>();
        }
    }

    private static string DisabledNote(string dependency) => dependency switch
    {
        "sqs" => "Filas SQS estão desativadas nesta produção; e-mails usam SMTP direto.",
        "s3" => "Armazenamento de PDFs está desativado nesta produção.",
        "smtp" => "Envio de e-mail está desativado nesta produção.",
        _ => "Esta dependência está desativada nesta produção."
    };

    private async Task<ApiExperience> ReadApiExperience(int hours, DateTimeOffset from, DateTimeOffset to,
        CancellationToken ct)
    {
        if (!TryPrometheus(out _, out _))
            return new(NoApiLatency(to), NoApiRuntime(to), NoApiTrend(to), NoApiRoutes(to), NoHttpStatusHistory(to), NoApiGc(to));

        var latency = ReadApiLatency(to, ct);
        var runtime = ReadApiRuntime(to, ct);
        var trend = ReadApiTrend(from, to, hours, ct);
        var routes = ReadApiRoutes(hours, to, ct);
        var httpStatusHistory = ReadHttpStatusHistory(from, to, hours, ct);
        var gc = ReadApiGc(to, ct);
        await Task.WhenAll(latency, runtime, trend, routes, httpStatusHistory, gc);
        return new(await latency, await runtime, await trend, await routes, await httpStatusHistory, await gc);
    }

    private async Task<Signal<ApiLatency>> ReadApiLatency(DateTimeOffset to, CancellationToken ct)
    {
        var p50 = QueryPromScalar(LatencyQuery(.50), to, ct);
        var p95 = QueryPromScalar(LatencyQuery(.95), to, ct);
        var p99 = QueryPromScalar(LatencyQuery(.99), to, ct);
        await Task.WhenAll(p50, p95, p99);
        var readings = new[] { await p50, await p95, await p99 };
        var value = new ApiLatency((await p50).Data?.Value, (await p95).Data?.Value, (await p99).Data?.Value);
        return SignalFrom(readings.Select(x => x.State), to, value, value.P95Milliseconds.HasValue);
    }

    private async Task<Signal<ApiRuntime>> ReadApiRuntime(DateTimeOffset to, CancellationToken ct)
    {
        var cpu = QueryPromScalar($"sum(rate(dotnet_process_cpu_time_seconds_total{{{AllApiSelector}}}[5m]))", to, ct);
        var memory = QueryPromScalar($"max(dotnet_process_memory_working_set_bytes{{{AllApiSelector}}})", to, ct);
        var allocation = QueryPromScalar($"sum(rate(dotnet_gc_heap_allocated_bytes_total{{{AllApiSelector}}}[5m]))", to, ct);
        await Task.WhenAll(cpu, memory, allocation);
        var readings = new[] { await cpu, await memory, await allocation };
        var value = new ApiRuntime((await cpu).Data?.Value, (await memory).Data?.Value,
            (await allocation).Data?.Value);
        return SignalFrom(readings.Select(x => x.State), to, value, value.WorkingSetBytes.HasValue || value.CpuCores.HasValue);
    }

    private async Task<Signal<IReadOnlyList<ApiTrendPoint>>> ReadApiTrend(DateTimeOffset from, DateTimeOffset to,
        int hours, CancellationToken ct)
    {
        var stepSeconds = hours switch { 1 => 60, 24 => 300, _ => 1800 };
        var requests = QueryPromRange($"sum(rate(http_server_request_duration_seconds_count{{{ProductRouteSelector}}}[5m]))", from, to, stepSeconds, ct);
        var latency = QueryPromRange(LatencyQuery(.95), from, to, stepSeconds, ct);
        var errors = QueryPromRange($"sum(rate(http_server_request_duration_seconds_count{{{ProductRouteSelector},http_response_status_code=~\"5..\"}}[5m])) or vector(0)", from, to, stepSeconds, ct);
        var limited = QueryPromRange($"sum(rate(http_server_request_duration_seconds_count{{{ProductRouteSelector},http_response_status_code=\"429\"}}[5m])) or vector(0)", from, to, stepSeconds, ct);
        await Task.WhenAll(requests, latency, errors, limited);
        var requestData = (await requests).Data;
        if (requestData is null)
            return SignalFrom(new[] { await requests, await latency, await errors, await limited }.Select(x => x.State), to,
                (IReadOnlyList<ApiTrendPoint>)Array.Empty<ApiTrendPoint>(), false);

        var byTime = requestData.ToDictionary(x => x.At, x => new ApiTrendPoint(x.At, x.Value, null, 0, 0));
        ApplyTrend(byTime, (await latency).Data, (point, value) => point with { P95Milliseconds = value });
        ApplyTrend(byTime, (await errors).Data, (point, value) => point with { ServerErrorsPerSecond = value });
        ApplyTrend(byTime, (await limited).Data, (point, value) => point with { RateLimitedPerSecond = value });
        var value = byTime.Values.OrderBy(x => x.At).ToList();
        return SignalFrom(new[] { await requests, await latency, await errors, await limited }.Select(x => x.State), to,
            (IReadOnlyList<ApiTrendPoint>)value, value.Count > 0);
    }

    private async Task<Signal<IReadOnlyList<ApiRouteMetric>>> ReadApiRoutes(int hours, DateTimeOffset to,
        CancellationToken ct)
    {
        var duration = $"[{hours}h]";
        var requests = QueryPromRows($"sum by (http_route) (increase(http_server_request_duration_seconds_count{{{AllApiSelector}}}{duration}))", to, ct);
        var latency = QueryPromRows($"histogram_quantile(0.95, sum by (le, http_route) (rate(http_server_request_duration_seconds_bucket{{{AllApiSelector}}}[5m]))) * 1000", to, ct);
        var errors = QueryPromRows($"sum by (http_route) (increase(http_server_request_duration_seconds_count{{{AllApiSelector},http_response_status_code=~\"5..\"}}{duration}))", to, ct);
        await Task.WhenAll(requests, latency, errors);
        var requestRows = (await requests).Data;
        if (requestRows is null)
            return SignalFrom(new[] { await requests, await latency, await errors }.Select(x => x.State), to,
                (IReadOnlyList<ApiRouteMetric>)Array.Empty<ApiRouteMetric>(), false);

        var latencyByRoute = (await latency).Data?.ToDictionary(x => x.Label, x => x.Value, StringComparer.Ordinal) ?? [];
        var errorsByRoute = (await errors).Data?.ToDictionary(x => x.Label, x => x.Value, StringComparer.Ordinal) ?? [];
        var value = requestRows.Where(x => !string.IsNullOrWhiteSpace(x.Label)).Select(x => new ApiRouteMetric(
                x.Label, x.Value, latencyByRoute.TryGetValue(x.Label, out var p95) ? p95 : null,
                errorsByRoute.GetValueOrDefault(x.Label),
                IsInternalRoute(x.Label)))
            .OrderBy(x => x.IsInternal).ThenByDescending(x => x.Requests).Take(16).ToList();
        return SignalFrom(new[] { await requests, await latency, await errors }.Select(x => x.State), to,
            (IReadOnlyList<ApiRouteMetric>)value, value.Count > 0);
    }

    private async Task<Signal<IReadOnlyList<ApiHttpStatusPoint>>> ReadHttpStatusHistory(DateTimeOffset from,
        DateTimeOffset to, int hours, CancellationToken ct)
    {
        var stepSeconds = hours switch { 1 => 60, 24 => 300, _ => 1800 };
        Task<Signal<IReadOnlyList<MetricPoint>>> ReadStatus(string status) => QueryPromRange(
            $"sum(rate(http_server_request_duration_seconds_count{{{ProductRouteSelector},http_response_status_code=~\"{status}\"}}[5m])) or vector(0)",
            from, to, stepSeconds, ct);
        var successes = ReadStatus("2..");
        var redirections = ReadStatus("3..");
        var clientErrors = ReadStatus("4..");
        var serverErrors = ReadStatus("5..");
        await Task.WhenAll(successes, redirections, clientErrors, serverErrors);

        var byTime = new Dictionary<DateTimeOffset, ApiHttpStatusPoint>();
        ApplyHttpStatusHistory(byTime, (await successes).Data, (point, value) => point with { SuccessfulResponsesPerSecond = value });
        ApplyHttpStatusHistory(byTime, (await redirections).Data, (point, value) => point with { RedirectionsPerSecond = value });
        ApplyHttpStatusHistory(byTime, (await clientErrors).Data, (point, value) => point with { ClientErrorsPerSecond = value });
        ApplyHttpStatusHistory(byTime, (await serverErrors).Data, (point, value) => point with { ServerErrorsPerSecond = value });
        var value = byTime.Values.OrderBy(x => x.At).ToList();
        return SignalFrom(new[] { await successes, await redirections, await clientErrors, await serverErrors }.Select(x => x.State), to,
            (IReadOnlyList<ApiHttpStatusPoint>)value, value.Count > 0);
    }

    private async Task<Signal<ApiGc>> ReadApiGc(DateTimeOffset to, CancellationToken ct)
    {
        var gen0 = QueryPromScalar($"sum(rate(dotnet_gc_collections_total{{{AllApiSelector},gc_heap_generation=\"gen0\"}}[5m])) * 60", to, ct);
        var gen1 = QueryPromScalar($"sum(rate(dotnet_gc_collections_total{{{AllApiSelector},gc_heap_generation=\"gen1\"}}[5m])) * 60", to, ct);
        var gen2 = QueryPromScalar($"sum(rate(dotnet_gc_collections_total{{{AllApiSelector},gc_heap_generation=\"gen2\"}}[5m])) * 60", to, ct);
        var heap = QueryPromScalar($"sum(dotnet_gc_last_collection_heap_size_bytes{{{AllApiSelector}}})", to, ct);
        var loh = QueryPromScalar($"sum(dotnet_gc_last_collection_heap_size_bytes{{{AllApiSelector},gc_heap_generation=\"loh\"}})", to, ct);
        var poh = QueryPromScalar($"sum(dotnet_gc_last_collection_heap_size_bytes{{{AllApiSelector},gc_heap_generation=\"poh\"}})", to, ct);
        var fragmentation = QueryPromScalar($"sum(dotnet_gc_last_collection_heap_fragmentation_size_bytes{{{AllApiSelector}}})", to, ct);
        var committed = QueryPromScalar($"max(dotnet_gc_last_collection_memory_committed_size_bytes{{{AllApiSelector}}})", to, ct);
        var pause = QueryPromScalar($"sum(rate(dotnet_gc_pause_time_seconds_total{{{AllApiSelector}}}[5m])) * 100", to, ct);
        await Task.WhenAll(gen0, gen1, gen2, heap, loh, poh, fragmentation, committed, pause);
        var readings = new[] { await gen0, await gen1, await gen2, await heap, await loh, await poh, await fragmentation, await committed, await pause };
        var value = new ApiGc((await gen0).Data?.Value, (await gen1).Data?.Value, (await gen2).Data?.Value,
            (await heap).Data?.Value, (await loh).Data?.Value, (await poh).Data?.Value,
            (await fragmentation).Data?.Value, (await committed).Data?.Value, (await pause).Data?.Value);
        return SignalFrom(readings.Select(x => x.State), to, value, value.HeapBytes.HasValue || value.CommittedBytes.HasValue);
    }

    private async Task<DatabaseExperience> ReadDatabaseExperience(int hours, DateTimeOffset from, DateTimeOffset to,
        CancellationToken ct)
    {
        if (!TryPrometheus(out _, out _))
            return new(NoDatabasePressure(to), NoDatabaseEfficiency(to), NoDatabaseTrend(to), NoDatabaseStatements(to));

        var pressure = ReadDatabasePressure(to, ct);
        var efficiency = ReadDatabaseEfficiency(hours, to, ct);
        var trend = ReadDatabaseTrend(hours, from, to, ct);
        var statements = ReadDatabaseStatements(hours, to, ct);
        await Task.WhenAll(pressure, efficiency, trend, statements);
        return new(await pressure, await efficiency, await trend, await statements);
    }

    private async Task<Signal<DatabasePressure>> ReadDatabasePressure(DateTimeOffset to, CancellationToken ct)
    {
        var connections = QueryPromScalar($"sum(pg_stat_database_numbackends{{{DatabaseSelector}}})", to, ct);
        var active = QueryPromScalar($"sum(pg_stat_activity_count{{{DatabaseSelector},state=\"active\"}}) or vector(0)", to, ct);
        var waiting = QueryPromScalar($"sum(pg_stat_activity_count{{{DatabaseSelector},state=\"active\",wait_event_type=\"Lock\"}}) or vector(0)", to, ct);
        var locks = QueryPromScalar($"sum(pg_locks_count{{{DatabaseSelector}}}) or vector(0)", to, ct);
        await Task.WhenAll(connections, active, waiting, locks);
        var readings = new[] { await connections, await active, await waiting, await locks };
        var value = new DatabasePressure((await connections).Data?.Value, (await active).Data?.Value,
            (await waiting).Data?.Value, (await locks).Data?.Value);
        return SignalFrom(readings.Select(x => x.State), to, value,
            value.Connections.HasValue || value.ActiveSessions.HasValue);
    }

    private async Task<Signal<DatabaseEfficiency>> ReadDatabaseEfficiency(int hours, DateTimeOffset to,
        CancellationToken ct)
    {
        var cacheHit = QueryPromScalar(CacheHitQuery("[5m]"), to, ct);
        var deadlocks = QueryPromScalar($"sum(increase(pg_stat_database_deadlocks{{{DatabaseSelector}}}[{hours}h])) or vector(0)", to, ct);
        var rollbacks = QueryPromScalar($"sum(increase(pg_stat_database_xact_rollback{{{DatabaseSelector}}}[{hours}h])) or vector(0)", to, ct);
        var size = QueryPromScalar($"max(pg_database_size_bytes{{{DatabaseSelector}}})", to, ct);
        await Task.WhenAll(cacheHit, deadlocks, rollbacks, size);
        var readings = new[] { await cacheHit, await deadlocks, await rollbacks, await size };
        var value = new DatabaseEfficiency((await cacheHit).Data?.Value, (await deadlocks).Data?.Value,
            (await rollbacks).Data?.Value, (await size).Data?.Value);
        return SignalFrom(readings.Select(x => x.State), to, value,
            value.CacheHitPercent.HasValue || value.SizeBytes.HasValue);
    }

    private async Task<Signal<IReadOnlyList<DatabaseTrendPoint>>> ReadDatabaseTrend(int hours, DateTimeOffset from,
        DateTimeOffset to, CancellationToken ct)
    {
        var stepSeconds = hours switch { 1 => 60, 24 => 300, _ => 1800 };
        var connections = QueryPromRange($"sum(pg_stat_database_numbackends{{{DatabaseSelector}}})", from, to, stepSeconds, ct);
        var cacheHit = QueryPromRange(CacheHitQuery("[5m]"), from, to, stepSeconds, ct);
        var size = QueryPromRange($"max(pg_database_size_bytes{{{DatabaseSelector}}})", from, to, stepSeconds, ct);
        await Task.WhenAll(connections, cacheHit, size);

        var byTime = new Dictionary<DateTimeOffset, DatabaseTrendPoint>();
        ApplyDatabaseTrend(byTime, (await connections).Data, (point, value) => point with { Connections = value });
        ApplyDatabaseTrend(byTime, (await cacheHit).Data, (point, value) => point with { CacheHitPercent = value });
        ApplyDatabaseTrend(byTime, (await size).Data, (point, value) => point with { SizeBytes = value });
        var value = byTime.Values.OrderBy(x => x.At).ToList();
        return SignalFrom(new[] { await connections, await cacheHit, await size }.Select(x => x.State), to,
            (IReadOnlyList<DatabaseTrendPoint>)value, value.Count > 0);
    }

    private async Task<Signal<IReadOnlyList<DatabaseStatement>>> ReadDatabaseStatements(int hours,
        DateTimeOffset to, CancellationToken ct)
    {
        var duration = $"[{hours}h]";
        var totalTime = QueryPromRows($"topk(10, sum by (queryid) (increase(pg_stat_statements_seconds_total{{{DatabaseSelector}}}{duration})))",
            to, ct, "queryid");
        var calls = QueryPromRows($"sum by (queryid) (increase(pg_stat_statements_calls_total{{{DatabaseSelector}}}{duration}))",
            to, ct, "queryid");
        await Task.WhenAll(totalTime, calls);
        var times = (await totalTime).Data;
        if (times is null)
            return SignalFrom(new[] { await totalTime, await calls }.Select(x => x.State), to,
                (IReadOnlyList<DatabaseStatement>)Array.Empty<DatabaseStatement>(), false);

        var callsByQuery = (await calls).Data?.ToDictionary(x => x.Label, x => x.Value, StringComparer.Ordinal) ?? [];
        var queryIds = times.Select(x => x.Label).Where(IsQueryId).Distinct(StringComparer.Ordinal).ToArray();
        var previews = await ReadStatementQueries(queryIds, ct);
        var value = times.Where(x => IsQueryId(x.Label)).Select(x =>
        {
            var count = callsByQuery.GetValueOrDefault(x.Label);
            return new DatabaseStatement(x.Label, x.Value, count, count > 0 ? x.Value / count * 1000 : null,
                previews.GetValueOrDefault(x.Label) is { } query ? SqlPreview(query) : null);
        }).OrderByDescending(x => x.TotalSeconds).ToList();
        return SignalFrom(new[] { await totalTime, await calls }.Select(x => x.State), to,
            (IReadOnlyList<DatabaseStatement>)value, value.Count > 0);
    }

    public async Task<DatabaseStatementDetail?> ReadDatabaseStatementAsync(string queryId, CancellationToken ct)
    {
        if (!IsQueryId(queryId)) return null;
        var queries = await ReadStatementQueries([queryId], ct);
        return queries.GetValueOrDefault(queryId) is { } query ? new(queryId, query) : null;
    }

    private async Task<InfrastructureExperience> ReadInfrastructureExperience(int hours, DateTimeOffset from,
        DateTimeOffset to, CancellationToken ct)
    {
        if (!TryPrometheus(out _, out _))
            return new(NoInfrastructureCapacity(to), NoInfrastructureTrend(to), NoInfrastructureContainers(to));

        var capacity = ReadInfrastructureCapacity(to, ct);
        var trend = ReadInfrastructureTrend(hours, from, to, ct);
        var containers = ReadContainerUsage(to, ct);
        await Task.WhenAll(capacity, trend, containers);
        return new(await capacity, await trend, await containers);
    }

    private async Task<Signal<InfrastructureCapacity>> ReadInfrastructureCapacity(DateTimeOffset to,
        CancellationToken ct)
    {
        var cpu = QueryPromScalar($"100 - (avg(rate(node_cpu_seconds_total{{{HostSelector},mode=\"idle\"}}[5m])) * 100)", to, ct);
        var memoryTotal = QueryPromScalar($"max(node_memory_MemTotal_bytes{{{HostSelector}}})", to, ct);
        var memoryAvailable = QueryPromScalar($"max(node_memory_MemAvailable_bytes{{{HostSelector}}})", to, ct);
        var swapTotal = QueryPromScalar($"max(node_memory_SwapTotal_bytes{{{HostSelector}}})", to, ct);
        var swapFree = QueryPromScalar($"max(node_memory_SwapFree_bytes{{{HostSelector}}})", to, ct);
        var diskTotal = QueryPromScalar($"max(node_filesystem_size_bytes{{{HostSelector},mountpoint=\"/\",fstype!~\"tmpfs|overlay\"}})", to, ct);
        var diskAvailable = QueryPromScalar($"max(node_filesystem_avail_bytes{{{HostSelector},mountpoint=\"/\",fstype!~\"tmpfs|overlay\"}})", to, ct);
        var ioWait = QueryPromScalar($"avg(rate(node_cpu_seconds_total{{{HostSelector},mode=\"iowait\"}}[5m])) * 100", to, ct);
        var load1 = QueryPromScalar($"max(node_load1{{{HostSelector}}})", to, ct);
        var load5 = QueryPromScalar($"max(node_load5{{{HostSelector}}})", to, ct);
        var load15 = QueryPromScalar($"max(node_load15{{{HostSelector}}})", to, ct);
        await Task.WhenAll(cpu, memoryTotal, memoryAvailable, swapTotal, swapFree, diskTotal, diskAvailable,
            ioWait, load1, load5, load15);
        var readings = new[] { await cpu, await memoryTotal, await memoryAvailable, await swapTotal, await swapFree,
            await diskTotal, await diskAvailable, await ioWait, await load1, await load5, await load15 };
        var value = new InfrastructureCapacity((await cpu).Data?.Value, (await memoryTotal).Data?.Value,
            (await memoryAvailable).Data?.Value, (await swapTotal).Data?.Value, (await swapFree).Data?.Value,
            (await diskTotal).Data?.Value, (await diskAvailable).Data?.Value, (await ioWait).Data?.Value,
            (await load1).Data?.Value, (await load5).Data?.Value, (await load15).Data?.Value);
        return SignalFrom(readings.Select(x => x.State), to, value,
            value.CpuPercent.HasValue || value.MemoryTotalBytes.HasValue || value.DiskTotalBytes.HasValue);
    }

    private async Task<Signal<IReadOnlyList<InfrastructureTrendPoint>>> ReadInfrastructureTrend(int hours,
        DateTimeOffset from, DateTimeOffset to, CancellationToken ct)
    {
        var stepSeconds = hours switch { 1 => 60, 24 => 300, _ => 1800 };
        var cpu = QueryPromRange($"100 - (avg(rate(node_cpu_seconds_total{{{HostSelector},mode=\"idle\"}}[5m])) * 100)", from, to, stepSeconds, ct);
        var memory = QueryPromRange($"max(node_memory_MemTotal_bytes{{{HostSelector}}} - node_memory_MemAvailable_bytes{{{HostSelector}}})", from, to, stepSeconds, ct);
        var disk = QueryPromRange($"max(node_filesystem_size_bytes{{{HostSelector},mountpoint=\"/\",fstype!~\"tmpfs|overlay\"}} - node_filesystem_avail_bytes{{{HostSelector},mountpoint=\"/\",fstype!~\"tmpfs|overlay\"}})", from, to, stepSeconds, ct);
        var received = QueryPromRange($"sum(rate(node_network_receive_bytes_total{{{HostSelector},device!~\"lo|veth.*\"}}[5m]))", from, to, stepSeconds, ct);
        var transmitted = QueryPromRange($"sum(rate(node_network_transmit_bytes_total{{{HostSelector},device!~\"lo|veth.*\"}}[5m]))", from, to, stepSeconds, ct);
        await Task.WhenAll(cpu, memory, disk, received, transmitted);
        var points = new Dictionary<DateTimeOffset, InfrastructureTrendPoint>();
        ApplyInfrastructureTrend(points, (await cpu).Data, (point, value) => point with { CpuPercent = value });
        ApplyInfrastructureTrend(points, (await memory).Data, (point, value) => point with { MemoryUsedBytes = value });
        ApplyInfrastructureTrend(points, (await disk).Data, (point, value) => point with { DiskUsedBytes = value });
        ApplyInfrastructureTrend(points, (await received).Data, (point, value) => point with { NetworkReceiveBytesPerSecond = value });
        ApplyInfrastructureTrend(points, (await transmitted).Data, (point, value) => point with { NetworkTransmitBytesPerSecond = value });
        var value = points.Values.OrderBy(x => x.At).ToList();
        return SignalFrom(new[] { await cpu, await memory, await disk, await received, await transmitted }.Select(x => x.State), to,
            (IReadOnlyList<InfrastructureTrendPoint>)value, value.Count > 0);
    }

    private async Task<Signal<IReadOnlyList<ContainerUsage>>> ReadContainerUsage(DateTimeOffset to,
        CancellationToken ct)
    {
        var cpu = QueryPromRows($"sum by (name) (rate(container_cpu_usage_seconds_total{{{ContainerSelector}}}[5m])) * 100", to, ct, "name");
        var memory = QueryPromRows($"sum by (name) (container_memory_working_set_bytes{{{ContainerSelector}}})", to, ct, "name");
        var received = QueryPromRows($"sum by (name) (rate(container_network_receive_bytes_total{{{ContainerSelector}}}[5m]))", to, ct, "name");
        var transmitted = QueryPromRows($"sum by (name) (rate(container_network_transmit_bytes_total{{{ContainerSelector}}}[5m]))", to, ct, "name");
        var io = QueryPromRows($"sum by (name) (rate(container_fs_reads_bytes_total{{{ContainerSelector}}}[5m]) + rate(container_fs_writes_bytes_total{{{ContainerSelector}}}[5m]))", to, ct, "name");
        var started = QueryPromRows($"max by (name) (container_start_time_seconds{{{ContainerSelector}}})", to, ct, "name");
        await Task.WhenAll(cpu, memory, received, transmitted, io, started);
        var rows = new Dictionary<string, ContainerUsage>(StringComparer.Ordinal);
        ApplyContainers(rows, (await cpu).Data, (usage, value) => usage with { CpuPercent = value });
        ApplyContainers(rows, (await memory).Data, (usage, value) => usage with { MemoryBytes = value });
        ApplyContainers(rows, (await received).Data, (usage, value) => usage with { NetworkReceiveBytesPerSecond = value });
        ApplyContainers(rows, (await transmitted).Data, (usage, value) => usage with { NetworkTransmitBytesPerSecond = value });
        ApplyContainers(rows, (await io).Data, (usage, value) => usage with { IoBytesPerSecond = value });
        ApplyContainers(rows, (await started).Data, (usage, value) => usage with
        {
            StartedAt = value is > 0 and < 253402300799 ? DateTimeOffset.FromUnixTimeSeconds((long)value) : null
        });
        var value = rows.Values.OrderByDescending(x => x.CpuPercent ?? 0).ThenByDescending(x => x.MemoryBytes ?? 0)
            .ThenBy(x => x.Name, StringComparer.OrdinalIgnoreCase).Take(100).ToList();
        return SignalFrom(new[] { await cpu, await memory, await received, await transmitted, await io, await started }.Select(x => x.State), to,
            (IReadOnlyList<ContainerUsage>)value, value.Count > 0);
    }

    private async Task<IReadOnlyDictionary<string, string>> ReadStatementQueries(IEnumerable<string> queryIds,
        CancellationToken ct)
    {
        var ids = queryIds.Where(IsQueryId).Distinct(StringComparer.Ordinal).Take(10).ToArray();
        if (ids.Length == 0 || scopeFactory is null || !IsPostgres()) return new Dictionary<string, string>();

        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var connection = db.Database.GetDbConnection();
        await connection.OpenAsync(ct);
        await using var command = connection.CreateCommand();
        var parameters = new List<string>(ids.Length);
        for (var index = 0; index < ids.Length; index++)
        {
            var name = $"@queryId{index}";
            var parameter = command.CreateParameter();
            parameter.ParameterName = name;
            parameter.Value = ids[index];
            command.Parameters.Add(parameter);
            parameters.Add(name);
        }
        command.CommandText = $"""
            SELECT queryid::text, query
            FROM pg_stat_statements
            WHERE dbid = (SELECT oid FROM pg_database WHERE datname = current_database())
              AND queryid::text IN ({string.Join(", ", parameters)})
            """;
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            if (!reader.IsDBNull(0) && !reader.IsDBNull(1)) result[reader.GetString(0)] = reader.GetString(1);
        return result;
    }

    private async Task<Signal<NumericMetric>> QueryPromScalar(string query, DateTimeOffset to, CancellationToken ct)
    {
        if (!TryPrometheus(out var url, out var auth)) return new("noData", PrometheusSource, to, null);
        var path = $"api/v1/query?query={Uri.EscapeDataString(query)}&time={to.ToUnixTimeSeconds()}";
        return await Fetch<NumericMetric>(url!, path, auth!, PrometheusSource, to, root =>
        {
            if (root.GetProperty("status").GetString() != "success") throw new FormatException();
            var rows = root.GetProperty("data").GetProperty("result");
            if (rows.GetArrayLength() != 1) return null;
            return double.TryParse(rows[0].GetProperty("value")[1].GetString(), NumberStyles.Float,
                CultureInfo.InvariantCulture, out var value) && double.IsFinite(value) && value >= 0
                ? new(value) : null;
        }, ct);
    }

    private async Task<Signal<IReadOnlyList<MetricPoint>>> QueryPromRange(string query, DateTimeOffset from,
        DateTimeOffset to, int stepSeconds, CancellationToken ct)
    {
        if (!TryPrometheus(out var url, out var auth)) return new("noData", PrometheusSource, to, null);
        var path = $"api/v1/query_range?query={Uri.EscapeDataString(query)}&start={from.ToUnixTimeSeconds()}&end={to.ToUnixTimeSeconds()}&step={stepSeconds}";
        return await Fetch<IReadOnlyList<MetricPoint>>(url!, path, auth!, PrometheusSource, to, root =>
        {
            if (root.GetProperty("status").GetString() != "success") throw new FormatException();
            var rows = root.GetProperty("data").GetProperty("result");
            if (rows.GetArrayLength() != 1) return null;
            var points = new List<MetricPoint>();
            foreach (var value in rows[0].GetProperty("values").EnumerateArray())
            {
                if (!double.TryParse(value[1].GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)
                    || !double.IsFinite(parsed) || parsed < 0) throw new FormatException();
                points.Add(new(DateTimeOffset.FromUnixTimeSeconds(value[0].GetInt64()), parsed));
            }
            return points.Count == 0 ? null : points;
        }, ct);
    }

    private async Task<Signal<IReadOnlyList<LabeledMetric>>> QueryPromRows(string query, DateTimeOffset to,
        CancellationToken ct, string labelName = "http_route")
    {
        if (!TryPrometheus(out var url, out var auth)) return new("noData", PrometheusSource, to, null);
        var path = $"api/v1/query?query={Uri.EscapeDataString(query)}&time={to.ToUnixTimeSeconds()}";
        return await Fetch<IReadOnlyList<LabeledMetric>>(url!, path, auth!, PrometheusSource, to, root =>
        {
            if (root.GetProperty("status").GetString() != "success") throw new FormatException();
            var values = new List<LabeledMetric>();
            foreach (var row in root.GetProperty("data").GetProperty("result").EnumerateArray())
            {
                var label = row.GetProperty("metric").TryGetProperty(labelName, out var sourceLabel)
                    ? sourceLabel.GetString() : null;
                if (string.IsNullOrWhiteSpace(label)) continue;
                if (!double.TryParse(row.GetProperty("value")[1].GetString(), NumberStyles.Float,
                        CultureInfo.InvariantCulture, out var value) || !double.IsFinite(value) || value < 0)
                    throw new FormatException();
                values.Add(new(label, value));
            }
            return values.Count == 0 ? null : values;
        }, ct);
    }

    private static string LatencyQuery(double quantile) =>
        $"histogram_quantile({quantile.ToString(CultureInfo.InvariantCulture)}, sum by (le) (rate(http_server_request_duration_seconds_bucket{{{ProductRouteSelector}}}[5m]))) * 1000";

    private static string CacheHitQuery(string duration) =>
        $"100 * sum(rate(pg_stat_database_blks_hit{{{DatabaseSelector}}}{duration})) / clamp_min(sum(rate(pg_stat_database_blks_hit{{{DatabaseSelector}}}{duration})) + sum(rate(pg_stat_database_blks_read{{{DatabaseSelector}}}{duration})), 1)";

    private static void ApplyTrend(Dictionary<DateTimeOffset, ApiTrendPoint> target,
        IReadOnlyList<MetricPoint>? values, Func<ApiTrendPoint, double, ApiTrendPoint> update)
    {
        foreach (var value in values ?? [])
            if (target.TryGetValue(value.At, out var point)) target[value.At] = update(point, value.Value);
    }

    private static void ApplyHttpStatusHistory(Dictionary<DateTimeOffset, ApiHttpStatusPoint> target,
        IReadOnlyList<MetricPoint>? values, Func<ApiHttpStatusPoint, double, ApiHttpStatusPoint> update)
    {
        foreach (var value in values ?? [])
        {
            var point = target.GetValueOrDefault(value.At) ?? new(value.At, 0, 0, 0, 0);
            target[value.At] = update(point, value.Value);
        }
    }

    private static void ApplyDatabaseTrend(Dictionary<DateTimeOffset, DatabaseTrendPoint> target,
        IReadOnlyList<MetricPoint>? values, Func<DatabaseTrendPoint, double, DatabaseTrendPoint> update)
    {
        foreach (var value in values ?? [])
        {
            var point = target.GetValueOrDefault(value.At) ?? new(value.At, null, null, null);
            target[value.At] = update(point, value.Value);
        }
    }

    private static void ApplyInfrastructureTrend(Dictionary<DateTimeOffset, InfrastructureTrendPoint> target,
        IReadOnlyList<MetricPoint>? values, Func<InfrastructureTrendPoint, double, InfrastructureTrendPoint> update)
    {
        foreach (var value in values ?? [])
        {
            var point = target.GetValueOrDefault(value.At) ?? new(value.At, null, null, null, null, null);
            target[value.At] = update(point, value.Value);
        }
    }

    private static void ApplyContainers(Dictionary<string, ContainerUsage> target, IReadOnlyList<LabeledMetric>? rows,
        Func<ContainerUsage, double, ContainerUsage> update)
    {
        foreach (var row in rows ?? [])
        {
            if (string.IsNullOrWhiteSpace(row.Label) || row.Label is "/" or "<root>") continue;
            var usage = target.GetValueOrDefault(row.Label) ?? new(row.Label, null, null, null, null, null, null);
            target[row.Label] = update(usage, row.Value);
        }
    }

    private static bool IsInternalRoute(string route) =>
        route.StartsWith("api/Operations/", StringComparison.OrdinalIgnoreCase)
        || route.Contains("JobExecutor", StringComparison.OrdinalIgnoreCase);

    private bool IsPostgres() => string.Equals(configuration["DatabaseProvider"], "postgres",
        StringComparison.OrdinalIgnoreCase);

    private static bool IsQueryId(string? queryId) => long.TryParse(queryId, NumberStyles.Integer,
        CultureInfo.InvariantCulture, out _);

    private static string SqlPreview(string query)
    {
        var compact = string.Join(' ', query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return compact.Length <= 170 ? compact : $"{compact[..167]}…";
    }

    private static Signal<ApiLatency> NoApiLatency(DateTimeOffset to) => new("noData", PrometheusSource, to, null);
    private static Signal<ApiRuntime> NoApiRuntime(DateTimeOffset to) => new("noData", PrometheusSource, to, null);
    private static Signal<IReadOnlyList<ApiTrendPoint>> NoApiTrend(DateTimeOffset to) => new("noData", PrometheusSource, to, null);
    private static Signal<IReadOnlyList<ApiRouteMetric>> NoApiRoutes(DateTimeOffset to) => new("noData", PrometheusSource, to, null);
    private static Signal<IReadOnlyList<ApiHttpStatusPoint>> NoHttpStatusHistory(DateTimeOffset to) => new("noData", PrometheusSource, to, null);
    private static Signal<ApiGc> NoApiGc(DateTimeOffset to) => new("noData", PrometheusSource, to, null);
    private static Signal<DatabasePressure> NoDatabasePressure(DateTimeOffset to) => new("noData", PrometheusSource, to, null);
    private static Signal<DatabaseEfficiency> NoDatabaseEfficiency(DateTimeOffset to) => new("noData", PrometheusSource, to, null);
    private static Signal<IReadOnlyList<DatabaseTrendPoint>> NoDatabaseTrend(DateTimeOffset to) => new("noData", PrometheusSource, to, null);
    private static Signal<IReadOnlyList<DatabaseStatement>> NoDatabaseStatements(DateTimeOffset to) => new("noData", PrometheusSource, to, null);
    private static Signal<InfrastructureCapacity> NoInfrastructureCapacity(DateTimeOffset to) => new("noData", PrometheusSource, to, null);
    private static Signal<IReadOnlyList<InfrastructureTrendPoint>> NoInfrastructureTrend(DateTimeOffset to) => new("noData", PrometheusSource, to, null);
    private static Signal<IReadOnlyList<ContainerUsage>> NoInfrastructureContainers(DateTimeOffset to) => new("noData", PrometheusSource, to, null);

    private static Signal<T> SignalFrom<T>(IEnumerable<string> states, DateTimeOffset to,
        T value, bool hasData) where T : class
    {
        if (hasData) return new("ok", PrometheusSource, to, value);
        return new(states.Any(x => x == "unavailable") ? "unavailable" : "noData", PrometheusSource, to, null);
    }

    private bool TryPrometheus(out Uri? url, out AuthenticationHeaderValue? auth)
    {
        var user = configuration["EngineeringDashboard:Prometheus:ReadUser"];
        var token = configuration["EngineeringDashboard:Prometheus:ReadToken"];
        url = null;
        if (string.IsNullOrWhiteSpace(user) || string.IsNullOrWhiteSpace(token) || !TryBase("Prometheus", out url))
        {
            auth = null;
            return false;
        }
        auth = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes($"{user}:{token}")));
        return true;
    }

    private async Task<Signal<DbCheck>> ReadDb(DateTimeOffset to, CancellationToken ct)
    {
        const string source = "Teste pela aplicação";
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(4));
        try
        {
            var report = await healthChecks.CheckHealthAsync(x => x.Name == "npgsql", timeout.Token);
            if (!report.Entries.TryGetValue("npgsql", out var entry))
                return new("noData", source, to, null);
            var state = entry.Status switch
            {
                HealthStatus.Healthy => "ok",
                HealthStatus.Degraded => "warning",
                _ => "unhealthy"
            };
            return new(state, source, to, new(state, entry.Duration.TotalMilliseconds));
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new("unavailable", source, to, null);
        }
    }

    private async Task<Signal<ApiTraffic>> ReadTraffic(int hours, DateTimeOffset to, CancellationToken ct)
    {
        const string source = "Grafana Loki";
        var user = configuration["EngineeringDashboard:Loki:ReadUser"];
        var token = configuration["EngineeringDashboard:Loki:ReadToken"];
        if (string.IsNullOrWhiteSpace(user) || string.IsNullOrWhiteSpace(token)
            || !TryBase("Loki", out var url))
            return new("noData", source, to, null);

        var query = "sum by (code) (count_over_time({service_name=\"sharebook-api\"} |= \"responded \" "
            + "| regexp `responded (?P<code>[1-5][0-9]{2})` | code != \"\" [" + hours + "h]))";
        var path = $"loki/api/v1/query?query={Uri.EscapeDataString(query)}&time={to.ToUnixTimeMilliseconds()}000000";
        var auth = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes($"{user}:{token}")));
        return await Fetch<ApiTraffic>(url!, path, auth, source, to, root =>
        {
            if (root.GetProperty("status").GetString() != "success")
                throw new FormatException();
            long total = 0, errors = 0, limited = 0;
            foreach (var row in root.GetProperty("data").GetProperty("result").EnumerateArray())
            {
                if (!int.TryParse(row.GetProperty("metric").GetProperty("code").GetString(), out var code)
                    || !long.TryParse(row.GetProperty("value")[1].GetString(), NumberStyles.Integer,
                         CultureInfo.InvariantCulture, out var count) || count < 0)
                    throw new FormatException();
                total = checked(total + count);
                if (code is >= 500 and < 600) errors += count;
                if (code == 429) limited += count;
            }
            return total > 0 ? new(total, errors, limited) : null;
        }, ct);
    }

    private async Task<Signal<IReadOnlyList<MetricPoint>>> ReadHost(string metric, string field, double scale,
        DateTimeOffset from, DateTimeOffset to, int step, CancellationToken ct)
    {
        const string source = "Coolify Sentinel";
        var token = configuration["EngineeringDashboard:Sentinel:ReadToken"];
        if (string.IsNullOrWhiteSpace(token) || !TryBase("Sentinel", out var url))
            return new("noData", source, to, null);
        var q = $"api/{metric}/history?from={Uri.EscapeDataString(from.UtcDateTime.ToString("O"))}"
            + $"&to={Uri.EscapeDataString(to.UtcDateTime.ToString("O"))}&bucket_ms={step}";
        var signal = await Fetch<IReadOnlyList<MetricPoint>>(url!, q, new("Bearer", token), source, to, root =>
        {
            var values = new List<MetricPoint>();
            foreach (var row in root.EnumerateArray())
            {
                var raw = row.GetProperty(field);
                var value = raw.ValueKind == JsonValueKind.Number ? raw.GetDouble()
                    : double.Parse(raw.GetString()!, CultureInfo.InvariantCulture);
                var time = row.GetProperty("time").GetString();
                if (!double.IsFinite(value) || value < 0 || (metric == "cpu" && value > 100)
                    || !long.TryParse(time, NumberStyles.Integer, CultureInfo.InvariantCulture, out var epoch)
                    || epoch is < 0 or > 253402300799999) throw new FormatException();
                var at = DateTimeOffset.FromUnixTimeMilliseconds(epoch);
                if (at >= from.AddMilliseconds(-step) && at <= to)
                    values.Add(new(at, value * scale));
            }

            return values.Count == 0 ? null : values.OrderBy(x => x.At).TakeLast(200).ToList();
        }, ct);
        if (signal.Data is { Count: > 0 } data && to - data[^1].At > TimeSpan.FromMilliseconds(step * 3))
            return signal with { State = "stale" };
        return signal;
    }

    private bool TryBase(string source, out Uri? url)
    {
        var value = configuration[$"EngineeringDashboard:{source}:BaseUrl"];
        return Uri.TryCreate(value?.TrimEnd('/') + "/", UriKind.Absolute, out url)
            && (url.Scheme == Uri.UriSchemeHttps || (source == "Sentinel" && url.Scheme == Uri.UriSchemeHttp))
            && string.IsNullOrEmpty(url.UserInfo) && string.IsNullOrEmpty(url.Query)
            && string.IsNullOrEmpty(url.Fragment);
    }

    private async Task<Signal<T>> Fetch<T>(Uri url, string path, AuthenticationHeaderValue auth,
        string source, DateTimeOffset checkedAt, Func<JsonElement, T?> parse, CancellationToken ct) where T : class
    {
        try
        {
            using var client = factory.CreateClient("engineering-telemetry");
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(url, path));
            request.Headers.Authorization = auth;
            using var response = await client.SendAsync(request, ct);
            if (!response.IsSuccessStatusCode)
                return new("unavailable", source, checkedAt, null);
            using var json = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(ct));
            var data = parse(json.RootElement);
            return new(data is null ? "noData" : "ok", source, checkedAt, data);
        }
        catch (Exception e) when (!ct.IsCancellationRequested && (e is HttpRequestException or IOException
            or OperationCanceledException or JsonException or FormatException or InvalidOperationException
            or KeyNotFoundException or OverflowException))
        {
            return new("unavailable", source, checkedAt, null);
        }
    }
}
