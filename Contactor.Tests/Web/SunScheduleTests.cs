using Contactor.Tests.Boards;
using Contactor.Web;
using Contactor.Web.Features.BoardRules;
using Contactor.Web.Features.Boards;
using Contactor.Web.Features.Events;
using Contactor.Web.Features.Groups;
using Contactor.Web.Features.Languages;
using Contactor.Web.Features.Location;
using Contactor.Web.Features.Relays;
using Contactor.Web.Features.Schedules;
using Contactor.Web.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Contactor.Tests.Web;

/// <summary>Schedules that follow sunrise or sunset (Issue #652): the sun's times, the midnight rule and saving.</summary>
public sealed class SunScheduleTests
{
    private const string John = "john@example.com";

    private static readonly TimeZoneInfo Stockholm = TimeZoneInfo.FindSystemTimeZoneById("Europe/Stockholm");
    private static readonly AppLocation InStockholm = new(null, 59.3293, 18.0686);
    private static readonly AppLocation InKiruna = new(null, 67.8558, 20.2253);

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    // The expected times are from another calculator (the astral library, 3.2), to the second; ours rounds to the minute.
    [Theory]
    [InlineData("Europe/Stockholm", 59.3293, 18.0686, "2026-12-11", "08:34:18", "14:47:21")]
    [InlineData("Europe/Stockholm", 59.3293, 18.0686, "2026-06-21", "03:31:27", "22:07:37")]
    [InlineData("Europe/Stockholm", 59.3293, 18.0686, "2026-03-29", "06:23:31", "19:22:51")]
    [InlineData("Europe/Stockholm", 59.3293, 18.0686, "2026-10-25", "06:49:52", "16:12:38")]
    [InlineData("Australia/Sydney", -33.8688, 151.2093, "2026-12-11", "05:37:41", "19:58:54")]
    [InlineData("America/New_York", 40.7128, -74.006, "2026-12-11", "07:10:13", "16:28:23")]
    public void Should_FindSunriseAndSunset_AsAnotherCalculatorDoes(string zoneId, double latitude, double longitude, string date, string sunrise, string sunset)
    {
        var zone = TimeZoneInfo.FindSystemTimeZoneById(zoneId);
        var day = DateOnly.Parse(date, System.Globalization.CultureInfo.InvariantCulture);

        AssertNear(day, sunrise, SunCalculator.Sunrise(day, latitude, longitude, zone), zone);
        AssertNear(day, sunset, SunCalculator.Sunset(day, latitude, longitude, zone), zone);
    }

    [Fact]
    public void Should_HaveNoSunset_AtMidsummerNorthOfTheArcticCircle()
    {
        var midsummer = new DateOnly(2026, 6, 21);
        var midwinter = new DateOnly(2026, 12, 21);

        Assert.Null(SunCalculator.Sunset(midsummer, InKiruna.Latitude, InKiruna.Longitude, Stockholm));
        Assert.Null(SunCalculator.Sunrise(midwinter, InKiruna.Latitude, InKiruna.Longitude, Stockholm));
    }

