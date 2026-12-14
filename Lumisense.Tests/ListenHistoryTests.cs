using System;
using Lumisense;
using Xunit;

namespace Lumisense.Tests;

public class ListenHistoryTests
{
    [Fact]
    public void AddListenSeconds_AccumulatesPerDay()
    {
        var settings = new AppSettings();
        settings.AddListenSeconds(30.4, new DateTime(2026, 12, 1, 10, 0, 0));
        settings.AddListenSeconds(29.6, new DateTime(2026, 12, 1, 23, 0, 0));
        settings.AddListenSeconds(10, new DateTime(2026, 12, 2, 1, 0, 0));

        Assert.Equal(60, settings.ListenSecondsByDay["2026-12-01"]);
        Assert.Equal(10, settings.ListenSecondsByDay["2026-12-02"]);
    }

    [Fact]
    public void AddListenSeconds_IgnoresZeroAndKeepsOnlyLastYear()
    {
        var settings = new AppSettings();
        settings.AddListenSeconds(0.2, new DateTime(2026, 1, 1));
        Assert.Empty(settings.ListenSecondsByDay);

        var start = new DateTime(2025, 1, 1);
        for (int i = 0; i < AppSettings.ListenHistoryMaxDays + 20; i++)
            settings.AddListenSeconds(5, start.AddDays(i));

        Assert.Equal(AppSettings.ListenHistoryMaxDays, settings.ListenSecondsByDay.Count);
        Assert.False(settings.ListenSecondsByDay.ContainsKey("2025-01-01"));
    }
}
