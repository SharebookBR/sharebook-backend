using Google.Analytics.Data.V1Beta;
using Google.Apis.Auth.OAuth2;
using Grpc.Auth;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using ShareBook.Domain.Enums;

namespace ShareBook.Service.Analytics;

public class AnalyticsService(
    IOptions<GA4Settings> settings,
    IMemoryCache cache,
    ISearchConsoleService searchConsoleService,
    IAnalyticsBookCatalogMetadataService catalogMetadataService,
    ILogger<AnalyticsService> logger) : IAnalyticsService
{
    private const string PropertyId = "386966473";
    private readonly DashboardCache _legacy = new("ga4_dashboard");
    private readonly DashboardCache _iso = new("ga4_dashboard_iso");
    private const string PrelaunchInterestStartDate = "2026-10-20";
    private static readonly TimeSpan CacheDuration = TimeSpan.FromHours(24);
    private static readonly TimeSpan StaleFallbackDuration = TimeSpan.FromHours(1);

    private readonly GA4Settings _settings = settings.Value;
    private readonly IMemoryCache _cache = cache;
    private readonly ISearchConsoleService _searchConsoleService = searchConsoleService;
    private readonly IAnalyticsBookCatalogMetadataService _catalogMetadataService = catalogMetadataService;
    private readonly ILogger<AnalyticsService> _logger = logger;
    // Negotiated payloads must never share cache or in-flight refresh state.
    private sealed class DashboardCache(string key)
    {
        public string Key { get; } = key;
        public Task<AnalyticsDashboardDto>? RefreshTask { get; set; }
        public AnalyticsDashboardDto? LastSuccessfulSnapshot { get; set; }
        public DateTimeOffset? LastSuccessfulRefreshAtUtc { get; set; }
    }

    public async Task<AnalyticsDashboardDto> GetDashboardAsync(bool isoWeeks = false)
    {
        var state = isoWeeks ? _iso : _legacy;
        AnalyticsDashboardDto dashboard;
        if (_cache.TryGetValue(state.Key, out AnalyticsDashboardDto? cached) && cached != null)
        {
            _logger.LogInformation(
                "Analytics dashboard cache hit. CacheAgeSeconds={CacheAgeSeconds}",
                GetCacheAgeSeconds(state));
            dashboard = cached;
        }
        else
        {
            _logger.LogInformation("Analytics dashboard cache miss. Source={Source}", "request");
            dashboard = await RefreshAsync(state, "request");
        }

        await EnrichViewMetadataSafeAsync(dashboard);
        // The report bounds are frozen; the current week can change while serving a stale snapshot.
        return dashboard.WeekCalendar is { } calendar
            ? dashboard with { WeekCalendar = calendar.WithCurrentWeek(DateTimeOffset.UtcNow) }
            : dashboard;
    }

    public async Task WarmCacheAsync(string source, CancellationToken cancellationToken = default)
    {
        _logger.LogInformation("Analytics dashboard cache warm requested. Source={Source}", source);
        await RefreshAsync(_iso, source, force: true, cancellationToken);
    }

    private async Task<AnalyticsDashboardDto> RefreshAsync(
        DashboardCache state,
        string source,
        bool force = false,
        CancellationToken cancellationToken = default)
    {
        Task<AnalyticsDashboardDto> refreshTask;

        lock (state)
        {
            if (state.RefreshTask is { IsCompleted: false })
            {
                _logger.LogInformation(
                    "Analytics dashboard refresh already in progress. Source={Source}",
                    source);
                refreshTask = state.RefreshTask;
            }
            else if (!force && _cache.TryGetValue(state.Key, out AnalyticsDashboardDto? cached) && cached != null)
            {
                return cached;
            }
            else
            {
                state.RefreshTask = RefreshCoreAsync(state, source);
                refreshTask = state.RefreshTask;
            }
        }

        return await refreshTask.WaitAsync(cancellationToken);
    }

    private async Task<AnalyticsDashboardDto> RefreshCoreAsync(DashboardCache state, string source)
    {
        var stopwatch = Stopwatch.StartNew();
        _logger.LogInformation(
            "Analytics dashboard refresh started. Source={Source}",
            source);

        try
        {
            var client = BuildClient();
            var dto = await FetchAsync(client, state == _iso);

            _cache.Set(state.Key, dto, CacheDuration);
            state.LastSuccessfulSnapshot = dto;
            state.LastSuccessfulRefreshAtUtc = DateTimeOffset.UtcNow;

            _logger.LogInformation(
                "Analytics dashboard refresh succeeded. Source={Source} ElapsedMs={ElapsedMs} CacheDurationHours={CacheDurationHours}",
                source,
                stopwatch.Elapsed.TotalMilliseconds,
                CacheDuration.TotalHours);

            return dto;
        }
        catch (Exception exception)
        {
            if (_cache.TryGetValue(state.Key, out AnalyticsDashboardDto? cached) && cached != null)
            {
                _logger.LogWarning(
                    exception,
                    "Analytics dashboard refresh failed; preserving current cache. Source={Source} ElapsedMs={ElapsedMs} SnapshotAgeSeconds={SnapshotAgeSeconds}",
                    source,
                    stopwatch.Elapsed.TotalMilliseconds,
                    GetCacheAgeSeconds(state));
                return cached;
            }

            if (state.LastSuccessfulSnapshot != null)
            {
                _cache.Set(state.Key, state.LastSuccessfulSnapshot, StaleFallbackDuration);
                _logger.LogWarning(
                    exception,
                    "Analytics dashboard refresh failed; serving stale snapshot. Source={Source} ElapsedMs={ElapsedMs} SnapshotAgeSeconds={SnapshotAgeSeconds}",
                    source,
                    stopwatch.Elapsed.TotalMilliseconds,
                    GetCacheAgeSeconds(state));
                return state.LastSuccessfulSnapshot;
            }

            _logger.LogError(
                exception,
                "Analytics dashboard refresh failed with no snapshot available. Source={Source} ElapsedMs={ElapsedMs}",
                source,
                stopwatch.Elapsed.TotalMilliseconds);
            throw;
        }
        finally
        {
            lock (state)
            {
                state.RefreshTask = null;
            }
        }
    }

    private static double? GetCacheAgeSeconds(DashboardCache state)
    {
        return state.LastSuccessfulRefreshAtUtc.HasValue
            ? (DateTimeOffset.UtcNow - state.LastSuccessfulRefreshAtUtc.Value).TotalSeconds
            : null;
    }

    private BetaAnalyticsDataClient BuildClient()
    {
        var json = Encoding.UTF8.GetString(Convert.FromBase64String(_settings.CredentialsBase64));
        var credential = CredentialFactory.FromJson<ServiceAccountCredential>(json)
            .ToGoogleCredential()
            .CreateScoped("https://www.googleapis.com/auth/analytics.readonly");

        return new BetaAnalyticsDataClientBuilder
        {
            ChannelCredentials = credential.ToChannelCredentials()
        }.Build();
    }

    private async Task<AnalyticsDashboardDto> FetchAsync(BetaAnalyticsDataClient client, bool isoWeeks)
    {
        var searchConsoleTask = MeasureAsync("search_console", FetchSearchConsoleSafeAsync);
        var property = $"properties/{PropertyId}";
        var reportDate = AnalyticsWeekCalendar.PropertyDate(DateTimeOffset.UtcNow);
        var reportStart = reportDate.AddDays(-84);
        var dateRange = isoWeeks
            ? new DateRange { StartDate = AnalyticsWeekCalendar.DateString(reportStart), EndDate = AnalyticsWeekCalendar.DateString(reportDate) }
            : new DateRange { StartDate = "84daysAgo", EndDate = "today" };

        var sessions = await MeasureAsync("ga4.sessions_by_week", () => FetchWeeklyMetricAsync(client, property, dateRange, isoWeeks, "sessions"));
        var downloads = await MeasureAsync("ga4.downloads_by_week", () => FetchWeeklyEventAsync(client, property, dateRange, isoWeeks, "ebook_download"));
        var totalDownloads = await MeasureAsync("ga4.total_downloads", () => FetchEventTotalAsync(client, property, dateRange, "ebook_download"));
        var totalLogins = await MeasureAsync("ga4.total_logins", () => FetchEventTotalAsync(client, property, dateRange, "login"));
        var totalSignups = await MeasureAsync("ga4.total_signups", () => FetchEventTotalAsync(client, property, dateRange, "sign_up"));
        var loginsByWeek = await MeasureAsync("ga4.logins_by_week", () => FetchWeeklyEventAsync(client, property, dateRange, isoWeeks, "login"));
        var signupsByWeek = await MeasureAsync("ga4.signups_by_week", () => FetchWeeklyEventAsync(client, property, dateRange, isoWeeks, "sign_up"));
        var topViews = await MeasureAsync("ga4.top_books_by_views", () => FetchTopBooksAsync(client, property, dateRange, byDownload: false));
        var topDownloads = await MeasureAsync("ga4.top_books_by_downloads", () => FetchTopBooksAsync(client, property, dateRange, byDownload: true));
        var topViewsPerWeek = await MeasureAsync("ga4.top_books_by_views_per_week", () => FetchTopBooksWeeklyAsync(client, property, dateRange, isoWeeks, byDownload: false));
        var topDownloadsPerWeek = await MeasureAsync("ga4.top_books_by_downloads_per_week", () => FetchTopBooksWeeklyAsync(client, property, dateRange, isoWeeks, byDownload: true));
        var eventSummary = await MeasureAsync("ga4.event_summary", () => FetchEventSummaryAsync(client, property, dateRange));
        var eventSummaryPerWeek = await MeasureAsync("ga4.event_summary_per_week", () => FetchEventSummaryWeeklyAsync(client, property, dateRange, isoWeeks));
        var homeShelfBooks = await MeasureAsync("ga4.home_shelf_books", () => FetchHomeShelfBooksAsync(client, property, dateRange));
        var homeShelfBooksPerWeek = await MeasureAsync("ga4.home_shelf_books_per_week", () => FetchHomeShelfBooksWeeklyAsync(client, property, dateRange, isoWeeks));
        var physicalShelfBooks = homeShelfBooks.GetValueOrDefault("physical", []);
        var physicalShelfBooksPerWeek = homeShelfBooksPerWeek.ToDictionary(
            pair => pair.Key,
            pair => pair.Value.GetValueOrDefault("physical", []));
        var prelaunchInterestFunnel = await MeasureAsync("ga4.prelaunch_interest_funnel", () => FetchPrelaunchInterestFunnelAsync(client, property));
        var searchAnalytics = await MeasureAsync("ga4.search_analytics", () => FetchSearchAnalyticsAsync(client, property));

        var dashboard = new AnalyticsDashboardDto
        {
            Sessions = sessions,
            Downloads = downloads,
            TotalDownloads = totalDownloads,
            TotalLogins = totalLogins,
            TotalSignups = totalSignups,
            Logins = loginsByWeek,
            Signups = signupsByWeek,
            TopBooksByViews = topViews,
            TopBooksByDownloads = topDownloads,
            TopBooksByViewsPerWeek = topViewsPerWeek,
            TopBooksByDownloadsPerWeek = topDownloadsPerWeek,
            EventSummary = eventSummary,
            EventSummaryPerWeek = eventSummaryPerWeek,
            PhysicalShelfBooks = physicalShelfBooks,
            PhysicalShelfBooksPerWeek = physicalShelfBooksPerWeek,
            HomeShelfBooks = homeShelfBooks,
            HomeShelfBooksPerWeek = homeShelfBooksPerWeek,
            PrelaunchInterestFunnel = prelaunchInterestFunnel,
            SearchAnalytics = searchAnalytics,
            SearchConsole = await searchConsoleTask
        };

        return isoWeeks
            ? dashboard with { WeekCalendar = AnalyticsWeekCalendar.Create(reportStart, reportDate, dashboard) }
            : dashboard;
    }

    private async Task<T> MeasureAsync<T>(string operation, Func<Task<T>> action)
    {
        var stopwatch = Stopwatch.StartNew();

        try
        {
            var result = await action();
            _logger.LogInformation(
                "Analytics dashboard dependency completed. Operation={Operation} ElapsedMs={ElapsedMs}",
                operation,
                stopwatch.Elapsed.TotalMilliseconds);
            return result;
        }
        catch (Exception exception)
        {
            _logger.LogWarning(
                exception,
                "Analytics dashboard dependency failed. Operation={Operation} ElapsedMs={ElapsedMs}",
                operation,
                stopwatch.Elapsed.TotalMilliseconds);
            throw;
        }
    }

    private async Task<SearchConsoleAnalytics> FetchSearchConsoleSafeAsync()
    {
        try
        {
            return await _searchConsoleService.GetOverviewAsync();
        }
        catch (Exception exception)
        {
            _logger.LogWarning(
                exception,
                "Search Console indisponivel; mantendo o dashboard com dados do GA4.");
            return new SearchConsoleAnalytics();
        }
    }

    private async Task<SearchAnalytics> FetchSearchAnalyticsAsync(
        BetaAnalyticsDataClient client, string property)
    {
        // Date ranges are inclusive in GA4: today + 29 previous days = 30 days.
        var dateRange = new DateRange { StartDate = "29daysAgo", EndDate = "today" };
        var eventFilter = new FilterExpression
        {
            Filter = new Filter
            {
                FieldName = "eventName",
                StringFilter = new Filter.Types.StringFilter
                {
                    Value = "search",
                    MatchType = Filter.Types.StringFilter.Types.MatchType.Exact
                }
            }
        };

        var totalsResponse = await client.RunReportAsync(new RunReportRequest
        {
            Property = property,
            DateRanges = { dateRange },
            Metrics = { new Metric { Name = "eventCount" }, new Metric { Name = "totalUsers" } },
            DimensionFilter = eventFilter
        });

        var termsResponse = await client.RunReportAsync(new RunReportRequest
        {
            Property = property,
            DateRanges = { dateRange },
            Dimensions = { new Dimension { Name = "customEvent:search_term" } },
            Metrics = { new Metric { Name = "eventCount" }, new Metric { Name = "totalUsers" } },
            DimensionFilter = eventFilter,
            OrderBys =
            {
                new OrderBy
                {
                    Metric = new OrderBy.Types.MetricOrderBy { MetricName = "eventCount" },
                    Desc = true
                }
            },
            Limit = 10
        });

        var devicesResponse = await client.RunReportAsync(new RunReportRequest
        {
            Property = property,
            DateRanges = { dateRange },
            Dimensions = { new Dimension { Name = "deviceCategory" } },
            Metrics = { new Metric { Name = "eventCount" }, new Metric { Name = "totalUsers" } },
            DimensionFilter = eventFilter,
            OrderBys =
            {
                new OrderBy
                {
                    Metric = new OrderBy.Types.MetricOrderBy { MetricName = "eventCount" },
                    Desc = true
                }
            }
        });

        var totals = totalsResponse.Rows.FirstOrDefault();

        return new SearchAnalytics
        {
            TotalSearches = totals is null ? 0 : int.Parse(totals.MetricValues[0].Value),
            Users = totals is null ? 0 : int.Parse(totals.MetricValues[1].Value),
            DistinctTerms = termsResponse.RowCount,
            TopTerms = termsResponse.Rows.Select(row => new SearchTermMetric
            {
                Term = row.DimensionValues[0].Value,
                Count = int.Parse(row.MetricValues[0].Value),
                Users = int.Parse(row.MetricValues[1].Value)
            }).ToList(),
            Devices = devicesResponse.Rows.Select(row => new SearchDeviceMetric
            {
                Device = row.DimensionValues[0].Value,
                Count = int.Parse(row.MetricValues[0].Value),
                Users = int.Parse(row.MetricValues[1].Value)
            }).ToList()
        };
    }

    private static Dimension[] WeekDimensions(bool isoWeeks) => isoWeeks
        ? [new Dimension { Name = "isoYearIsoWeek" }]
        : [new Dimension { Name = "year" }, new Dimension { Name = "week" }];

    private static int WeekDimensionCount(bool isoWeeks) => isoWeeks ? 1 : 2;

    private static string WeekKey(Row row, bool isoWeeks) => isoWeeks
        ? row.DimensionValues[0].Value.Insert(4, "-W") // GA4 isoYearIsoWeek: YYYYWW
        : $"{row.DimensionValues[0].Value}-W{row.DimensionValues[1].Value.PadLeft(2, '0')}";

    private async Task<List<WeeklyPoint>> FetchWeeklyMetricAsync(
        BetaAnalyticsDataClient client, string property, DateRange dateRange, bool isoWeeks, string metric)
    {
        var response = await client.RunReportAsync(new RunReportRequest
        {
            Property = property,
            DateRanges = { dateRange },
            Dimensions = { WeekDimensions(isoWeeks) },
            Metrics = { new Metric { Name = metric } }
        });

        return response.Rows.Select(row => new WeeklyPoint
        {
            Label = WeekKey(row, isoWeeks),
            Value = int.Parse(row.MetricValues[0].Value)
        }).OrderBy(point => point.Label, StringComparer.Ordinal).ToList();
    }

    private async Task<List<WeeklyPoint>> FetchWeeklyEventAsync(
        BetaAnalyticsDataClient client, string property, DateRange dateRange, bool isoWeeks, string eventName)
    {
        var response = await client.RunReportAsync(new RunReportRequest
        {
            Property = property,
            DateRanges = { dateRange },
            Dimensions = { WeekDimensions(isoWeeks) },
            Metrics = { new Metric { Name = "eventCount" } },
            DimensionFilter = new FilterExpression
            {
                Filter = new Filter
                {
                    FieldName = "eventName",
                    StringFilter = new Filter.Types.StringFilter
                    {
                        Value = eventName,
                        MatchType = Filter.Types.StringFilter.Types.MatchType.Exact
                    }
                }
            }
        });

        return response.Rows.Select(row => new WeeklyPoint
        {
            Label = WeekKey(row, isoWeeks),
            Value = int.Parse(row.MetricValues[0].Value)
        }).OrderBy(point => point.Label, StringComparer.Ordinal).ToList();
    }

    private async Task<int> FetchEventTotalAsync(
        BetaAnalyticsDataClient client, string property, DateRange dateRange, string eventName)
    {
        var response = await client.RunReportAsync(new RunReportRequest
        {
            Property = property,
            DateRanges = { dateRange },
            Dimensions = { new Dimension { Name = "eventName" } },
            Metrics = { new Metric { Name = "eventCount" } },
            DimensionFilter = new FilterExpression
            {
                Filter = new Filter
                {
                    FieldName = "eventName",
                    StringFilter = new Filter.Types.StringFilter
                    {
                        Value = eventName,
                        MatchType = Filter.Types.StringFilter.Types.MatchType.Exact
                    }
                }
            }
        });

        return response.Rows.FirstOrDefault() is { } row
            ? int.Parse(row.MetricValues[0].Value)
            : 0;
    }

    private async Task<PrelaunchInterestFunnel> FetchPrelaunchInterestFunnelAsync(
        BetaAnalyticsDataClient client, string property)
    {
        var startDate = DateOnly.Parse(PrelaunchInterestStartDate);
        var saoPaulo = TimeZoneInfo.FindSystemTimeZoneById("America/Sao_Paulo");
        var today = TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, saoPaulo).Date;

        if (today < startDate.ToDateTime(TimeOnly.MinValue).Date)
        {
            return new PrelaunchInterestFunnel { StartDate = PrelaunchInterestStartDate };
        }

        // Both sides intentionally share this exact fixed window. Using the
        // same range prevents old subscribe events from inflating the rate.
        var dateRange = new DateRange
        {
            StartDate = PrelaunchInterestStartDate,
            EndDate = today.ToString("yyyy-MM-dd")
        };

        var clicksTask = FetchEventTotalAsync(client, property, dateRange, "release_interest_click");
        var conversionsTask = FetchEventTotalAsync(client, property, dateRange, "release_interest_subscribe");
        await Task.WhenAll(clicksTask, conversionsTask);

        return new PrelaunchInterestFunnel
        {
            StartDate = PrelaunchInterestStartDate,
            Clicks = clicksTask.Result,
            Conversions = conversionsTask.Result
        };
    }

    private async Task<List<BookMetric>> FetchTopBooksAsync(
        BetaAnalyticsDataClient client, string property, DateRange dateRange, bool byDownload)
    {
        var request = new RunReportRequest
        {
            Property = property,
            DateRanges = { dateRange },
            Dimensions = { new Dimension { Name = "pagePath" } },
            Metrics = { new Metric { Name = byDownload ? "eventCount" : "screenPageViews" } },
            DimensionFilter = new FilterExpression
            {
                Filter = new Filter
                {
                    FieldName = byDownload ? "eventName" : "pagePath",
                    StringFilter = new Filter.Types.StringFilter
                    {
                        Value = byDownload ? "ebook_download" : "/livros/",
                        MatchType = byDownload
                            ? Filter.Types.StringFilter.Types.MatchType.Exact
                            : Filter.Types.StringFilter.Types.MatchType.BeginsWith
                    }
                }
            },
            OrderBys =
            {
                new OrderBy
                {
                    Metric = new OrderBy.Types.MetricOrderBy { MetricName = byDownload ? "eventCount" : "screenPageViews" },
                    Desc = true
                }
            },
            Limit = 10
        };

        var response = await client.RunReportAsync(request);

        return response.Rows.Select(row =>
        {
            var path = row.DimensionValues[0].Value;
            var slug = path.TrimEnd('/').Split('/').Last();
            var title = string.IsNullOrEmpty(slug)
                ? path
                : System.Globalization.CultureInfo.CurrentCulture.TextInfo.ToTitleCase(slug.Replace("-", " "));
            return new BookMetric
            {
                Path = path,
                Title = title,
                Count = int.Parse(row.MetricValues[0].Value)
            };
        }).ToList();
    }

    private async Task<Dictionary<string, List<BookMetric>>> FetchTopBooksWeeklyAsync(
        BetaAnalyticsDataClient client, string property, DateRange dateRange, bool isoWeeks, bool byDownload)
    {
        var request = new RunReportRequest
        {
            Property = property,
            DateRanges = { dateRange },
            Dimensions =
            {
                WeekDimensions(isoWeeks),
                new Dimension { Name = "pagePath" }
            },
            Metrics = { new Metric { Name = byDownload ? "eventCount" : "screenPageViews" } },
            DimensionFilter = new FilterExpression
            {
                Filter = new Filter
                {
                    FieldName = byDownload ? "eventName" : "pagePath",
                    StringFilter = new Filter.Types.StringFilter
                    {
                        Value = byDownload ? "ebook_download" : "/livros/",
                        MatchType = byDownload
                            ? Filter.Types.StringFilter.Types.MatchType.Exact
                            : Filter.Types.StringFilter.Types.MatchType.BeginsWith
                    }
                }
            },
            Limit = 500
        };

        var response = await client.RunReportAsync(request);

        var grouped = new Dictionary<string, List<BookMetric>>();

        foreach (var row in response.Rows)
        {
            var weekKey = WeekKey(row, isoWeeks);
            var path = row.DimensionValues[WeekDimensionCount(isoWeeks)].Value;
            var slug = path.TrimEnd('/').Split('/').Last();
            var title = string.IsNullOrEmpty(slug)
                ? path
                : System.Globalization.CultureInfo.CurrentCulture.TextInfo.ToTitleCase(slug.Replace("-", " "));
            var count = int.Parse(row.MetricValues[0].Value);

            if (!grouped.ContainsKey(weekKey))
                grouped[weekKey] = new List<BookMetric>();

            grouped[weekKey].Add(new BookMetric { Path = path, Title = title, Count = count });
        }

        foreach (var key in grouped.Keys.ToList())
            grouped[key] = grouped[key].OrderByDescending(b => b.Count).Take(10).ToList();

        return grouped;
    }

    private async Task EnrichViewMetadataAsync(
        List<BookMetric> allTimeViews,
        Dictionary<string, List<BookMetric>> weeklyViews)
    {
        var viewMetrics = allTimeViews
            .Concat(weeklyViews.Values.SelectMany(metrics => metrics))
            .ToList();
        var metadataBySlug = await _catalogMetadataService.GetBySlugAsync(
            viewMetrics.Select(metric => ExtractSlug(metric.Path)));

        foreach (var metric in viewMetrics)
        {
            if (!metadataBySlug.TryGetValue(ExtractSlug(metric.Path), out var metadata))
                continue;

            metric.Type = metadata.Type.ToString();
            metric.IsScheduled = metadata.Status == BookStatus.Scheduled;
        }
    }

    private async Task EnrichViewMetadataSafeAsync(AnalyticsDashboardDto dashboard)
    {
        var stopwatch = Stopwatch.StartNew();
        var viewMetrics = dashboard.TopBooksByViews
            .Concat(dashboard.TopBooksByViewsPerWeek.Values.SelectMany(metrics => metrics));

        foreach (var metric in viewMetrics)
        {
            metric.Type = null;
            metric.IsScheduled = false;
        }

        try
        {
            await EnrichViewMetadataAsync(dashboard.TopBooksByViews, dashboard.TopBooksByViewsPerWeek);
            _logger.LogInformation(
                "Analytics dashboard dependency completed. Operation={Operation} ElapsedMs={ElapsedMs}",
                "catalog.analytics_view_metadata",
                stopwatch.Elapsed.TotalMilliseconds);
        }
        catch (Exception exception)
        {
            _logger.LogWarning(
                exception,
                "Catalog metadata unavailable; serving analytics dashboard without book badges. ElapsedMs={ElapsedMs}",
                stopwatch.Elapsed.TotalMilliseconds);
        }
    }

    private async Task MeasureAsync(string operation, Func<Task> action)
    {
        var stopwatch = Stopwatch.StartNew();

        try
        {
            await action();
            _logger.LogInformation(
                "Analytics dashboard dependency completed. Operation={Operation} ElapsedMs={ElapsedMs}",
                operation,
                stopwatch.Elapsed.TotalMilliseconds);
        }
        catch (Exception exception)
        {
            _logger.LogWarning(
                exception,
                "Analytics dashboard dependency failed. Operation={Operation} ElapsedMs={ElapsedMs}",
                operation,
                stopwatch.Elapsed.TotalMilliseconds);
            throw;
        }
    }

    private static string ExtractSlug(string path)
    {
        var normalizedPath = path.Split('?', 2)[0].TrimEnd('/');
        return normalizedPath.Split('/').LastOrDefault() ?? string.Empty;
    }

    private static readonly List<string> TrackedEvents =
    [
        "ebook_download", "amazon_click", "share_modal_open",
        "social_share", "search", "login", "sign_up",
        "book_request_modal_open", "book_request_success", "book_request_error",
        "release_interest_click", "release_interest_subscribe",
        "vakinha_banner_view", "vakinha_cta_click"
    ];

    private static readonly IReadOnlyDictionary<string, string> HomeShelfEventToShelf =
        new Dictionary<string, string>
        {
            ["physical_shelf_book_impression"] = "physical",
            ["physical_shelf_book_click"] = "physical",
            ["hunger_games_shelf_book_impression"] = "hunger_games",
            ["hunger_games_shelf_book_click"] = "hunger_games",
            ["witches_shelf_book_impression"] = "witches",
            ["witches_shelf_book_click"] = "witches",
            ["children_shelf_book_impression"] = "children",
            ["children_shelf_book_click"] = "children",
            ["dangerous_love_shelf_book_impression"] = "dangerous_love",
            ["dangerous_love_shelf_book_click"] = "dangerous_love",
            ["top_downloads_30d_shelf_book_impression"] = "top_downloads_30d",
            ["top_downloads_30d_shelf_book_click"] = "top_downloads_30d",
            ["new_digital_shelf_book_impression"] = "new_digital",
            ["new_digital_shelf_book_click"] = "new_digital",
            ["weekly_surprise_shelf_book_impression"] = "weekly_surprise",
            ["weekly_surprise_shelf_book_click"] = "weekly_surprise"
        };

    private const int HomeShelfMaximumPosition = 12;

    private static readonly List<string> HomeShelfEvents =
    [
        .. HomeShelfEventToShelf.Keys,
        .. HomeShelfEventToShelf.Values
            .Distinct()
            .SelectMany(shelfId => Enumerable.Range(1, HomeShelfMaximumPosition)
                .SelectMany(position => new[]
                {
                    $"shelf_{shelfId}_p{position}_impression",
                    $"shelf_{shelfId}_p{position}_click"
                }))
    ];

    private async Task<Dictionary<string, List<PhysicalShelfBookMetric>>> FetchHomeShelfBooksAsync(
        BetaAnalyticsDataClient client, string property, DateRange dateRange)
    {
        var response = await client.RunReportAsync(new RunReportRequest
        {
            Property = property,
            DateRanges = { dateRange },
            Dimensions =
            {
                new Dimension { Name = "eventName" },
                new Dimension { Name = "customEvent:book_slug" },
                new Dimension { Name = "customEvent:book_title" }
            },
            Metrics = { new Metric { Name = "eventCount" } },
            DimensionFilter = HomeShelfEventsFilter(),
            Limit = 1500
        });

        return BuildHomeShelfBookMetrics(response.Rows, eventNameIndex: 0, slugIndex: 1, titleIndex: 2);
    }

    private async Task<Dictionary<string, Dictionary<string, List<PhysicalShelfBookMetric>>>> FetchHomeShelfBooksWeeklyAsync(
        BetaAnalyticsDataClient client, string property, DateRange dateRange, bool isoWeeks)
    {
        var response = await client.RunReportAsync(new RunReportRequest
        {
            Property = property,
            DateRanges = { dateRange },
            Dimensions =
            {
                WeekDimensions(isoWeeks),
                new Dimension { Name = "eventName" },
                new Dimension { Name = "customEvent:book_slug" },
                new Dimension { Name = "customEvent:book_title" }
            },
            Metrics = { new Metric { Name = "eventCount" } },
            DimensionFilter = HomeShelfEventsFilter(),
            Limit = 1500
        });

        var firstDetail = WeekDimensionCount(isoWeeks);
        return response.Rows
            .GroupBy(row => WeekKey(row, isoWeeks))
            .ToDictionary(
                group => group.Key,
                group => BuildHomeShelfBookMetrics(group, firstDetail, firstDetail + 1, firstDetail + 2));
    }

    private static FilterExpression HomeShelfEventsFilter() => new()
    {
        Filter = new Filter
        {
            FieldName = "eventName",
            InListFilter = new Filter.Types.InListFilter { Values = { HomeShelfEvents } }
        }
    };

    private static Dictionary<string, List<PhysicalShelfBookMetric>> BuildHomeShelfBookMetrics(
        IEnumerable<Row> rows,
        int eventNameIndex,
        int slugIndex,
        int titleIndex)
    {
        var metricsByShelfAndBookPosition = new Dictionary<string, Dictionary<string, PhysicalShelfBookMetric>>();

        foreach (var row in rows)
        {
            var eventName = row.DimensionValues[eventNameIndex].Value;
            if (!TryGetHomeShelfEventContext(eventName, out var shelfId, out var position, out var isImpression))
                continue;

            var slug = row.DimensionValues[slugIndex].Value;
            if (string.IsNullOrWhiteSpace(slug) || slug == "(not set)")
                continue;

            if (!metricsByShelfAndBookPosition.TryGetValue(shelfId, out var metricsByBookPosition))
            {
                metricsByBookPosition = new Dictionary<string, PhysicalShelfBookMetric>();
                metricsByShelfAndBookPosition[shelfId] = metricsByBookPosition;
            }

            var metricKey = $"{slug}:{position?.ToString() ?? "unknown"}";
            if (!metricsByBookPosition.TryGetValue(metricKey, out var metric))
            {
                metric = new PhysicalShelfBookMetric { Slug = slug, Position = position };
                metricsByBookPosition[metricKey] = metric;
            }

            var title = row.DimensionValues[titleIndex].Value;
            if (!string.IsNullOrWhiteSpace(title) && title != "(not set)")
                metric.Title = title;

            var eventCount = int.Parse(row.MetricValues[0].Value);
            if (isImpression)
            {
                metric.Impressions += eventCount;
            }
            else if (eventName.EndsWith("_click", StringComparison.Ordinal))
            {
                metric.Clicks += eventCount;
            }
        }

        return metricsByShelfAndBookPosition.ToDictionary(
            pair => pair.Key,
            pair => pair.Value.Values
                .OrderByDescending(metric => metric.Impressions)
                .ThenByDescending(metric => metric.Clicks)
                .ThenBy(metric => metric.Position)
                .ThenBy(metric => metric.Title)
                .ToList());
    }

    private static bool TryGetHomeShelfEventContext(
        string eventName,
        out string shelfId,
        out int? position,
        out bool isImpression)
    {
        if (HomeShelfEventToShelf.TryGetValue(eventName, out var legacyShelfId))
        {
            shelfId = legacyShelfId;
            position = null;
            isImpression = eventName.EndsWith("_impression", StringComparison.Ordinal);
            return true;
        }

        var match = System.Text.RegularExpressions.Regex.Match(
            eventName,
            "^shelf_(?<shelf>.+)_p(?<position>[1-9][0-9]*)_(?<interaction>impression|click)$",
            System.Text.RegularExpressions.RegexOptions.CultureInvariant);

        if (!match.Success || !int.TryParse(match.Groups["position"].Value, out var parsedPosition))
        {
            shelfId = string.Empty;
            position = null;
            isImpression = false;
            return false;
        }

        shelfId = match.Groups["shelf"].Value;
        position = parsedPosition;
        isImpression = match.Groups["interaction"].Value == "impression";
        return true;
    }

    private async Task<List<EventMetric>> FetchEventSummaryAsync(
        BetaAnalyticsDataClient client, string property, DateRange dateRange)
    {
        var response = await client.RunReportAsync(new RunReportRequest
        {
            Property = property,
            DateRanges = { dateRange },
            Dimensions = { new Dimension { Name = "eventName" } },
            Metrics = { new Metric { Name = "eventCount" }, new Metric { Name = "totalUsers" } },
            DimensionFilter = new FilterExpression
            {
                Filter = new Filter
                {
                    FieldName = "eventName",
                    InListFilter = new Filter.Types.InListFilter { Values = { TrackedEvents } }
                }
            }
        });

        var dict = response.Rows.ToDictionary(
            r => r.DimensionValues[0].Value,
            r => new EventMetric
            {
                EventName = r.DimensionValues[0].Value,
                Count = int.Parse(r.MetricValues[0].Value),
                Users = int.Parse(r.MetricValues[1].Value)
            });

        return TrackedEvents.Select(e => dict.TryGetValue(e, out var m) ? m : new EventMetric { EventName = e }).ToList();
    }

    private async Task<Dictionary<string, List<EventMetric>>> FetchEventSummaryWeeklyAsync(
        BetaAnalyticsDataClient client, string property, DateRange dateRange, bool isoWeeks)
    {
        var response = await client.RunReportAsync(new RunReportRequest
        {
            Property = property,
            DateRanges = { dateRange },
            Dimensions =
            {
                WeekDimensions(isoWeeks),
                new Dimension { Name = "eventName" }
            },
            Metrics = { new Metric { Name = "eventCount" }, new Metric { Name = "totalUsers" } },
            DimensionFilter = new FilterExpression
            {
                Filter = new Filter
                {
                    FieldName = "eventName",
                    InListFilter = new Filter.Types.InListFilter { Values = { TrackedEvents } }
                }
            }
        });

        var grouped = new Dictionary<string, Dictionary<string, EventMetric>>();

        foreach (var row in response.Rows)
        {
            var weekKey = WeekKey(row, isoWeeks);
            var eventName = row.DimensionValues[WeekDimensionCount(isoWeeks)].Value;

            if (!grouped.ContainsKey(weekKey))
                grouped[weekKey] = new Dictionary<string, EventMetric>();

            grouped[weekKey][eventName] = new EventMetric
            {
                EventName = eventName,
                Count = int.Parse(row.MetricValues[0].Value),
                Users = int.Parse(row.MetricValues[1].Value)
            };
        }

        return grouped.ToDictionary(
            kv => kv.Key,
            kv => isoWeeks
                ? TrackedEvents.Where(kv.Value.ContainsKey).Select(e => kv.Value[e]).ToList()
                : TrackedEvents.Select(e => kv.Value.TryGetValue(e, out var m) ? m : new EventMetric { EventName = e }).ToList()
        );
    }
}
