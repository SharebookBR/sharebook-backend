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
public sealed record DbCheck(string Status, double DurationMs);
public sealed record MetricPoint(DateTimeOffset At, double Value);
public sealed record DependencySignal(string Name, string Impact, string State, string Source, DateTimeOffset CheckedAt);
public sealed record EngineeringSnapshot(DateTimeOffset From, DateTimeOffset To,
    Signal<ApiTraffic> Api, Signal<NumericMetric> Latency, Signal<DbCheck> Database,
    Signal<IReadOnlyList<MetricPoint>> Cpu, Signal<IReadOnlyList<MetricPoint>> Memory,
    IReadOnlyList<DependencySignal> Dependencies, Signal<NumericMetric> LastBackup, Signal<NumericMetric> LastRestore);

public sealed class EngineeringTelemetry(IHttpClientFactory factory, IConfiguration configuration,
    HealthCheckService healthChecks, TimeProvider timeProvider, IMemoryCache cache)
{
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
            var latency = ReadProm("ApiP95Milliseconds", hours, to, ct);
            var backup = ReadProm("LastBackupUnixSeconds", hours, to, ct);
            var restore = ReadProm("LastRestoreUnixSeconds", hours, to, ct);
            var dependencies = Task.WhenAll(Dependencies.Select(async d =>
            {
                var reading = await ReadProm(d.Key, hours, to, ct);
                var state = reading.Data?.Value switch { 1 => "ok", 0 => "unhealthy", null => reading.State, _ => "noData" };
                return new DependencySignal(d.Name, d.Impact, state, reading.Source, reading.CheckedAt);
            }));
            await Task.WhenAll(api, db, cpu, memory, latency, dependencies, backup, restore);
            var snapshot = new EngineeringSnapshot(from, to, await api, await latency, await db,
                await cpu, await memory, await dependencies, await backup, await restore);
            cache.Set(key, snapshot, TimeSpan.FromSeconds(45));
            return snapshot;
        }
        finally { gate.Release(); }
    }

    private async Task<Signal<NumericMetric>> ReadProm(string metric, int hours, DateTimeOffset to, CancellationToken ct)
    {
        const string source = "Grafana Prometheus";
        var user = configuration["EngineeringDashboard:Prometheus:ReadUser"];
        var token = configuration["EngineeringDashboard:Prometheus:ReadToken"];
        var query = configuration[$"EngineeringDashboard:Prometheus:Queries:{metric}"];
        if (string.IsNullOrWhiteSpace(user) || string.IsNullOrWhiteSpace(token) ||
            string.IsNullOrWhiteSpace(query) || !TryBase("Prometheus", out var url))
            return new("noData", source, to, null);
        query = query.Replace("{hours}", hours.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal);
        var path = $"api/v1/query?query={Uri.EscapeDataString(query)}&time={to.ToUnixTimeSeconds()}";
        var auth = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes($"{user}:{token}")));
        return await Fetch<NumericMetric>(url!, path, auth, source, to, root =>
        {
            if (root.GetProperty("status").GetString() != "success") throw new FormatException();
            var rows = root.GetProperty("data").GetProperty("result");
            if (rows.GetArrayLength() != 1) return null;
            return double.TryParse(rows[0].GetProperty("value")[1].GetString(), NumberStyles.Float,
                CultureInfo.InvariantCulture, out var value) && double.IsFinite(value) && value >= 0
                ? new(value) : null;
        }, ct);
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
