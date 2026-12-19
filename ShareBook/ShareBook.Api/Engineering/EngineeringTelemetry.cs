using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Diagnostics.HealthChecks;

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
public sealed record LabeledMetric(string Label, double Value);
public sealed record ApiExperience(Signal<ApiLatency> Latency, Signal<ApiRuntime> Runtime,
    Signal<IReadOnlyList<ApiTrendPoint>> Trend, Signal<IReadOnlyList<ApiRouteMetric>> Routes,
    Signal<IReadOnlyList<ApiHttpStatusPoint>> HttpStatusHistory, Signal<ApiGc> Gc);
public sealed record DbCheck(string Status, double DurationMs);
public sealed record MetricPoint(DateTimeOffset At, double Value);
public sealed record DependencySignal(string Name, string Impact, string State, string Source, DateTimeOffset CheckedAt);
public sealed record EngineeringSnapshot(DateTimeOffset From, DateTimeOffset To,
    Signal<ApiTraffic> Api, Signal<NumericMetric> Latency, Signal<DbCheck> Database,
    Signal<IReadOnlyList<MetricPoint>> Cpu, Signal<IReadOnlyList<MetricPoint>> Memory,
    IReadOnlyList<DependencySignal> Dependencies, Signal<NumericMetric> LastBackup, Signal<NumericMetric> LastRestore,
    ApiExperience ApiExperience);

public sealed class EngineeringTelemetry(IHttpClientFactory factory, IConfiguration configuration,
    HealthCheckService healthChecks, TimeProvider timeProvider, IMemoryCache cache)
{
    private const string PrometheusSource = "Grafana Prometheus";
    private const string ProductRouteSelector = "service_name=\"sharebook-api\",http_route!~\"api/Operations/.*|.*JobExecutor.*\"";
    private const string AllApiSelector = "service_name=\"sharebook-api\"";
    private static readonly (string Key, string Name, string Impact)[] Dependencies =
    [
        ("S3", "S3 / PDFs", "Leitura de arquivos"),
        ("Sqs", "SQS", "Atraso dos jobs"),
        ("Smtp", "SMTP / Stalwart", "Confirmação e reenvio"),
        ("Tracking", "Muambator / Correios", "Rastreios e CEP")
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
            var latency = ReadProm("ApiP95Milliseconds", hours, to, ct);
            var backup = ReadProm("LastBackupUnixSeconds", hours, to, ct);
            var restore = ReadProm("LastRestoreUnixSeconds", hours, to, ct);
            var dependencies = Task.WhenAll(Dependencies.Select(async d =>
            {
                var reading = await ReadProm(d.Key, hours, to, ct);
                var state = reading.Data?.Value switch { 1 => "ok", 0 => "unhealthy", null => reading.State, _ => "noData" };
                return new DependencySignal(d.Name, d.Impact, state, reading.Source, reading.CheckedAt);
            }));
            await Task.WhenAll(api, db, cpu, memory, apiExperience, latency, dependencies, backup, restore);
            var snapshot = new EngineeringSnapshot(from, to, await api, await latency, await db,
                await cpu, await memory, await dependencies, await backup, await restore, await apiExperience);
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
        CancellationToken ct)
    {
        if (!TryPrometheus(out var url, out var auth)) return new("noData", PrometheusSource, to, null);
        var path = $"api/v1/query?query={Uri.EscapeDataString(query)}&time={to.ToUnixTimeSeconds()}";
        return await Fetch<IReadOnlyList<LabeledMetric>>(url!, path, auth!, PrometheusSource, to, root =>
        {
            if (root.GetProperty("status").GetString() != "success") throw new FormatException();
            var values = new List<LabeledMetric>();
            foreach (var row in root.GetProperty("data").GetProperty("result").EnumerateArray())
            {
                var label = row.GetProperty("metric").TryGetProperty("http_route", out var route)
                    ? route.GetString() : null;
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

    private static bool IsInternalRoute(string route) =>
        route.StartsWith("api/Operations/", StringComparison.OrdinalIgnoreCase)
        || route.Contains("JobExecutor", StringComparison.OrdinalIgnoreCase);

    private static Signal<ApiLatency> NoApiLatency(DateTimeOffset to) => new("noData", PrometheusSource, to, null);
    private static Signal<ApiRuntime> NoApiRuntime(DateTimeOffset to) => new("noData", PrometheusSource, to, null);
    private static Signal<IReadOnlyList<ApiTrendPoint>> NoApiTrend(DateTimeOffset to) => new("noData", PrometheusSource, to, null);
    private static Signal<IReadOnlyList<ApiRouteMetric>> NoApiRoutes(DateTimeOffset to) => new("noData", PrometheusSource, to, null);
    private static Signal<IReadOnlyList<ApiHttpStatusPoint>> NoHttpStatusHistory(DateTimeOffset to) => new("noData", PrometheusSource, to, null);
    private static Signal<ApiGc> NoApiGc(DateTimeOffset to) => new("noData", PrometheusSource, to, null);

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
