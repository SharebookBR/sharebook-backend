using System;
using ShareBook.Service.Analytics;
using Xunit;

namespace ShareBook.Test.Unit.Services;

public class AnalyticsWeekCalendarTests
{
    [Fact]
    public void Stale_snapshot_keeps_iso_year_and_coverage_across_sao_paulo_midnight()
    {
        var dashboard = new AnalyticsDashboardDto
        {
            Sessions = [new WeeklyPoint { Label = "2026-W53", Value = 31 }]
        };
        var sunday = new DateTimeOffset(2027, 1, 4, 2, 59, 59, TimeSpan.Zero);
        var monday = sunday.AddSeconds(1);

        Assert.Equal(new DateOnly(2027, 1, 3), AnalyticsWeekCalendar.PropertyDate(sunday));
        Assert.Equal(new DateOnly(2027, 1, 4), AnalyticsWeekCalendar.PropertyDate(monday));
        Assert.Equal("2026-W53", AnalyticsWeekCalendar.Create(new DateOnly(2026, 10, 9),
            new DateOnly(2027, 1, 1), dashboard).CurrentWeekKey);

        var snapshot = AnalyticsWeekCalendar.Create(new DateOnly(2026, 10, 11),
            AnalyticsWeekCalendar.PropertyDate(sunday), dashboard);
        Assert.Equal("America/Sao_Paulo", snapshot.TimeZone);
        Assert.Equal("2026-W53", snapshot.CurrentWeekKey);
        Assert.Equal(new AnalyticsWeek("2026-W53", new DateOnly(2026, 12, 28), new DateOnly(2027, 1, 3),
            "2026-W52", false), Assert.Single(snapshot.Weeks));

        var cached = snapshot.WithCurrentWeek(monday);
        Assert.Equal("2027-W01", cached.CurrentWeekKey);
        Assert.Equal(new DateOnly(2027, 1, 3), cached.ReportEndDate);
        Assert.False(Assert.Single(cached.Weeks).IsComplete);

        dashboard.Downloads = [new WeeklyPoint { Label = "2027-W01", Value = 1 }];
        var refreshed = AnalyticsWeekCalendar.Create(new DateOnly(2026, 10, 12),
            AnalyticsWeekCalendar.PropertyDate(monday), dashboard);
        Assert.Collection(refreshed.Weeks,
            week =>
            {
                Assert.Equal("2026-W53", week.Key);
                Assert.True(week.IsComplete);
            },
            week =>
            {
                Assert.Equal("2027-W01", week.Key);
                Assert.Equal("2026-W53", week.PreviousWeekKey);
                Assert.False(week.IsComplete);
            });
    }

    [Fact]
    public void Weeks_are_the_union_of_reported_keys_without_filling_missing_weeks()
    {
        var dashboard = new AnalyticsDashboardDto
        {
            Sessions = [new WeeklyPoint { Label = "2026-W46", Value = 5 }],
            Downloads = [new WeeklyPoint { Label = "2026-W49", Value = 1 }],
            Logins = [new WeeklyPoint { Label = "2026-W50", Value = 1 }],
            Signups = [new WeeklyPoint { Label = "2026-W51", Value = 1 }],
            TopBooksByViewsPerWeek = { ["2026-W45"] = [new BookMetric()] },
            TopBooksByDownloadsPerWeek = { ["2026-W49"] = [new BookMetric()] },
            EventSummaryPerWeek = { ["2026-W46"] = [new EventMetric()] },
            PhysicalShelfBooksPerWeek = { ["2026-W52"] = [new PhysicalShelfBookMetric()] },
            HomeShelfBooksPerWeek = { ["2026-W53"] = new() { ["physical"] = [new PhysicalShelfBookMetric()] } }
        };

        var snapshot = AnalyticsWeekCalendar.Create(new DateOnly(2026, 11, 4), new DateOnly(2027, 1, 2), dashboard);

        Assert.Collection(snapshot.Weeks,
            week =>
            {
                Assert.Equal("2026-W45", week.Key);
                Assert.Equal(new DateOnly(2026, 11, 2), week.StartDate);
                Assert.False(week.IsComplete); // Snapshot starts Wednesday.
            },
            week => Assert.True(week.IsComplete),
            week =>
            {
                Assert.Equal("2026-W49", week.Key);
                Assert.Equal("2026-W48", week.PreviousWeekKey); // Not the previous observed key.
            },
            week => Assert.Equal("2026-W50", week.Key),
            week => Assert.Equal("2026-W51", week.Key),
            week => Assert.Equal("2026-W52", week.Key),
            week => Assert.Equal("2026-W53", week.Key));
    }
}
