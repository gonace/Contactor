using Contactor.Web;
using Contactor.Web.Features.Languages;
using Contactor.Web.Features.Location;
using Contactor.Web.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Contactor.Tests.Web;

/// <summary>The installation's location for sunrise and sunset (Issue #652): the city list, saving it and its checks.</summary>
public sealed class LocationTests : IAsyncLifetime
{
    private const string John = "john@example.com";
    private const int Stockholm = 2673730;
    private const int Gothenburg = 2711537;

    private TestDatabase _database = null!;

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private LocationHandler Handler => _database.Services.GetRequiredService<LocationHandler>();

    private CityIndex Cities => _database.Services.GetRequiredService<CityIndex>();

    public async ValueTask InitializeAsync()
    {
        _database = TestDatabase.Create((services, configuration) =>
        {
            services.AddLocalClock(configuration);
            services.AddSingleton<TimeProvider>(new FixedTimeProvider(new DateTimeOffset(2026, 12, 11, 12, 0, 0, TimeSpan.Zero)));
            services.AddLanguages(configuration);
            services.AddLocation(configuration);
        });
        await _database.Services.InitializeDatabaseAsync(Cancel);
    }

    public async ValueTask DisposeAsync()
    {
        await _database.DisposeAsync();
    }

    [Fact]
    public void Should_FindCitiesByTheirFirstLetters_InAnyOfTheirNames()
    {
        Assert.Equal(Stockholm, Cities.Search("Sto")[0].Id);

        // Its English name is Gothenburg; Swedes type Göteborg, with or without the dots.
        Assert.Equal(Gothenburg, Cities.Search("Göteb")[0].Id);
        Assert.Equal(Gothenburg, Cities.Search("GOTEB")[0].Id);
        Assert.Contains(Cities.Search("york"), c => c.EnglishName == "New York");

        // A city's name in its own country's language: Copenhagen is København in Danish. A part of a city isn't on
        // the list, only the city.
        Assert.Contains(Cities.Search("Københ"), c => c.EnglishName == "Copenhagen");
        Assert.DoesNotContain(Cities.Search("Zürich"), c => c.EnglishName.Contains('(', StringComparison.Ordinal));
        Assert.Empty(Cities.Search("s"));
        Assert.Equal("Göteborg, Sverige", Cities.Label(Cities.Find(Gothenburg)!, "sv"));
    }

    [Fact]
    public void Should_WarnAboutAnotherTime_OnlyForACityThatKeepsOne()
    {
        // The app keeps Stockholm's time. Copenhagen keeps the same today, though its zone's history differs.
        AppLocation In(string name) => AppLocation.Of(Cities.Search(name)[0]);

        Assert.False(Handler.IsInOtherTimeZone(In("Stockholm")));
        Assert.False(Handler.IsInOtherTimeZone(In("Copenhagen")));
        Assert.True(Handler.IsInOtherTimeZone(In("Helsinki")));
        Assert.True(Handler.IsInOtherTimeZone(In("New York")));
        Assert.False(Handler.IsInOtherTimeZone(new AppLocation(null, 59.3, 18.1)));
    }

    [Fact]
    public async Task Should_SaveTheLocationForEveryone_AndLogEachChange()
    {
        var stockholm = AppLocation.Of(Cities.Find(Stockholm)!);
        var gothenburg = AppLocation.Of(Cities.Find(Gothenburg)!);

        Assert.Null(await Handler.SaveAsync(stockholm, John, Cancel));
        Assert.Null(await Handler.SaveAsync(stockholm, John, Cancel));
        Assert.Null(await Handler.SaveAsync(gothenburg, John, Cancel));

        Assert.Equal(gothenburg, await Handler.GetAsync(Cancel));
        await using var db = await _database.Factory.CreateDbContextAsync(Cancel);
        var events = await db.EventLog.OrderBy(e => e.Id).ToListAsync(Cancel);
        Assert.Equal(
            ["set the location to Stockholm, Sweden", "changed the location from Stockholm, Sweden to Gothenburg, Sweden"],
            events.Select(e => TestTexts.Events.For(e, null, "John").What));
        Assert.All(events, e => Assert.Equal((EventActions.LocationChanged, John), (e.Action, e.Actor)));
    }

    [Fact]
    public async Task Should_RefuseCoordinatesOutOfRange_InTheHandlerAndTheDatabase()
    {
        Assert.Equal(59.33, LocationHandler.ParseDegrees(" 59,33 "));
        Assert.Equal(-18.5, LocationHandler.ParseDegrees("−18.5"));
        Assert.Null(LocationHandler.ParseDegrees("59 N"));

        Assert.NotNull(await Handler.SaveAsync(new AppLocation(null, 90.5, 18), John, Cancel));
        Assert.NotNull(await Handler.SaveAsync(new AppLocation(null, 59, double.NaN), John, Cancel));
        Assert.NotNull(await Handler.SaveAsync(new AppLocation(-1, 59, 18), John, Cancel));
        Assert.Null(await Handler.GetAsync(Cancel));

        // The database's own check: both coordinates or neither, each in its range.
        foreach (var (latitude, longitude) in new (double?, double?)[] { (59, null), (91, 18), (59, -181) })
        {
            await using var db = await _database.Factory.CreateDbContextAsync(Cancel);
            db.Installations.Add(new Installation { Latitude = latitude, Longitude = longitude });
            await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync(Cancel));
        }
    }
}
