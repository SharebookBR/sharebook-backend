using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using ShareBook.Api.Engineering;
using Xunit;

namespace ShareBook.Test.Unit.Engineering;

public class EngineeringTelemetryTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 18, 17, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task Missing_config_does_not_report_zero_or_healthy()
    {
        using var handler = new SourceHandler(_ => throw new InvalidOperationException("No fetch expected"));
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var result = await Create(handler, cache, false).ReadAsync(24, CancellationToken.None);
        Assert.Null(result.Api.Data);
        Assert.Equal("noData", result.Api.State);
        Assert.All(result.Dependencies, dependency => Assert.Equal("noData", dependency.State));
        Assert.Equal("ok", result.Database.State);
    }

    [Fact]
    public async Task Aggregates_Loki_and_keeps_unavailable_and_stale_signals_independent()
    {
        using var handler = new SourceHandler(request => request.RequestUri.AbsolutePath switch
        {
            "/loki/api/v1/query" => Response("""
                {"status":"success","data":{"result":[
                  {"metric":{"code":"200"},"value":[1797613200,"90"]},
                  {"metric":{"code":"500"},"value":[1797613200,"8"]},
                  {"metric":{"code":"429"},"value":[1797613200,"2"]}
                ]}}
                """),
            "/api/cpu/history" => Response("""[{"time":"1797611400000","percent":"42.50"}]"""),
            "/api/memory/history" => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable),
            _ => throw new InvalidOperationException("Unexpected request")
        });
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var sut = Create(handler, cache, true);
        var result = await sut.ReadAsync(1, CancellationToken.None);
        Assert.Equal(new ApiTraffic(100, 8, 2), result.Api.Data);
        Assert.Equal("stale", result.Cpu.State);
        Assert.Equal(42.5, Assert.Single(result.Cpu.Data).Value);
        Assert.Equal("unavailable", result.Memory.State);
        Assert.Same(result, await sut.ReadAsync(1, CancellationToken.None));
    }

    [Fact]
    public async Task Empty_successful_log_query_is_no_data_not_zero_errors()
    {
        using var handler = new SourceHandler(_ => Response("""{"status":"success","data":{"result":[]}}"""));
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var result = await Create(handler, cache, true, sentinel: false).ReadAsync(24, CancellationToken.None);
        Assert.Null(result.Api.Data);
        Assert.Equal("noData", result.Api.State);
    }

    [Fact]
    public async Task Reads_product_api_telemetry_without_mixing_internal_routes_into_latency()
    {
        using var handler = new SourceHandler(request =>
        {
            var query = Uri.UnescapeDataString(request.RequestUri!.Query);
            if (request.RequestUri.AbsolutePath == "/api/v1/query_range")
                return Response("""{"status":"success","data":{"result":[{"metric":{},"values":[[1797611400,"1"],[1797611700,"2"]]}]}}""");
            if (query.Contains("sum by (http_route)", StringComparison.Ordinal))
                return Response("""{"status":"success","data":{"result":[{"metric":{"http_route":"api/Book/Slug/{slug}"},"value":[1797613200,"42"]},{"metric":{"http_route":"api/Operations/JobExecutor"},"value":[1797613200,"5"]}]}}""");
            return Response("""{"status":"success","data":{"result":[{"metric":{},"value":[1797613200,"12.5"]}]}}""");
        });
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var result = await Create(handler, cache, false, prometheus: true).ReadAsync(24, CancellationToken.None);

        Assert.Equal(12.5, result.ApiExperience.Latency.Data!.P95Milliseconds);
        Assert.Equal(2, result.ApiExperience.Trend.Data!.Count);
        Assert.Contains(result.ApiExperience.Routes.Data!, route => route.Route == "api/Book/Slug/{slug}" && !route.IsInternal);
        Assert.Contains(result.ApiExperience.Routes.Data!, route => route.Route == "api/Operations/JobExecutor" && route.IsInternal);
        Assert.Equal(2, result.ApiExperience.HttpStatusHistory.Data!.Count);
        Assert.Equal(12.5, result.ApiExperience.Gc.Data!.HeapBytes);
    }

    [Fact]
    public async Task Reads_database_pressure_efficiency_and_statement_ids_without_sql_text()
    {
        using var handler = new SourceHandler(request =>
        {
            var query = Uri.UnescapeDataString(request.RequestUri!.Query);
            if (request.RequestUri.AbsolutePath == "/api/v1/query_range")
                return Response("""{"status":"success","data":{"result":[{"metric":{},"values":[[1797611400,"1"],[1797611700,"2"]]}]}}""");
            if (query.Contains("pg_stat_statements_seconds_total", StringComparison.Ordinal))
                return Response("""{"status":"success","data":{"result":[{"metric":{"queryid":"42"},"value":[1797613200,"9"]}]}}""");
            if (query.Contains("pg_stat_statements_calls_total", StringComparison.Ordinal))
                return Response("""{"status":"success","data":{"result":[{"metric":{"queryid":"42"},"value":[1797613200,"3"]}]}}""");
            return Response("""{"status":"success","data":{"result":[{"metric":{},"value":[1797613200,"2"]}]}}""");
        });
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var result = await Create(handler, cache, false, prometheus: true).ReadAsync(24, CancellationToken.None);

        Assert.Equal(2, result.DatabaseExperience.Pressure.Data!.Connections);
        Assert.Equal(2, result.DatabaseExperience.Efficiency.Data!.CacheHitPercent);
        var statement = Assert.Single(result.DatabaseExperience.Statements.Data!);
        Assert.Equal("42", statement.QueryId);
        Assert.Equal(3000, statement.AverageMilliseconds);
        Assert.Null(statement.QueryPreview);
        Assert.Equal(2, result.DatabaseExperience.Trend.Data!.Count);
    }

    private static EngineeringTelemetry Create(SourceHandler handler, MemoryCache cache, bool configured,
        bool sentinel = true, bool prometheus = false)
    {
        var values = new Dictionary<string, string>();
        if (configured)
        {
            values["EngineeringDashboard:Loki:BaseUrl"] = "https://loki.example.test/";
            values["EngineeringDashboard:Loki:ReadUser"] = "sample";
            values["EngineeringDashboard:Loki:ReadToken"] = "example-only";
        }
        if (configured && sentinel)
        {
            values["EngineeringDashboard:Sentinel:BaseUrl"] = "http://sentinel.example.test/";
            values["EngineeringDashboard:Sentinel:ReadToken"] = "example-only";
        }
        if (prometheus)
        {
            values["EngineeringDashboard:Prometheus:BaseUrl"] = "https://prometheus.example.test/";
            values["EngineeringDashboard:Prometheus:ReadUser"] = "sample";
            values["EngineeringDashboard:Prometheus:ReadToken"] = "example-only";
        }
        return new EngineeringTelemetry(new SourceFactory(handler),
            new ConfigurationBuilder().AddInMemoryCollection(values).Build(), new DbService(),
            new FixedTime(), cache);
    }

    private static HttpResponseMessage Response(string text) => new(HttpStatusCode.OK) { Content = new StringContent(text) };

    private sealed class FixedTime : TimeProvider { public override DateTimeOffset GetUtcNow() => Now; }

    private sealed class SourceHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            => Task.FromResult(respond(request));
    }

    private sealed class SourceFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class DbService : HealthCheckService
    {
        public override Task<HealthReport> CheckHealthAsync(Func<HealthCheckRegistration, bool> predicate,
            CancellationToken ct = default)
        {
            var entry = new HealthReportEntry(HealthStatus.Healthy, null, TimeSpan.FromMilliseconds(4), null,
                new Dictionary<string, object>());
            return Task.FromResult(new HealthReport(new Dictionary<string, HealthReportEntry> { ["npgsql"] = entry },
                TimeSpan.FromMilliseconds(4)));
        }
    }
}
