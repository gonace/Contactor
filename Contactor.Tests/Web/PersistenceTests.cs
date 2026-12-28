using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Contactor.Web.Persistence;

namespace Contactor.Tests.Web;

public sealed class PersistenceTests
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Should_CreateFolderAndDatabase_WhenNeitherExists()
    {
        await using var database = TestDatabase.Create();

        await database.Services.InitializeDatabaseAsync(relayCount: 8, Cancel);

        Assert.True(File.Exists(database.FilePath));
    }

    [Fact]
    public async Task Should_SeedEightActiveRelaysAndTheInput()
    {
        await using var database = TestDatabase.Create();

        await database.Services.InitializeDatabaseAsync(relayCount: 8, Cancel);

        await using var db = await database.Factory.CreateDbContextAsync(Cancel);
        var relays = await db.Relays.OrderBy(r => r.Channel).ToListAsync(Cancel);
        Assert.Equal([1, 2, 3, 4, 5, 6, 7, 8], relays.Select(r => r.Channel));
        Assert.All(relays, r => Assert.Equal($"Relay {r.Channel}", r.Name));
        Assert.All(relays, r => Assert.True(r.IsActive));
        Assert.All(relays, r => Assert.Equal(Relay.DefaultMaxOnMinutes, r.MaxOnMinutes));
        Assert.Equal(relays.Select(r => r.Id).Order(), await db.RelayRuntimes.OrderBy(r => r.RelayId).Select(r => r.RelayId).ToListAsync(Cancel));
        var input = Assert.Single(await db.Inputs.ToListAsync(Cancel));
        Assert.Equal(("Input 1", true), (input.Name, input.IsActive));
    }

    [Fact]
    public async Task Should_KeepExistingRows_WhenInitializedAgain()
    {
        await using var database = TestDatabase.Create();
        await database.Services.InitializeDatabaseAsync(relayCount: 8, Cancel);
        await using (var db = await database.Factory.CreateDbContextAsync(Cancel))
        {
            var relay = await db.Relays.SingleAsync(r => r.Id == 4, Cancel);
            relay.Name = "Ventilation – Paint shop";
            relay.IsActive = false;
            await db.SaveChangesAsync(Cancel);
        }

        await database.Services.InitializeDatabaseAsync(relayCount: 8, Cancel);

        await using var check = await database.Factory.CreateDbContextAsync(Cancel);
        Assert.Equal(8, await check.Relays.CountAsync(Cancel));
        Assert.Equal(1, await check.Inputs.CountAsync(Cancel));
        var renamed = await check.Relays.SingleAsync(r => r.Id == 4, Cancel);
        Assert.Equal("Ventilation – Paint shop", renamed.Name);
        Assert.False(renamed.IsActive);
    }

    [Fact]
    public async Task Should_UseWalJournal()
    {
        await using var database = TestDatabase.Create();
        await database.Services.InitializeDatabaseAsync(relayCount: 8, Cancel);

        Assert.Equal("wal", await PragmaAsync(database.ConnectionString, "journal_mode"));
    }

    [Fact]
    public async Task Should_SetBusyTimeout_OnEveryConnection()
    {
        await using var database = TestDatabase.Create();
        await database.Services.InitializeDatabaseAsync(relayCount: 8, Cancel);

        await using var db = await database.Factory.CreateDbContextAsync(Cancel);
        await db.Database.OpenConnectionAsync(Cancel);
        await using var command = db.Database.GetDbConnection().CreateCommand();
        command.CommandText = "PRAGMA busy_timeout;";

        Assert.Equal(5000L, await command.ExecuteScalarAsync(Cancel));
    }

    // Issue #213: a transaction takes the write lock at BEGIN (BEGIN IMMEDIATE), so another writer is refused while it
    // reads, and gets through once it commits. Opened deferred, its own write would fail with SQLITE_BUSY after the read.
    [Fact]
    public async Task Should_HoldTheWriteLock_FromBeginTransaction()
    {
        await using var database = TestDatabase.Create();
        await database.Services.InitializeDatabaseAsync(relayCount: 8, Cancel);
        await using var a = await database.Factory.CreateDbContextAsync(Cancel);
        await using var transaction = await a.Database.BeginTransactionAsync(Cancel);
        var relay = await a.Relays.SingleAsync(r => r.Channel == 1, Cancel);

        // The second writer doesn't wait in SQLite (busy_timeout=0) and gives up after 1 s in Microsoft.Data.Sqlite.
        await using var b = new SqliteConnection($"{database.ConnectionString};Default Timeout=1");
        await b.OpenAsync(Cancel);
        await using (var pragma = b.CreateCommand())
        {
            pragma.CommandText = "PRAGMA busy_timeout=0;";
            await pragma.ExecuteNonQueryAsync(Cancel);
        }

        await using var update = b.CreateCommand();
        update.CommandText = "UPDATE \"Relay\" SET \"Name\" = 'Compressor' WHERE \"Channel\" = 2;";
        var busy = await Assert.ThrowsAsync<SqliteException>(() => update.ExecuteNonQueryAsync(Cancel));
        Assert.Equal(5, busy.SqliteErrorCode);

        relay.Name = "Fan heater";
        await a.SaveChangesAsync(Cancel);
        await transaction.CommitAsync(Cancel);

        Assert.Equal(1, await update.ExecuteNonQueryAsync(Cancel));
        await using var check = await database.Factory.CreateDbContextAsync(Cancel);
        var names = await check.Relays.Where(r => r.Channel <= 2).OrderBy(r => r.Channel).Select(r => r.Name).ToListAsync(Cancel);
        Assert.Equal(["Fan heater", "Compressor"], names);
    }

    // A relay's and an input's id is only the database's key, apart from its channel.
    [Theory]
    [InlineData(65)]
    [InlineData(1001)]
    public async Task Should_TakeAnyId_ForARelayAndAnInput(int id)
    {
        await using var database = TestDatabase.Create();
        await database.Services.InitializeDatabaseAsync(relayCount: 8, Cancel);
        await using var db = await database.Factory.CreateDbContextAsync(Cancel);
        db.Relays.Add(new Relay { Id = id, BoardId = 1, Channel = 9, Name = "Pump" });
        db.Inputs.Add(new Input { Id = id, BoardId = 1, Channel = 2, Name = "Door" });

        await db.SaveChangesAsync(Cancel);

        Assert.Equal(9, (await db.Relays.SingleAsync(r => r.Id == id, Cancel)).Channel);
        Assert.Equal(2, (await db.Inputs.SingleAsync(i => i.Id == id, Cancel)).Channel);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(65)]
    [InlineData(3)]
    public async Task Should_RejectRelay_WhenItsChannelIsNotOneOfTheBoards(int channel)
    {
        await using var database = TestDatabase.Create();
        await database.Services.InitializeDatabaseAsync(relayCount: 8, Cancel);
        await using var db = await database.Factory.CreateDbContextAsync(Cancel);
        db.Relays.Add(new Relay { Id = 9, BoardId = 1, Channel = channel, Name = "Wrong" });

        await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync(Cancel));
    }

    [Fact]
    public async Task Should_SeedTheBoardWithItsRows()
    {
        await using var database = TestDatabase.Create();

        await database.Services.InitializeDatabaseAsync(relayCount: 8, inputCount: 2, Cancel);

        await using var db = await database.Factory.CreateDbContextAsync(Cancel);
        var board = await db.Boards.SingleAsync(Cancel);
        Assert.Equal(("", "", 1), (board.Name, board.Type, board.SortOrder));
        Assert.Equal(board.Id, (await db.BoardRuntimes.SingleAsync(Cancel)).BoardId);
        Assert.Equal([1, 2, 3, 4, 5, 6, 7, 8], await db.Relays.Where(r => r.BoardId == board.Id).OrderBy(r => r.Channel).Select(r => r.Channel).ToListAsync(Cancel));
        Assert.Equal([1, 2], await db.Inputs.Where(i => i.BoardId == board.Id).OrderBy(i => i.Channel).Select(i => i.Channel).ToListAsync(Cancel));
    }

    // A board whose relays have ids apart from their channels: the rows it lacks are added by channel, with ids the
    // database gives, named after their channels, each with its runtime row; the rows it has are kept as they are.
    [Fact]
    public async Task Should_SeedTheMissingChannels_WithIdsOfTheirOwn()
    {
        await using var database = TestDatabase.Create();
        await database.Services.InitializeDatabaseAsync(relayCount: 0, inputCount: 0, Cancel);
        await using (var db = await database.Factory.CreateDbContextAsync(Cancel))
        {
            var board = new Board { SortOrder = 1 };
            db.Boards.Add(board);
            await db.SaveChangesAsync(Cancel);
            db.Relays.Add(new Relay { Id = 102, BoardId = board.Id, Channel = 1, Name = "Fan", IsActive = true, SortOrder = 1 });
            db.Relays.Add(new Relay { Id = 101, BoardId = board.Id, Channel = 2, Name = "Heat", IsActive = true, SortOrder = 2 });
            db.RelayRuntimes.Add(new RelayRuntime { RelayId = 101 });
            db.RelayRuntimes.Add(new RelayRuntime { RelayId = 102 });
            db.Inputs.Add(new Input { Id = 7, BoardId = board.Id, Channel = 1, Name = "Door" });
            await db.SaveChangesAsync(Cancel);
        }

        await database.Services.InitializeDatabaseAsync(relayCount: 4, inputCount: 2, Cancel);

        await using var check = await database.Factory.CreateDbContextAsync(Cancel);
        var relays = await check.Relays.OrderBy(r => r.Channel).ToListAsync(Cancel);
        Assert.Equal(["1:102:Fan", "2:101:Heat", "3:Relay 3", "4:Relay 4"], relays.Select(r => r.Channel <= 2 ? $"{r.Channel}:{r.Id}:{r.Name}" : $"{r.Channel}:{r.Name}"));
        Assert.Equal(4, relays.Select(r => r.Id).Distinct().Count());
        Assert.All(relays.Skip(2), r => Assert.True(r.Id is not 101 and not 102));
        Assert.Equal(relays.Select(r => r.Id).Order(), await check.RelayRuntimes.Select(r => r.RelayId).OrderBy(r => r).ToListAsync(Cancel));
        var inputs = await check.Inputs.OrderBy(i => i.Channel).ToListAsync(Cancel);
        Assert.Equal(["1:Door", "2:Input 2"], inputs.Select(i => $"{i.Channel}:{i.Name}"));
        Assert.Equal(7, inputs[0].Id);
    }

    // The checks that kept a relay's and an input's id to 1–64 go; the ids and the channels stay as they were.
    [Fact]
    public async Task Should_DropTheChecksOnTheIds_AndKeepTheRows_WhenUpgraded()
    {
        await using var database = TestDatabase.Create();
        Directory.CreateDirectory(Path.GetDirectoryName(database.FilePath)!);
        await using (var db = await database.Factory.CreateDbContextAsync(Cancel))
        {
            await db.GetService<IMigrator>().MigrateAsync(BeforeIdApartFromChannel, cancellationToken: Cancel);
        }

        await ExecuteAsync(
            database.ConnectionString,
            """
            INSERT INTO "Board" ("Id", "Name", "Type", "SortOrder") VALUES (1, 'Garage', 'vm201', 1);
            INSERT INTO "Relay" ("Id", "BoardId", "Channel", "Name", "IsActive", "MaxOnMinutes", "SortOrder") VALUES
                (1, 1, 1, 'Fan', 1, 120, 1), (2, 1, 2, 'Heat', 1, 120, 2);
            INSERT INTO "RelayRuntime" ("RelayId", "Version") VALUES (1, 0), (2, 0);
            INSERT INTO "Input" ("Id", "BoardId", "Channel", "Name", "IsActive", "NotifyOnOpen", "NotifyOnClose") VALUES (1, 1, 1, 'Door', 1, 0, 0);
            """);
        await Assert.ThrowsAsync<SqliteException>(() => ExecuteAsync(
            database.ConnectionString,
            "INSERT INTO \"Relay\" (\"Id\", \"BoardId\", \"Channel\", \"Name\", \"IsActive\", \"SortOrder\") VALUES (101, 1, 3, 'Pump', 1, 3);"));

        await using (var db = await database.Factory.CreateDbContextAsync(Cancel))
        {
            await db.Database.MigrateAsync(Cancel);
        }

        var cs = database.ConnectionString;
        Assert.Equal("1:1:Fan|2:2:Heat", await ScalarAsync(cs, "SELECT group_concat(\"Id\" || ':' || \"Channel\" || ':' || \"Name\", '|') FROM (SELECT * FROM \"Relay\" ORDER BY \"Id\");"));
        Assert.Equal("1:1:Door", await ScalarAsync(cs, "SELECT \"Id\" || ':' || \"Channel\" || ':' || \"Name\" FROM \"Input\";"));
        Assert.Equal(2L, await ScalarAsync(cs, "SELECT COUNT(*) FROM \"RelayRuntime\";"));
        await ExecuteAsync(cs, "INSERT INTO \"Relay\" (\"Id\", \"BoardId\", \"Channel\", \"Name\", \"IsActive\", \"SortOrder\") VALUES (101, 1, 3, 'Pump', 1, 3);");
        await ExecuteAsync(cs, "INSERT INTO \"Input\" (\"Id\", \"BoardId\", \"Channel\", \"Name\", \"IsActive\", \"NotifyOnOpen\", \"NotifyOnClose\") VALUES (101, 1, 2, 'Thermostat', 1, 0, 0);");

        // The channel's check stays.
        await Assert.ThrowsAsync<SqliteException>(() => ExecuteAsync(cs, "INSERT INTO \"Relay\" (\"Id\", \"BoardId\", \"Channel\", \"Name\", \"IsActive\", \"SortOrder\") VALUES (102, 1, 65, 'Wrong', 1, 4);"));
        Assert.Equal(0L, await ScalarAsync(cs, "SELECT COUNT(*) FROM pragma_foreign_key_check;"));
    }

    private const string BeforeIdApartFromChannel = "20261114083501_MoveToBoards";

    [Fact]
    public async Task Should_AddNoBoard_BeforeOneIsChosen()
    {
        await using var database = TestDatabase.Create();

        await database.Services.InitializeDatabaseAsync(relayCount: 0, inputCount: 0, Cancel);

        await using var db = await database.Factory.CreateDbContextAsync(Cancel);
        Assert.False(await db.Boards.AnyAsync(Cancel));
        Assert.False(await db.BoardRuntimes.AnyAsync(Cancel));
    }

    [Fact]
    public async Task Should_DeleteABoardsEvents_WithTheBoard()
    {
        await using var database = TestDatabase.Create();
        await database.Services.InitializeDatabaseAsync(relayCount: 2, Cancel);
        await using (var db = await database.Factory.CreateDbContextAsync(Cancel))
        {
            db.EventLog.Add(new EventLogEntry { TimestampUtc = Earlier, BoardId = 1, RelayId = 1, Actor = EventActors.System, Action = EventActions.On });
            db.EventLog.Add(new EventLogEntry { TimestampUtc = Earlier, Actor = EventActors.System, Action = EventActions.On });
            await db.SaveChangesAsync(Cancel);
        }

        await ExecuteAsync(database.ConnectionString, "DELETE FROM \"RelayRuntime\"; DELETE FROM \"Board\" WHERE \"Id\" = 1;");

        await using var check = await database.Factory.CreateDbContextAsync(Cancel);
        Assert.Null((await check.EventLog.SingleAsync(Cancel)).BoardId);
        Assert.False(await check.Relays.AnyAsync(Cancel));
        Assert.False(await check.BoardRuntimes.AnyAsync(Cancel));
    }

    // One row per rule a board reports: a relay has at most one of each kind, and another board or kind is another row.
    [Fact]
    public async Task Should_KeepOneOwnRulePerBoardRelayAndKind()
    {
        await using var database = TestDatabase.Create();
        await database.Services.InitializeDatabaseAsync(relayCount: 8, Cancel);
        await using (var db = await database.Factory.CreateDbContextAsync(Cancel))
        {
            var other = new Board { Name = "Barn", SortOrder = 2 };
            db.Boards.Add(other);
            await db.SaveChangesAsync(Cancel);
            db.BoardOwnRules.Add(new BoardOwnRule { BoardId = 1, Channel = 3, Kind = OwnRuleKinds.Timer, FoundUtc = Earlier });
            db.BoardOwnRules.Add(new BoardOwnRule { BoardId = 1, Channel = 3, Kind = OwnRuleKinds.InputEdge, FoundUtc = Earlier });
            db.BoardOwnRules.Add(new BoardOwnRule { BoardId = 1, Channel = 4, Kind = OwnRuleKinds.Timer, FoundUtc = Earlier });
            db.BoardOwnRules.Add(new BoardOwnRule { BoardId = 1, Channel = 4, Kind = OwnRuleKinds.AutoOn, FoundUtc = Earlier });
            db.BoardOwnRules.Add(new BoardOwnRule { BoardId = other.Id, Channel = 3, Kind = OwnRuleKinds.Timer, FoundUtc = Earlier });
            await db.SaveChangesAsync(Cancel);
        }

        await using (var db = await database.Factory.CreateDbContextAsync(Cancel))
        {
            db.BoardOwnRules.Add(new BoardOwnRule { BoardId = 1, Channel = 3, Kind = OwnRuleKinds.Timer, FoundUtc = Earlier });
            await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync(Cancel));
        }

        await using (var db = await database.Factory.CreateDbContextAsync(Cancel))
        {
            db.BoardOwnRules.Add(new BoardOwnRule { BoardId = 1, Channel = 5, Kind = "schedule", FoundUtc = Earlier });
            await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync(Cancel));
        }

        await using (var db = await database.Factory.CreateDbContextAsync(Cancel))
        {
            db.BoardOwnRules.Add(new BoardOwnRule { BoardId = 1, Channel = 65, Kind = OwnRuleKinds.Timer, FoundUtc = Earlier });
            await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync(Cancel));
        }

        await using var check = await database.Factory.CreateDbContextAsync(Cancel);
        Assert.Equal(5, await check.BoardOwnRules.CountAsync(Cancel));
    }

    // The version before the auto-on kind refuses it: going back removes those rows and keeps the others.
    [Fact]
    public async Task Should_RemoveAutoOnRules_WhenMigratedBackBeforeTheKind()
    {
        await using var database = TestDatabase.Create();
        await database.Services.InitializeDatabaseAsync(relayCount: 8, Cancel);
        await using (var db = await database.Factory.CreateDbContextAsync(Cancel))
        {
            db.BoardOwnRules.Add(new BoardOwnRule { BoardId = 1, Channel = 2, Kind = OwnRuleKinds.AutoOn, FoundUtc = Earlier });
            db.BoardOwnRules.Add(new BoardOwnRule { BoardId = 1, Channel = 3, Kind = OwnRuleKinds.Timer, FoundUtc = Earlier });
            await db.SaveChangesAsync(Cancel);
            await db.GetService<IMigrator>().MigrateAsync("20261117204846_AddBoardOwnRules", cancellationToken: Cancel);
        }

        await using (var db = await database.Factory.CreateDbContextAsync(Cancel))
        {
            Assert.Equal([3], await db.Database.SqlQueryRaw<int>("SELECT \"Channel\" AS \"Value\" FROM \"BoardOwnRule\"").ToListAsync(Cancel));
            await db.Database.MigrateAsync(Cancel);
            db.BoardOwnRules.Add(new BoardOwnRule { BoardId = 1, Channel = 2, Kind = OwnRuleKinds.AutoOn, FoundUtc = Earlier });
            await db.SaveChangesAsync(Cancel);
        }

        // Up again: the timer's row came through both rebuilds of the table.
        await using var check = await database.Factory.CreateDbContextAsync(Cancel);
        var rows = await check.BoardOwnRules.AsNoTracking().OrderBy(r => r.Channel).ToListAsync(Cancel);
        Assert.Equal([(2, OwnRuleKinds.AutoOn), (3, OwnRuleKinds.Timer)], rows.Select(r => (r.Channel, r.Kind)));
        Assert.Equal(Earlier, rows[1].FoundUtc);
    }

    // Issue #515: the version before the restart kind refuses it: going back removes those rows and keeps the others.
    [Fact]
    public async Task Should_RemoveRestartRules_WhenMigratedBackBeforeTheKind()
    {
        await using var database = TestDatabase.Create();
        await database.Services.InitializeDatabaseAsync(relayCount: 8, Cancel);
        await using (var db = await database.Factory.CreateDbContextAsync(Cancel))
        {
            db.BoardOwnRules.Add(new BoardOwnRule { BoardId = 1, Channel = 2, Kind = OwnRuleKinds.Restart, FoundUtc = Earlier });
            db.BoardOwnRules.Add(new BoardOwnRule { BoardId = 1, Channel = 3, Kind = OwnRuleKinds.AutoOn, FoundUtc = Earlier });
            await db.SaveChangesAsync(Cancel);
            await db.GetService<IMigrator>().MigrateAsync("20261118200121_AddOwnRuleKindAutoOn", cancellationToken: Cancel);
        }

        await using (var db = await database.Factory.CreateDbContextAsync(Cancel))
        {
            Assert.Equal([3], await db.Database.SqlQueryRaw<int>("SELECT \"Channel\" AS \"Value\" FROM \"BoardOwnRule\"").ToListAsync(Cancel));
            await db.Database.MigrateAsync(Cancel);
            db.BoardOwnRules.Add(new BoardOwnRule { BoardId = 1, Channel = 2, Kind = OwnRuleKinds.Restart, FoundUtc = Earlier });
            await db.SaveChangesAsync(Cancel);
        }

        await using var check = await database.Factory.CreateDbContextAsync(Cancel);
        var rows = await check.BoardOwnRules.AsNoTracking().OrderBy(r => r.Channel).ToListAsync(Cancel);
        Assert.Equal([(2, OwnRuleKinds.Restart), (3, OwnRuleKinds.AutoOn)], rows.Select(r => (r.Channel, r.Kind)));
    }

    // Issue #653: the version before the rule, interlock and auto-off kinds refuses them: going back removes those rows
    // and keeps the others.
    [Fact]
    public async Task Should_RemoveRuleInterlockAndAutoOffRules_WhenMigratedBackBeforeTheKinds()
    {
        await using var database = TestDatabase.Create();
        await database.Services.InitializeDatabaseAsync(relayCount: 8, Cancel);
        await using (var db = await database.Factory.CreateDbContextAsync(Cancel))
        {
            db.BoardOwnRules.Add(new BoardOwnRule { BoardId = 1, Channel = 1, Kind = OwnRuleKinds.Rule, FoundUtc = Earlier });
            db.BoardOwnRules.Add(new BoardOwnRule { BoardId = 1, Channel = 2, Kind = OwnRuleKinds.Interlock, FoundUtc = Earlier });
            db.BoardOwnRules.Add(new BoardOwnRule { BoardId = 1, Channel = 3, Kind = OwnRuleKinds.AutoOff, FoundUtc = Earlier });
            db.BoardOwnRules.Add(new BoardOwnRule { BoardId = 1, Channel = 4, Kind = OwnRuleKinds.Restart, FoundUtc = Earlier });
            await db.SaveChangesAsync(Cancel);
            await db.GetService<IMigrator>().MigrateAsync("20261211213922_AddScheduleSunTimes", cancellationToken: Cancel);
        }

        await using (var db = await database.Factory.CreateDbContextAsync(Cancel))
        {
            Assert.Equal([4], await db.Database.SqlQueryRaw<int>("SELECT \"Channel\" AS \"Value\" FROM \"BoardOwnRule\"").ToListAsync(Cancel));
            await db.Database.MigrateAsync(Cancel);
            db.BoardOwnRules.Add(new BoardOwnRule { BoardId = 1, Channel = 3, Kind = OwnRuleKinds.AutoOff, FoundUtc = Earlier });
            await db.SaveChangesAsync(Cancel);
        }

        await using var check = await database.Factory.CreateDbContextAsync(Cancel);
        var rows = await check.BoardOwnRules.AsNoTracking().OrderBy(r => r.Channel).ToListAsync(Cancel);
        Assert.Equal([(3, OwnRuleKinds.AutoOff), (4, OwnRuleKinds.Restart)], rows.Select(r => (r.Channel, r.Kind)));
    }

    [Fact]
    public async Task Should_RemoveShutterRules_WhenMigratedBackBeforeTheKind()
    {
        await using var database = TestDatabase.Create();
        await database.Services.InitializeDatabaseAsync(relayCount: 8, Cancel);
        await using (var db = await database.Factory.CreateDbContextAsync(Cancel))
        {
            db.BoardOwnRules.Add(new BoardOwnRule { BoardId = 1, Channel = 1, Kind = OwnRuleKinds.Shutter, FoundUtc = Earlier });
            db.BoardOwnRules.Add(new BoardOwnRule { BoardId = 1, Channel = 2, Kind = OwnRuleKinds.Shutter, FoundUtc = Earlier });
            db.BoardOwnRules.Add(new BoardOwnRule { BoardId = 1, Channel = 3, Kind = OwnRuleKinds.AutoOff, FoundUtc = Earlier });
            db.BoardOwnRules.Add(new BoardOwnRule { BoardId = 1, Channel = 4, Kind = OwnRuleKinds.InputToggle, FoundUtc = Earlier });
            await db.SaveChangesAsync(Cancel);
            await db.GetService<IMigrator>().MigrateAsync("20261212143653_AddOwnRuleKindsRuleInterlockAutoOff", cancellationToken: Cancel);
        }

        await using (var db = await database.Factory.CreateDbContextAsync(Cancel))
        {
            Assert.Equal([3, 4], await db.Database.SqlQueryRaw<int>("SELECT \"Channel\" AS \"Value\" FROM \"BoardOwnRule\" ORDER BY \"Channel\"").ToListAsync(Cancel));
            await db.Database.MigrateAsync(Cancel);
            db.BoardOwnRules.Add(new BoardOwnRule { BoardId = 1, Channel = 1, Kind = OwnRuleKinds.Shutter, FoundUtc = Earlier });
            await db.SaveChangesAsync(Cancel);
        }

        await using var check = await database.Factory.CreateDbContextAsync(Cancel);
        var rows = await check.BoardOwnRules.AsNoTracking().OrderBy(r => r.Channel).ToListAsync(Cancel);
        Assert.Equal([(1, OwnRuleKinds.Shutter), (3, OwnRuleKinds.AutoOff), (4, OwnRuleKinds.InputToggle)], rows.Select(r => (r.Channel, r.Kind)));
    }

    // The events' saved names (Issue #32): an event from before has none, and the names are kept as saved.
    [Fact]
    public async Task Should_AddTheEventsSavedNames_ToEventsFromBefore()
    {
        await using var database = TestDatabase.Create();
        await database.Services.InitializeDatabaseAsync(relayCount: 8, Cancel);
        await using (var db = await database.Factory.CreateDbContextAsync(Cancel))
        {
            await db.GetService<IMigrator>().MigrateAsync("20261227124722_AddOwnRuleKindShutter", cancellationToken: Cancel);
            await db.Database.ExecuteSqlRawAsync(
                "INSERT INTO \"EventLog\" (\"TimestampUtc\", \"BoardId\", \"RelayId\", \"Actor\", \"Action\") VALUES ({0}, 1, 6, 'john@example.com', 'on')",
                [Earlier],
                Cancel);
            await db.Database.MigrateAsync(Cancel);
            db.EventLog.Add(new EventLogEntry { TimestampUtc = Earlier, BoardId = 1, RelayId = 7, InputId = 2, Actor = "input:2", Action = EventActions.On, RelayName = new string('r', Relay.NameMaxLength), InputName = "Door" });
            await db.SaveChangesAsync(Cancel);
        }

        await using var check = await database.Factory.CreateDbContextAsync(Cancel);
        var rows = await check.EventLog.AsNoTracking().Where(e => e.RelayId == 6 || e.RelayId == 7).OrderBy(e => e.RelayId).ToListAsync(Cancel);
        (int?, string?, string?)[] expected = [(6, null, null), (7, new string('r', Relay.NameMaxLength), "Door")];
        Assert.Equal(expected, rows.Select(e => (e.RelayId, e.RelayName, e.InputName)));
    }

    [Fact]
    public void Should_SaveEveryKindOfOwnRule_AndReadItBack()
    {
        Assert.Equal(Enum.GetValues<Contactor.Boards.OwnRuleKind>().Length, OwnRuleKinds.All.Count);
        foreach (var kind in Enum.GetValues<Contactor.Boards.OwnRuleKind>())
        {
            var text = OwnRuleKinds.For(kind);
            Assert.True(text.Length <= OwnRuleKinds.MaxLength);
            Assert.True(OwnRuleKinds.TryParse(text, out var back));
            Assert.Equal(kind, back);
        }

        Assert.False(OwnRuleKinds.TryParse("schedule", out _));
        Assert.False(OwnRuleKinds.TryParse(null, out _));
    }

    [Fact]
    public async Task Should_RejectSchedule_WithoutDays()
    {
        await using var database = TestDatabase.Create();
        await database.Services.InitializeDatabaseAsync(relayCount: 8, Cancel);
        await using var db = await database.Factory.CreateDbContextAsync(Cancel);
        db.Schedules.Add(new Schedule { RelayId = 1, Days = ScheduleDays.None, CreatedBy = "john@example.com" });

        await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync(Cancel));
    }

    [Fact]
    public async Task Should_StoreScheduleTimesAsLocalHourAndMinute()
    {
        await using var database = TestDatabase.Create();
        await database.Services.InitializeDatabaseAsync(relayCount: 8, Cancel);
        await using (var db = await database.Factory.CreateDbContextAsync(Cancel))
        {
            db.Schedules.Add(new Schedule
            {
                RelayId = 1,
                Days = ScheduleDays.Weekdays,
                OnTime = new TimeOnly(6, 30),
                OffTime = new TimeOnly(8, 0),
                IsEnabled = true,
                CreatedBy = "john@example.com",
            });
            await db.SaveChangesAsync(Cancel);
        }

        await using var connection = new SqliteConnection(database.ConnectionString);
        await connection.OpenAsync(Cancel);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT OnTime || '-' || OffTime FROM Schedule;";
        Assert.Equal("06:30-08:00", await command.ExecuteScalarAsync(Cancel));

        await using var check = await database.Factory.CreateDbContextAsync(Cancel);
        var schedule = await check.Schedules.SingleAsync(Cancel);
        Assert.Equal(new TimeOnly(6, 30), schedule.OnTime);
    }

    [Fact]
    public async Task Should_ReadTimesBackAsUtc()
    {
        await using var database = TestDatabase.Create();
        await database.Services.InitializeDatabaseAsync(relayCount: 8, Cancel);
        var timestamp = new DateTime(2026, 3, 29, 1, 30, 0, DateTimeKind.Utc);
        await using (var db = await database.Factory.CreateDbContextAsync(Cancel))
        {
            db.EventLog.Add(new EventLogEntry { TimestampUtc = timestamp, Actor = EventActors.System, Action = EventActions.On });
            await db.SaveChangesAsync(Cancel);
        }

        await using var check = await database.Factory.CreateDbContextAsync(Cancel);
        var entry = await check.EventLog.SingleAsync(Cancel);

        Assert.Equal(DateTimeKind.Utc, entry.TimestampUtc.Kind);
        Assert.Equal(timestamp, entry.TimestampUtc);
    }

    // A board from before "Add a board" kept track of unfinished boards was finished: it is never removed at start.
    [Fact]
    public async Task Should_CountABoardFromBefore_AsFinished_WhenUpgraded()
    {
        await using var database = TestDatabase.Create();
        Directory.CreateDirectory(Path.GetDirectoryName(database.FilePath)!);
        await using (var db = await database.Factory.CreateDbContextAsync(Cancel))
        {
            await db.GetService<IMigrator>().MigrateAsync("20261117045501_AddAnalogInputs", cancellationToken: Cancel);
        }

        await ExecuteAsync(database.ConnectionString, "INSERT INTO \"Board\" (\"Id\", \"Name\", \"Type\", \"Host\", \"Port\", \"SortOrder\") VALUES (1, 'Garage', 'vm201', '', 9760, 1);");

        await using (var db = await database.Factory.CreateDbContextAsync(Cancel))
        {
            await db.Database.MigrateAsync(Cancel);
        }

        await using var check = await database.Factory.CreateDbContextAsync(Cancel);
        Assert.False((await check.Boards.SingleAsync(Cancel)).IsUnfinished);
    }

    [Fact]
    public async Task Should_RemoveRowsAboveEight_WhenMigratedBackToEightRelays()
    {
        await using var database = TestDatabase.Create();
        await database.Services.InitializeDatabaseAsync(relayCount: 16, Cancel);
        await using (var db = await database.Factory.CreateDbContextAsync(Cancel))
        {
            var group = new RelayGroup { BoardId = 1, Name = "Fan heater", Icon = GroupIcons.Fan, IsActive = true };
            group.AddStep("Fan", 1, startDelaySec: 3);
            group.AddStep("Heat", 2, startDelaySec: 3).Position = 10;
            group.AddStep("Lamp", 12, startDelaySec: 3);
            db.RelayGroups.Add(group);
            db.Schedules.Add(new Schedule
            {
                RelayId = 12, Days = ScheduleDays.All, OnTime = new TimeOnly(6, 0), OffTime = new TimeOnly(8, 0), IsEnabled = true, CreatedBy = "john@example.com",
            });
            db.Schedules.Add(new Schedule
            {
                RelayId = 5, Days = ScheduleDays.All, OnTime = new TimeOnly(6, 0), OffTime = new TimeOnly(8, 0), IsEnabled = true, CreatedBy = "john@example.com",
            });
            await db.SaveChangesAsync(Cancel);
        }

        await using (var db = await database.Factory.CreateDbContextAsync(Cancel))
        {
            await db.GetService<IMigrator>().MigrateAsync("20261108174132_AddGroupSchedules", cancellationToken: Cancel);
        }

        Assert.Equal("1,2,3,4,5,6,7,8", await ScalarAsync(database.ConnectionString, "SELECT group_concat(\"Id\") FROM (SELECT \"Id\" FROM \"Relay\" ORDER BY \"Id\");"));
        Assert.Equal(8L, await ScalarAsync(database.ConnectionString, "SELECT COUNT(*) FROM \"RelayRuntime\" WHERE \"RelayId\" <= 8;"));
        Assert.Equal(0L, await ScalarAsync(database.ConnectionString, "SELECT COUNT(*) FROM \"RelayRuntime\" WHERE \"RelayId\" > 8;"));
        Assert.Equal("1:1", await ScalarAsync(database.ConnectionString, "SELECT group_concat(\"RelayId\" || ':' || \"Position\") FROM \"RelayGroupMember\";"));
        Assert.Equal(5L, await ScalarAsync(database.ConnectionString, "SELECT \"RelayId\" FROM \"Schedule\";"));
        Assert.Equal(1L, await ScalarAsync(database.ConnectionString, "SELECT COUNT(*) FROM \"RelayGroup\";"));
    }

    [Fact]
    public async Task Should_SeedOneInputPerBoardInput_AndKeepTheRest()
    {
        await using var database = TestDatabase.Create();
        await database.Services.InitializeDatabaseAsync(relayCount: 8, inputCount: 4, Cancel);
        await database.Services.InitializeDatabaseAsync(relayCount: 8, inputCount: 1, Cancel);

        await using var db = await database.Factory.CreateDbContextAsync(Cancel);
        var inputs = await db.Inputs.OrderBy(i => i.Id).ToListAsync(Cancel);
        Assert.Equal(["Input 1", "Input 2", "Input 3", "Input 4"], inputs.Select(i => i.Name));
        Assert.All(inputs, i => Assert.True(i.IsActive));
    }

    // Before, there was one input row named "Input", and only input 1 was logged, without its number.
    [Fact]
    public async Task Should_NumberTheEarlierInputAndItsEvents_WhenUpgraded()
    {
        await using var database = TestDatabase.Create();
        Directory.CreateDirectory(Path.GetDirectoryName(database.FilePath)!);
        await using (var db = await database.Factory.CreateDbContextAsync(Cancel))
        {
            await db.GetService<IMigrator>().MigrateAsync("20261112114304_AddInstallation", cancellationToken: Cancel);
        }

        await ExecuteAsync(database.ConnectionString, "INSERT INTO \"Input\" (\"Id\", \"Name\", \"ClosedText\", \"OpenText\", \"NotifyOnOpen\", \"NotifyOnClose\") VALUES (1, 'Input', 'Closed', 'Open', 0, 0);");
        await ExecuteAsync(database.ConnectionString, "INSERT INTO \"EventLog\" (\"TimestampUtc\", \"Actor\", \"Action\", \"Details\") VALUES ('2026-11-01 10:00:00', 'external', 'input-changed', '{\"on\":true}'), ('2026-11-01 10:01:00', 'system', 'connection-lost', NULL);");

        await database.Services.InitializeDatabaseAsync(relayCount: 8, inputCount: 1, Cancel);

        Assert.Equal("Input 1", await ScalarAsync(database.ConnectionString, "SELECT \"Name\" FROM \"Input\" WHERE \"Id\" = 1;"));
        Assert.Equal(1L, await ScalarAsync(database.ConnectionString, "SELECT \"IsActive\" FROM \"Input\" WHERE \"Id\" = 1;"));
        Assert.Equal("1", await ScalarAsync(database.ConnectionString, "SELECT group_concat(coalesce(\"InputId\", '-')) FROM \"EventLog\" WHERE \"Action\" = 'input-changed';"));
        Assert.Equal("-", await ScalarAsync(database.ConnectionString, "SELECT coalesce(\"InputId\", '-') FROM \"EventLog\" WHERE \"Action\" = 'connection-lost';"));
    }

    // Before the board had a row of its own: one board, its address, login and runtime in singletons.
    private const string BeforeBoards = "20261113172648_AddTailscaleSetting";

    private static readonly DateTime Earlier = new(2026, 11, 13, 10, 0, 0, DateTimeKind.Utc);

    [Fact]
    public async Task Should_MoveTheBoardAndEverythingOnIt_WhenUpgraded()
    {
        await using var database = await UpgradeAsync(
            """
            INSERT INTO "Installation" ("Id", "BoardType", "AccessType", "SignInType", "SetupDoneUtc") VALUES (1, 'vm204', 'local', 'none', '2026-11-01 08:00:00');
            INSERT INTO "BoardSetting" ("Id", "Host", "Port", "Username", "Password") VALUES (1, '192.168.1.50', 80, 'admin', 'secret');
            INSERT INTO "SchedulerState" ("Id", "LastTickUtc") VALUES (1, '2026-11-13 10:00:00');
            INSERT INTO "BoardWatchState" ("Id", "LastContactUtc", "LongGapEndedUtc") VALUES (1, '2026-11-13 10:05:00', '2026-11-12 07:00:00');
            INSERT INTO "Relay" ("Id", "Name", "IsActive", "MaxOnMinutes", "SortOrder") VALUES
                (1, 'Fan', 1, 120, 1), (2, 'Heat', 1, 120, 2), (3, 'Compressor', 1, 120, 3), (4, 'Lighting', 0, NULL, 4);
            INSERT INTO "RelayRuntime" ("RelayId", "OnSinceUtc", "AutoOffAtUtc", "TurnedOnBy", "Version") VALUES
                (1, NULL, NULL, NULL, 0), (2, NULL, NULL, NULL, 0), (3, '2026-11-13 09:00:00', NULL, 'schedule', 3), (4, NULL, NULL, NULL, 0);
            INSERT INTO "Input" ("Id", "Name", "IsActive", "NotifyOnOpen", "NotifyOnClose") VALUES (1, 'Door', 1, 0, 0), (2, 'Input 2', 1, 0, 0);
            INSERT INTO "RelayGroup" ("Id", "Name", "Icon", "MaxOnMinutes", "IsActive", "SortOrder") VALUES (1, 'Fan heater', 'fan', 120, 1, 1);
            INSERT INTO "RelayGroupMember" ("GroupId", "RelayId", "Position", "RoleName", "StartDelaySec", "RunOnSec") VALUES (1, 1, 1, 'Fan', 3, 300), (1, 2, 2, 'Heat', 3, 0);
            INSERT INTO "GroupRuntime" ("GroupId", "Phase", "TargetLevel", "PendingOn") VALUES (1, 'idle', 0, 0);
            INSERT INTO "Schedule" ("RelayId", "GroupId", "Days", "OnTime", "OffTime", "IsEnabled", "CreatedBy") VALUES
                (3, NULL, 31, '06:30', '08:00', 1, 'jane@example.com'), (NULL, 1, 31, '06:00', '07:30', 1, 'alex@example.com');
            INSERT INTO "InputAction" ("InputId", "RelayId", "GroupId", "WhenClosed", "WhenOpened") VALUES (1, 4, NULL, 1, 0), (2, NULL, 1, 1, NULL);
            INSERT INTO "EventLog" ("TimestampUtc", "RelayId", "GroupId", "InputId", "Actor", "Action", "Details") VALUES
                ('2026-11-13 09:00:00', 3, NULL, NULL, 'schedule', 'on', NULL),
                ('2026-11-13 09:01:00', NULL, 1, NULL, 'alex@example.com', 'group-create', '{"name":"Fan heater"}'),
                ('2026-11-13 09:02:00', NULL, NULL, 1, 'external', 'input-changed', '{"on":true}'),
                ('2026-11-13 09:03:00', NULL, NULL, NULL, 'system', 'connection-lost', NULL),
                ('2026-11-13 09:04:00', NULL, NULL, NULL, 'jane@example.com', 'board-login-changed', NULL);
            """);

        await using (var db = await database.Factory.CreateDbContextAsync(Cancel))
        {
            var board = await db.Boards.SingleAsync(Cancel);
            Assert.Equal((1, "", "vm204", 1), (board.Id, board.Name, board.Type, board.SortOrder));
            Assert.Equal(("192.168.1.50", (int?)80, "admin", "secret"), (board.Host, board.Port, board.Username, board.Password));
            var runtime = await db.BoardRuntimes.SingleAsync(Cancel);
            Assert.Equal(1, runtime.BoardId);
            Assert.Equal(Earlier, runtime.LastTickUtc);
            Assert.Equal(Earlier.AddMinutes(5), runtime.LastContactUtc);
            Assert.Equal(new DateTime(2026, 11, 12, 7, 0, 0, DateTimeKind.Utc), runtime.LongGapEndedUtc);
            Assert.Equal(["1:1:1", "2:1:2", "3:1:3", "4:1:4"], await db.Relays.OrderBy(r => r.Id).Select(r => $"{r.Id}:{r.BoardId}:{r.Channel}").ToListAsync(Cancel));
            Assert.Equal(["1:1:1", "2:1:2"], await db.Inputs.OrderBy(i => i.Id).Select(i => $"{i.Id}:{i.BoardId}:{i.Channel}").ToListAsync(Cancel));
            Assert.Equal(1, (await db.RelayGroups.SingleAsync(Cancel)).BoardId);
            Assert.Equal(5, await db.EventLog.CountAsync(e => e.BoardId == 1, Cancel));
            var installation = await db.Installations.SingleAsync(Cancel);
            Assert.Equal(("local", "none"), (installation.AccessType, installation.SignInType));
            Assert.NotNull(installation.SetupDoneUtc);
        }

        // Nothing on the board went with the tables rebuilt around it.
        Assert.Equal("4|2|2|1|2|2", await ScalarAsync(
            database.ConnectionString,
            """
            SELECT (SELECT COUNT(*) FROM "RelayRuntime") || '|' || (SELECT COUNT(*) FROM "RelayGroupMember") || '|' ||
                   (SELECT COUNT(*) FROM "Schedule") || '|' || (SELECT COUNT(*) FROM "GroupRuntime") || '|' ||
                   (SELECT COUNT(*) FROM "InputAction") || '|' || (SELECT COUNT(*) FROM "Input");
            """));
        Assert.Equal("3|schedule|3", await ScalarAsync(database.ConnectionString, "SELECT \"RelayId\" || '|' || \"TurnedOnBy\" || '|' || \"Version\" FROM \"RelayRuntime\" WHERE \"OnSinceUtc\" IS NOT NULL;"));
        Assert.Equal(0L, await ScalarAsync(database.ConnectionString, "SELECT COUNT(*) FROM pragma_foreign_key_check;"));
        Assert.Equal(0L, await ScalarAsync(database.ConnectionString, "SELECT COUNT(*) FROM sqlite_master WHERE \"name\" IN ('BoardSetting', 'SchedulerState', 'BoardWatchState');"));
        Assert.Equal(0L, await ScalarAsync(database.ConnectionString, "SELECT COUNT(*) FROM pragma_table_info('Installation') WHERE \"name\" = 'BoardType';"));

        // And the app seeds nothing twice on it.
        await database.Services.InitializeDatabaseAsync(relayCount: 4, inputCount: 2, Cancel);
        await using var check = await database.Factory.CreateDbContextAsync(Cancel);
        Assert.Equal((1, 1, 4, 2), (await check.Boards.CountAsync(Cancel), await check.BoardRuntimes.CountAsync(Cancel), await check.Relays.CountAsync(Cancel), await check.Inputs.CountAsync(Cancel)));
    }

    // A new installation, or one part of the way through the setup guide: no board until the guide chooses one.
    [Fact]
    public async Task Should_AddNoBoard_WhenUpgradedWithoutOne()
    {
        await using var database = await UpgradeAsync(
            """
            INSERT INTO "Installation" ("Id", "AccessType", "SignInType") VALUES (1, 'local', 'none');
            INSERT INTO "SchedulerState" ("Id", "LastTickUtc") VALUES (1, NULL);
            INSERT INTO "EventLog" ("TimestampUtc", "Actor", "Action") VALUES ('2026-11-13 09:00:00', 'system', 'connection-lost');
            """);

        await using var db = await database.Factory.CreateDbContextAsync(Cancel);
        Assert.False(await db.Boards.AnyAsync(Cancel));
        Assert.False(await db.BoardRuntimes.AnyAsync(Cancel));
        Assert.Null((await db.EventLog.SingleAsync(Cancel)).BoardId);
        Assert.NotNull(await db.Installations.SingleAsync(Cancel));
    }

    // An installation in use from before the setup guide chose the model: the board's rows move, and its model is
    // chosen at start as before (see SetupTests).
    [Fact]
    public async Task Should_MoveTheRelays_WhenUpgradedWithoutAModel()
    {
        await using var database = await UpgradeAsync(
            """
            INSERT INTO "Installation" ("Id", "SetupDoneUtc", "AccessType", "SignInType") VALUES (1, '2026-11-01 08:00:00', 'cloudflare', 'cloudflare-access');
            INSERT INTO "SchedulerState" ("Id", "LastTickUtc") VALUES (1, '2026-11-13 10:00:00');
            INSERT INTO "Relay" ("Id", "Name", "IsActive", "MaxOnMinutes", "SortOrder") VALUES (1, 'Relay 1', 1, 120, 1), (8, 'Relay 8', 1, 120, 8);
            INSERT INTO "Input" ("Id", "Name", "IsActive", "NotifyOnOpen", "NotifyOnClose") VALUES (1, 'Input 1', 1, 0, 0);
            """);

        await using var db = await database.Factory.CreateDbContextAsync(Cancel);
        var board = await db.Boards.SingleAsync(Cancel);
        Assert.Equal((1, "", ""), (board.Id, board.Name, board.Type));
        Assert.Equal(((string?)null, (int?)null, (string?)null, (string?)null), (board.Host, board.Port, board.Username, board.Password));
        var runtime = await db.BoardRuntimes.SingleAsync(Cancel);
        Assert.Equal((Earlier, (DateTime?)null, (DateTime?)null), (runtime.LastTickUtc!.Value, runtime.LastContactUtc, runtime.LongGapEndedUtc));
        Assert.Equal(["1:1:1", "8:1:8"], await db.Relays.OrderBy(r => r.Id).Select(r => $"{r.Id}:{r.BoardId}:{r.Channel}").ToListAsync(Cancel));
        Assert.Equal("1:1:1", await db.Inputs.Select(i => $"{i.Id}:{i.BoardId}:{i.Channel}").SingleAsync(Cancel));
    }

    // No address saved in the app, and neither the scheduler nor the recorder had saved anything: the settings keep
    // applying, and the runtime starts empty.
    [Fact]
    public async Task Should_LeaveTheAddressToTheSettings_WhenNoneWasSaved()
    {
        await using var database = await UpgradeAsync(
            """
            INSERT INTO "Installation" ("Id", "BoardType") VALUES (1, 'vm201');
            """);

        await using var db = await database.Factory.CreateDbContextAsync(Cancel);
        var board = await db.Boards.SingleAsync(Cancel);
        Assert.Equal(("vm201", (string?)null, (int?)null, (string?)null), (board.Type, board.Host, board.Port, board.Password));
        var runtime = await db.BoardRuntimes.SingleAsync(Cancel);
        Assert.Equal(((DateTime?)null, (DateTime?)null, (DateTime?)null), (runtime.LastTickUtc, runtime.LastContactUtc, runtime.LongGapEndedUtc));
    }

    [Fact]
    public async Task Should_PutTheBoardBackInTheSingletons_WhenMigratedBack()
    {
        await using var database = TestDatabase.Create();
        await database.Services.InitializeDatabaseAsync(relayCount: 4, inputCount: 1, Cancel);
        await using (var db = await database.Factory.CreateDbContextAsync(Cancel))
        {
            var board = await db.Boards.SingleAsync(Cancel);
            (board.Type, board.Host, board.Port, board.Username, board.Password) = ("vm204", "192.168.1.50", 80, "admin", "secret");
            var runtime = await db.BoardRuntimes.SingleAsync(Cancel);
            (runtime.LastTickUtc, runtime.LastContactUtc, runtime.LongGapEndedUtc) = (Earlier, Earlier.AddMinutes(5), Earlier.AddDays(-1));
            db.EventLog.Add(new EventLogEntry { TimestampUtc = Earlier, BoardId = board.Id, RelayId = 1, Actor = EventActors.System, Action = EventActions.On });
            var group = new RelayGroup { BoardId = board.Id, Name = "Fan heater", Icon = GroupIcons.Fan };
            group.AddStep("Fan", 1, startDelaySec: 3);
            group.AddStep("Heat", 2, startDelaySec: 3);
            db.RelayGroups.Add(group);
            await db.SaveChangesAsync(Cancel);
        }

        await using (var db = await database.Factory.CreateDbContextAsync(Cancel))
        {
            await db.GetService<IMigrator>().MigrateAsync(BeforeBoards, cancellationToken: Cancel);
        }

        var cs = database.ConnectionString;
        Assert.Equal("vm204", await ScalarAsync(cs, "SELECT \"BoardType\" FROM \"Installation\";"));
        Assert.Equal("192.168.1.50|80|admin|secret", await ScalarAsync(cs, "SELECT \"Host\" || '|' || \"Port\" || '|' || \"Username\" || '|' || \"Password\" FROM \"BoardSetting\";"));
        Assert.Equal("2026-11-13 10:00:00", await ScalarAsync(cs, "SELECT \"LastTickUtc\" FROM \"SchedulerState\";"));
        Assert.Equal("2026-11-13 10:05:00|2026-11-12 10:00:00", await ScalarAsync(cs, "SELECT \"LastContactUtc\" || '|' || \"LongGapEndedUtc\" FROM \"BoardWatchState\";"));
        Assert.Equal("4|1|1|2|1", await ScalarAsync(
            cs,
            """
            SELECT (SELECT COUNT(*) FROM "Relay") || '|' || (SELECT COUNT(*) FROM "Input") || '|' || (SELECT COUNT(*) FROM "EventLog") || '|' ||
                   (SELECT COUNT(*) FROM "RelayGroupMember") || '|' || (SELECT COUNT(*) FROM "RelayGroup");
            """));
        Assert.Equal(0L, await ScalarAsync(cs, "SELECT COUNT(*) FROM sqlite_master WHERE \"name\" IN ('Board', 'BoardRuntime');"));
    }

    [Fact]
    public async Task Should_KeepTheRelaysAStopTurnsOff()
    {
        await using var database = TestDatabase.Create();
        await database.Services.InitializeDatabaseAsync(relayCount: 8, Cancel);
        await using (var db = await database.Factory.CreateDbContextAsync(Cancel))
        {
            var group = new RelayGroup { BoardId = 1, Name = "Workshop heat", Icon = GroupIcons.Fan };
            group.AddStep("Fans", [1, 2]);
            db.RelayGroups.Add(group);
            await db.SaveChangesAsync(Cancel);
            db.GroupRuntimes.Add(new GroupRuntime { GroupId = group.Id, Phase = GroupPhases.Stopping, StopRelayIds = [2, 1] });
            await db.SaveChangesAsync(Cancel);
        }

        await using var check = await database.Factory.CreateDbContextAsync(Cancel);
        Assert.Equal([2, 1], (await check.GroupRuntimes.SingleAsync(Cancel)).StopRelayIds);
        Assert.Equal("[2,1]", await ScalarAsync(database.ConnectionString, "SELECT \"StopRelayIds\" FROM \"GroupRuntime\";"));
    }

    // Before a group's relays were in steps: one relay per place.
    private const string BeforeSteps = "20261115153057_AddInstallationLanguage";

    [Fact]
    public async Task Should_PutEachRelayOfAGroupInAStepOfItsOwn_WhenUpgraded()
    {
        await using var database = TestDatabase.Create();
        await database.Services.InitializeDatabaseAsync(relayCount: 8, Cancel);
        await using (var db = await database.Factory.CreateDbContextAsync(Cancel))
        {
            await db.GetService<IMigrator>().MigrateAsync(BeforeSteps, cancellationToken: Cancel);
        }

        await ExecuteAsync(
            database.ConnectionString,
            """
            INSERT INTO "RelayGroup" ("Id", "BoardId", "Name", "Icon", "MaxOnMinutes", "IsActive", "SortOrder") VALUES (1, 1, 'Fan heater', 'fan', 120, 1, 1), (2, 1, 'Spray', 'spray', NULL, 1, 2);
            INSERT INTO "RelayGroupMember" ("GroupId", "RelayId", "Position", "RoleName", "StartDelaySec", "RunOnSec") VALUES
                (1, 1, 1, 'Fan', 3, 300), (1, 2, 2, 'Heat', 3, 0), (2, 5, 1, 'Ventilation', 3, 120), (2, 6, 2, 'Compressor', 10, 60), (2, 7, 3, 'Air', 2, 0);
            INSERT INTO "GroupRuntime" ("GroupId", "Phase", "TargetLevel", "PendingPosition", "PendingOn", "PendingSinceUtc", "NextStepAtUtc") VALUES
                (1, 'stopping', 0, 1, 1, '2026-11-15 10:00:00', NULL), (2, 'starting', 3, NULL, 0, NULL, '2026-11-15 10:00:03');
            """);
        await using (var db = await database.Factory.CreateDbContextAsync(Cancel))
        {
            await db.Database.MigrateAsync(Cancel);
        }

        await using var check = await database.Factory.CreateDbContextAsync(Cancel);
        var steps = await check.RelayGroupSteps.Include(s => s.Members).OrderBy(s => s.GroupId).ThenBy(s => s.Position).ToListAsync(Cancel);
        Assert.Equal(
            [(1, 1, "Fan", 3, 300, 1), (1, 2, "Heat", 3, 0, 2), (2, 1, "Ventilation", 3, 120, 5), (2, 2, "Compressor", 10, 60, 6), (2, 3, "Air", 2, 0, 7)],
            steps.Select(s => (s.GroupId, s.Position, s.Name, s.StartDelaySec, s.RunOnSec, Assert.Single(s.Members).RelayId)));
        Assert.All(steps, s => Assert.Equal((1, s.GroupId), (s.Members[0].Order, s.Members[0].GroupId)));
        var runtimes = await check.GroupRuntimes.OrderBy(r => r.GroupId).ToListAsync(Cancel);
        Assert.Equal(((int?)1, (int?)null, true, 0), (runtimes[0].PendingStep, runtimes[0].PendingRelayId, runtimes[0].PendingOn, runtimes[0].StopRelayIds.Count));
        Assert.Equal((GroupPhases.Starting, 3, (int?)null), (runtimes[1].Phase, runtimes[1].TargetLevel, runtimes[1].PendingStep));
        Assert.Equal(0L, await ScalarAsync(database.ConnectionString, "SELECT COUNT(*) FROM pragma_foreign_key_check;"));
    }

    [Fact]
    public async Task Should_GiveEachRelayAPlaceOfItsOwn_WhenMigratedBackFromSteps()
    {
        await using var database = TestDatabase.Create();
        await database.Services.InitializeDatabaseAsync(relayCount: 8, Cancel);
        await using (var db = await database.Factory.CreateDbContextAsync(Cancel))
        {
            var heater = new RelayGroup { BoardId = 1, Name = "Workshop heat", Icon = GroupIcons.Fan };
            heater.AddStep("Fans", [1, 2], runOnSec: 180);
            heater.AddStep("Heaters", [3, 4], startDelaySec: 10);
            var fanHeater = new RelayGroup { BoardId = 1, Name = "Fan heater", Icon = GroupIcons.Fan };
            fanHeater.AddStep("Fan", 5, runOnSec: 300);
            fanHeater.AddStep("Heat", 6);
            db.RelayGroups.AddRange(heater, fanHeater);
            await db.SaveChangesAsync(Cancel);
            db.GroupRuntimes.Add(new GroupRuntime { GroupId = heater.Id, Phase = GroupPhases.Starting, TargetLevel = 2, PendingStep = 2, PendingOn = true });
            db.GroupRuntimes.Add(new GroupRuntime { GroupId = fanHeater.Id, Phase = GroupPhases.Stopping, PendingStep = 2, PendingOn = false });
            await db.SaveChangesAsync(Cancel);
            await db.GetService<IMigrator>().MigrateAsync(BeforeSteps, cancellationToken: Cancel);
        }

        Assert.Equal(
            "1:1:Relay 1:180:3|1:2:Relay 2:180:3|1:3:Relay 3:0:10|1:4:Relay 4:0:10|2:1:Fan:300:3|2:2:Heat:0:3",
            await ScalarAsync(
                database.ConnectionString,
                """
                SELECT group_concat(x, '|') FROM (SELECT "GroupId" || ':' || "Position" || ':' || "RoleName" || ':' || "RunOnSec" || ':' || "StartDelaySec" AS x
                FROM "RelayGroupMember" ORDER BY "GroupId", "Position");
                """));
        Assert.Equal("1:-:0|2:2:0", await ScalarAsync(
            database.ConnectionString,
            "SELECT group_concat(x, '|') FROM (SELECT \"GroupId\" || ':' || coalesce(\"PendingPosition\", '-') || ':' || \"PendingOn\" AS x FROM \"GroupRuntime\" ORDER BY \"GroupId\");"));
        Assert.Equal(0L, await ScalarAsync(database.ConnectionString, "SELECT COUNT(*) FROM sqlite_master WHERE \"name\" = 'RelayGroupStep';"));
        Assert.Equal(0L, await ScalarAsync(database.ConnectionString, "SELECT COUNT(*) FROM pragma_foreign_key_check;"));

        // And up again: one relay per step, as any group made before.
        await using (var db = await database.Factory.CreateDbContextAsync(Cancel))
        {
            await db.Database.MigrateAsync(Cancel);
        }

        Assert.Equal(6L, await ScalarAsync(database.ConnectionString, "SELECT COUNT(*) FROM \"RelayGroupStep\";"));
    }

    // A database as the version before the board's own row left it, with the rows the SQL adds, brought up to date.
    private static async Task<TestDatabase> UpgradeAsync(string sql)
    {
        var database = TestDatabase.Create();
        Directory.CreateDirectory(Path.GetDirectoryName(database.FilePath)!);
        await using (var db = await database.Factory.CreateDbContextAsync(Cancel))
        {
            await db.GetService<IMigrator>().MigrateAsync(BeforeBoards, cancellationToken: Cancel);
        }

        await ExecuteAsync(database.ConnectionString, sql);
        await using (var db = await database.Factory.CreateDbContextAsync(Cancel))
        {
            await db.Database.MigrateAsync(Cancel);
        }

        return database;
    }

    private static async Task ExecuteAsync(string connectionString, string sql)
    {
        await using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync(Cancel);
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync(Cancel);
    }

    private static async Task<object?> ScalarAsync(string connectionString, string sql)
    {
        await using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync(Cancel);
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return await command.ExecuteScalarAsync(Cancel);
    }

    private static Task<object?> PragmaAsync(string connectionString, string pragma) =>
        ScalarAsync(connectionString, $"PRAGMA {pragma};");
}