    // On 30 min before sunset, off at 23:00 in December; and the midnight rule's three ways.
    [Fact]
    public void Should_RunBySunAndClock_TakingTheOffTheNextDayOnlyWhenTheShapeSaysSo()
    {
        var december = new DateOnly(2026, 12, 11);
        var june = new DateOnly(2026, 6, 21);
        var sunsetDecember = SunCalculator.Sunset(december, InStockholm.Latitude, InStockholm.Longitude, Stockholm)!.Value;
        var sunriseNext = SunCalculator.Sunrise(december.AddDays(1), InStockholm.Latitude, InStockholm.Longitude, Stockholm)!.Value;

        // The same day.
        var evening = Run(ScheduleSide.Sun(ScheduleTimeKind.Sunset, -30), ScheduleSide.At(new TimeOnly(23, 0)), december);
        Assert.Equal((sunsetDecember.AddMinutes(-30), Utc(december, 23, 0)), evening);

        // Sunset to sunrise, and sunset to 01:00: overnight by their shape.
        Assert.Equal((sunsetDecember, sunriseNext), Run(ScheduleSide.Sun(ScheduleTimeKind.Sunset), ScheduleSide.Sun(ScheduleTimeKind.Sunrise), december));
        Assert.Equal((sunsetDecember, Utc(december.AddDays(1), 1, 0)), Run(ScheduleSide.Sun(ScheduleTimeKind.Sunset), ScheduleSide.At(new TimeOnly(1, 0)), december));

        // Sunset to 22:00 in June: the sun sets after 22:00, so the day is skipped, not run until 22:00 the next day.
        Assert.Equal((null, null), Run(ScheduleSide.Sun(ScheduleTimeKind.Sunset), ScheduleSide.At(new TimeOnly(22, 0)), june));
        Assert.True(ScheduleCalendar.IsSkipped(
            Schedule(ScheduleSide.Sun(ScheduleTimeKind.Sunset), ScheduleSide.At(new TimeOnly(22, 0))), june, Stockholm, InStockholm));
    }

    // Luleå on the shortest day: 2 h after sunrise comes before 2 h before sunset, yet the shape says overnight.
    [Fact]
    public void Should_KeepANightsRun_WhenBothSidesFollowTheSun_OnTheShortestDays()
    {
        var lulea = new AppLocation(null, 65.58, 22.16);
        var day = new DateOnly(2026, 12, 21);
        var schedule = Schedule(ScheduleSide.Sun(ScheduleTimeKind.Sunset, -120), ScheduleSide.Sun(ScheduleTimeKind.Sunrise, 120));
        var sunset = SunCalculator.Sunset(day, lulea.Latitude, lulea.Longitude, Stockholm)!.Value;
        var sunriseNext = SunCalculator.Sunrise(day.AddDays(1), lulea.Latitude, lulea.Longitude, Stockholm)!.Value;

        Assert.True(SunCalculator.Sunrise(day, lulea.Latitude, lulea.Longitude, Stockholm)!.Value.AddMinutes(120) > sunset.AddMinutes(-120));
        Assert.Equal((sunset.AddMinutes(-120), sunriseNext.AddMinutes(120)), ScheduleCalendar.Run(schedule, day, Stockholm, lulea));
    }

    [Fact]
    public void Should_SkipTheDay_WithoutTheSunsTimeOrALocation()
    {
        var midsummer = new DateOnly(2026, 6, 21);
        var schedule = Schedule(ScheduleSide.Sun(ScheduleTimeKind.Sunset), ScheduleSide.At(new TimeOnly(23, 30)));
        var day = new DateTime(2026, 6, 21, 0, 0, 0, DateTimeKind.Utc);

        Assert.Empty(ScheduleCalendar.Windows([schedule], Stockholm, day, day.AddDays(1), InKiruna));
        Assert.Empty(ScheduleCalendar.Windows([schedule], Stockholm, day, day.AddDays(1), location: null));
        Assert.NotEmpty(ScheduleCalendar.Windows([schedule], Stockholm, day, day.AddDays(1), InStockholm));
        Assert.Equal((null, null), ScheduleCalendar.Run(schedule, midsummer, Stockholm, InKiruna));
    }

