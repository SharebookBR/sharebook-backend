using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace ShareBook.Service.Analytics;

public record AnalyticsWeekCalendar(
    string TimeZone,
    string CurrentWeekKey,
    DateOnly ReportStartDate,
    DateOnly ReportEndDate,
    IReadOnlyList<AnalyticsWeek> Weeks)
{
    private const string PropertyTimeZoneId = "America/Sao_Paulo";
    private static readonly TimeZoneInfo PropertyTimeZone = TimeZoneInfo.FindSystemTimeZoneById(PropertyTimeZoneId);

    public static DateOnly PropertyDate(DateTimeOffset instant) =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(instant, PropertyTimeZone).DateTime);

    public static string DateString(DateOnly date) => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    public AnalyticsWeekCalendar WithCurrentWeek(DateTimeOffset instant) =>
        this with { CurrentWeekKey = WeekKey(PropertyDate(instant)) };

    public static AnalyticsWeekCalendar Create(DateOnly reportStart, DateOnly reportEnd, AnalyticsDashboardDto dashboard)
    {
        var observed = new[] { dashboard.Sessions, dashboard.Downloads, dashboard.Logins, dashboard.Signups }
            .SelectMany(series => series.Select(point => point.Label))
            .Concat(dashboard.TopBooksByViewsPerWeek.Keys)
            .Concat(dashboard.TopBooksByDownloadsPerWeek.Keys)
            .Concat(dashboard.EventSummaryPerWeek.Keys)
            .Concat(dashboard.PhysicalShelfBooksPerWeek.Keys)
            .Concat(dashboard.HomeShelfBooksPerWeek.Keys)
            .ToHashSet(StringComparer.Ordinal);
        var weeks = new List<AnalyticsWeek>();
        var firstMonday = reportStart.AddDays(-((int)reportStart.DayOfWeek + 6) % 7);
        for (var monday = firstMonday; monday <= reportEnd; monday = monday.AddDays(7))
        {
            var key = WeekKey(monday);
            if (!observed.Contains(key))
                continue;

            var sunday = monday.AddDays(6);
            // The request's end date is the property’s snapshot day, not a complete day.
            // A closed week can still lack full coverage due to the start cutoff or a stale snapshot.
            weeks.Add(new AnalyticsWeek(key, monday, sunday, WeekKey(monday.AddDays(-7)),
                reportStart <= monday && sunday < reportEnd));
        }

        return new AnalyticsWeekCalendar(PropertyTimeZoneId, WeekKey(reportEnd), reportStart, reportEnd, weeks);
    }

    private static string WeekKey(DateOnly date)
    {
        var timestamp = date.ToDateTime(TimeOnly.MinValue);
        return FormattableString.Invariant($"{ISOWeek.GetYear(timestamp):D4}-W{ISOWeek.GetWeekOfYear(timestamp):D2}");
    }
}

public record AnalyticsWeek(string Key, DateOnly StartDate, DateOnly EndDate, string PreviousWeekKey, bool IsComplete);