    // Over both clock changes, a sun side is the sun's own time, in the local time of that day.
    [Fact]
    public void Should_FollowTheSun_OverTheClockChanges()
    {
        foreach (var day in new[] { new DateOnly(2026, 3, 28), new DateOnly(2026, 3, 29), new DateOnly(2026, 10, 24), new DateOnly(2026, 10, 25) })
        {
            var sunrise = SunCalculator.Sunrise(day, InStockholm.Latitude, InStockholm.Longitude, Stockholm)!.Value;
            var run = ScheduleCalendar.Run(Schedule(ScheduleSide.Sun(ScheduleTimeKind.Sunrise), ScheduleSide.At(new TimeOnly(9, 0))), day, Stockholm, InStockholm);

            Assert.Equal((sunrise, Utc(day, 9, 0)), run);
            Assert.Equal(day, DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(sunrise, Stockholm)));
        }
    }

    [Fact]
    public void Should_KeepSunSidesInTheEventLog_AndReadOldEvents()
    {
        var side = ScheduleSide.Sun(ScheduleTimeKind.Sunset, -30);

        Assert.Equal("sunset-30", side.Code);
        Assert.Equal(side, ScheduleSide.Parse("sunset-30"));
        Assert.Equal(ScheduleSide.Sun(ScheduleTimeKind.Sunrise, 60), ScheduleSide.Parse("sunrise+60"));
        Assert.Equal(ScheduleSide.At(new TimeOnly(6, 30)), ScheduleSide.Parse("06:30"));
        Assert.Null(ScheduleSide.Parse("sunset-20"));
        Assert.Null(ScheduleSide.Parse("sunsetx"));
        Assert.Null(ScheduleSide.Parse(null));
    }

    [Fact]
    public async Task Should_SaveASunSchedule_OnlyWithALocationAndAnOfferedOffset()
    {
        await using var database = await DatabaseAsync(new DateTimeOffset(2026, 12, 11, 12, 0, 0, TimeSpan.Zero));
        var handler = database.Services.GetRequiredService<SchedulesHandler>();
        var model = new ScheduleModel(0, 1, ScheduleDays.All, new TimeOnly(6, 30), new TimeOnly(23, 0), true, OnKind: ScheduleTimeKind.Sunset, OnOffsetMinutes: -30);

        Assert.Equal("Choose where you are first, for sunrise and sunset.", await handler.SaveAsync(model, John, Cancel));
        Assert.Null(await database.Services.GetRequiredService<LocationHandler>().SaveAsync(InStockholm, John, Cancel));
        Assert.Equal("That time can't be used. Choose another.", await handler.SaveAsync(model with { OnOffsetMinutes = -20 }, John, Cancel));
        Assert.Equal("Turning on and turning off can't be at the same time.", await handler.SaveAsync(model with { OffKind = ScheduleTimeKind.Sunset, OffOffsetMinutes = -30 }, John, Cancel));
        Assert.Null(await handler.SaveAsync(model, John, Cancel));

        var saved = Assert.Single(await handler.ListAsync(1, Cancel));
        Assert.Equal(("sunset-30", "23:00"), (saved.On.Code, saved.Off.Code));
        Assert.Equal("Every day: the relay turns on 30 min before sunset and off at 23:00.", TestTexts.Schedules.Summary(saved.Days, saved.On, saved.Off));

        await using var db = await database.Factory.CreateDbContextAsync(Cancel);
        var entry = await db.EventLog.AsNoTracking().SingleAsync(e => e.Action == EventActions.ScheduleAdd, Cancel);
        Assert.Equal("added schedule Every day Sunset −30 min–23:00", TestTexts.Events.For(entry, "Relay 1", "John").What);

        // The database refuses an offset on a time of day, and one beyond 2 hours.
        var stored = await db.Schedules.SingleAsync(Cancel);
        stored.OffOffsetMinutes = 15;
        await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync(Cancel));
        stored.OffOffsetMinutes = 0;
        stored.OnOffsetMinutes = -150;
        await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync(Cancel));
    }

    // The status line of a relay whose sun schedule skips today, and the scheduler turning it on at sunset.
    [Fact]
    public async Task Should_TurnOnAtSunset_AndSayWhenTodayIsSkipped()
    {
        await using var rig = await BoardTestRig.StartAsync();
        await using (var db = await rig.Database.Factory.CreateDbContextAsync(Cancel))
        {
            db.Installations.Add(new Installation { Id = Installation.SingletonId, Latitude = InStockholm.Latitude, Longitude = InStockholm.Longitude });
            db.Schedules.Add(new Schedule
            {
                RelayId = rig.RelayId(2),
                Days = ScheduleDays.All,
                OnKind = ScheduleTimeKind.Sunset,
                OffTime = new TimeOnly(23, 0),
                IsEnabled = true,
                CreatedBy = John,
            });
            await db.SaveChangesAsync(Cancel);
        }

        // The rig's day is 4 November 2026.
        var sunset = SunCalculator.Sunset(new DateOnly(2026, 11, 4), InStockholm.Latitude, InStockholm.Longitude, Stockholm)!.Value;
        await rig.Scheduler.TickAsync(Cancel);
        rig.Time.Now = new DateTimeOffset(sunset.AddMinutes(-1));
        await rig.Scheduler.TickAsync(Cancel);
        Assert.False(rig.Client.State.IsOn(2));

        rig.Time.Now = new DateTimeOffset(sunset);
        await rig.Scheduler.TickAsync(Cancel);
        await BoardTestRig.WaitUntilAsync(() => rig.Client.State.IsOn(2));

        // In June the same schedule with an off at 22:00 has no run: the outlook says it's skipped today.
        var june = new DateTime(2026, 6, 21, 10, 0, 0, DateTimeKind.Utc);
        var skipping = Schedule(ScheduleSide.Sun(ScheduleTimeKind.Sunset), ScheduleSide.At(new TimeOnly(22, 0)));
        skipping.RelayId = 7;
        var outlook = ScheduleOutlook.For([skipping], Stockholm, june, InStockholm)[7];
        Assert.Equal(new RelayOutlook(null, null, SkippedToday: true), outlook);
        Assert.Equal("Schedule: skipped today", TestTexts.RelayStatus.For(false, null, null, null, june, scheduleSkippedToday: true));
    }

    private static (DateTime?, DateTime?) Run(ScheduleSide on, ScheduleSide off, DateOnly day)
    {
        return ScheduleCalendar.Run(Schedule(on, off), day, Stockholm, InStockholm);
    }

    private static Schedule Schedule(ScheduleSide on, ScheduleSide off)
    {
        return new Schedule
        {
            Id = 1,
            RelayId = 1,
            Days = ScheduleDays.All,
            IsEnabled = true,
            OnKind = on.Kind,
            OnTime = on.Time,
            OnOffsetMinutes = on.OffsetMinutes,
            OffKind = off.Kind,
            OffTime = off.Time,
            OffOffsetMinutes = off.OffsetMinutes,
        };
    }

    private static DateTime Utc(DateOnly day, int hour, int minute)
    {
        return ScheduleCalendar.ToUtc(day, new TimeOnly(hour, minute), Stockholm);
    }

    private static void AssertNear(DateOnly day, string expectedLocal, DateTime? actualUtc, TimeZoneInfo zone)
    {
        Assert.NotNull(actualUtc);
        var expected = TimeZoneInfo.ConvertTimeToUtc(
            day.ToDateTime(TimeOnly.Parse(expectedLocal, System.Globalization.CultureInfo.InvariantCulture)), zone);
        Assert.InRange((actualUtc.Value - expected).Duration(), TimeSpan.Zero, TimeSpan.FromMinutes(1));
    }

    private static async Task<TestDatabase> DatabaseAsync(DateTimeOffset now)
    {
        var database = TestDatabase.Create((services, configuration) =>
        {
            services.AddLocalClock(configuration);
            services.AddSingleton<TimeProvider>(new FixedTimeProvider(now));
            services.AddEvents(configuration);
            services.AddBoards(configuration);
            services.AddRelays(configuration);
            services.AddGroups(configuration);
            services.AddOwnRules(configuration);
            services.AddSchedules(configuration);
            services.AddLanguages(configuration);
            services.AddLocation(configuration);
        });
        await database.Services.InitializeDatabaseAsync(Cancel);
        await database.Services.UseFakeBoardAsync(new FakeRelayBoard());
        return database;
    }
}
