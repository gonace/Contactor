using Contactor.Boards;
using Contactor.Web.Features.Boards;
using Contactor.Web.Features.Location;
using Contactor.Web.Persistence;

namespace Contactor.Tests.Web;

/// <summary>
/// What a board replace keeps and what goes (Issue #32). The old board, Workshop, has 8 relays (ids 11–18 on channels
/// 1–8), 2 inputs (41, 42), 1 analog input (51), the groups Fan heater (Fan: relay 11; Heat: relay 12) and Booth (Fans:
/// relays 13 and 14; Paint: relay 15; Lamp: relay 18), the schedules 31 (relay 16, weekdays 06:30–08:00), 32 (Fan heater,
/// every day 22:00–02:00), 33 (Booth, Saturday 08:00–12:00) and 34 (relay 17, paused), and the input actions 61 (input
/// 41 → relay 16), 62 (input 42 → Fan heater) and 63 (input 41 → Booth). Times are Europe/Stockholm, UTC+1 in November.
/// </summary>
public sealed class BoardReplacePlanTests
{
    private const int FanHeater = 1;
    private const int Booth = 2;

    private static readonly TimeZoneInfo Stockholm = TimeZoneInfo.FindSystemTimeZoneById("Europe/Stockholm");

    // Tuesday 3 November 2026, 07:00 in Stockholm: relay 16's schedule runs.
    private static readonly DateTime Now = new(2026, 11, 3, 6, 0, 0, DateTimeKind.Utc);

    private static readonly ReplaceNewBoard Vm204 = new(4, 4, 0, ChannelMask.None);
    private static readonly ReplaceNewBoard SameSize = new(8, 2, 1, ChannelMask.None);

    [Fact]
    public void Should_KeepEverything_OnTheSameChannels_ByDefault()
    {
        var plan = Make(Workshop(), SameSize);

        Assert.True(plan.IsAllowed);
        Assert.Equal(Enumerable.Range(11, 8), plan.Relays.Select(r => r.RelayId));
        Assert.All(plan.Relays, r => Assert.Equal(r.OldChannel, r.Channel));
        Assert.Equal(("Fan", true, (int?)60), (plan.Relays[0].Name, plan.Relays[0].IsActive, plan.Relays[0].MaxOnMinutes));
        Assert.Equal([41, 42], plan.Inputs.Select(i => i.InputId));
        Assert.Equal((true, true), (plan.Inputs[0].NotifyOnOpen, plan.Inputs[0].NotifyOnClose));
        Assert.Equal(("Heat probe", "C", new AnalogScalePoints(0, -20, 10, 80)), (plan.AnalogInputs[0].Name, plan.AnalogInputs[0].Unit, plan.AnalogInputs[0].Scale));
        Assert.Equal(["1:101=11|102=12", "2:201=13.14|202=15|203=18"], plan.Groups.Select(Shape));
        Assert.Equal([31, 32, 33, 34], plan.KeptScheduleIds);
        Assert.Equal([61, 62, 63], plan.KeptInputActionIds);
        Assert.Equal(
            new ReplaceCounts(new(8, 0), new(2, 0), new(1, 0), new(2, 0), new(4, 0), new(3, 0)),
            plan.Counts);
        Assert.Empty(plan.ActionNotes);
        Assert.Empty(plan.GroupNotes);
        Assert.Empty(plan.FreshRelayChannels);
    }

    [Fact]
    public void Should_DropARelaysSchedulesAndInputActions_WithANote_WhenTheRelayIsLeftOut()
    {
        var old = Workshop();

        var plan = Make(old, SameSize, Mapping(old, SameSize, relays: [(16, null)]));

        Assert.True(plan.IsAllowed);
        Assert.Equal([16], plan.LeftOutRelayIds);
        Assert.Equal([31], plan.DeletedScheduleIds);
        Assert.Equal([61], plan.DeletedInputActionIds);
        Assert.Equal(new ReplaceActionNote(61, 41, 16, null, ReplaceActionCause.Relay), Assert.Single(plan.ActionNotes));
        Assert.Empty(plan.GroupNotes);
        Assert.Equal([6], plan.FreshRelayChannels);
    }

    [Fact]
    public void Should_TakeALeftOutRelayOutOfItsStep_RemoveAnEmptyStep_AndRenumberTheSteps()
    {
        var old = Workshop();

        var plan = Make(old, SameSize, Mapping(old, SameSize, relays: [(13, null), (15, null)]));

        var booth = plan.Groups.Single(g => g.GroupId == Booth);
        Assert.Equal("2:201=14|203=18", Shape(booth));
        Assert.Equal([1, 2], booth.Steps.Select(s => s.Position));
        Assert.Equal([202], booth.RemovedStepIds);
        Assert.Contains(33, plan.KeptScheduleIds);
        Assert.Empty(plan.GroupNotes);
    }

    [Theory]
    [InlineData(new[] { 12 }, FanHeater, new[] { 12 }, 1)]
    [InlineData(new[] { 11, 12 }, FanHeater, new[] { 11, 12 }, 0)]
    [InlineData(new[] { 13, 14, 15 }, Booth, new[] { 13, 14, 15 }, 1)]
    public void Should_LeaveOutAGroupWithTooFewRelaysLeft_WithItsSchedulesAndInputActions(int[] leftOut, int groupId, int[] noted, int relaysLeft)
    {
        var old = Workshop();

        var plan = Make(old, SameSize, Mapping(old, SameSize, relays: [.. leftOut.Select(id => (id, (int?)null))]));

        Assert.True(plan.IsAllowed);
        Assert.Equal([groupId], plan.DeletedGroupIds);
        Assert.DoesNotContain(plan.Groups, g => g.GroupId == groupId);
        Assert.Equal(new ReplaceGroupNote(groupId, noted, relaysLeft, 1), Assert.Single(plan.GroupNotes), new GroupNoteComparer());
        var schedule = groupId == FanHeater ? 32 : 33;
        var action = groupId == FanHeater ? 62 : 63;
        Assert.Contains(schedule, plan.DeletedScheduleIds);
        Assert.Equal(new ReplaceActionNote(action, groupId == FanHeater ? 42 : 41, null, groupId, ReplaceActionCause.Group), Assert.Single(plan.ActionNotes));

        // Its relays that are kept stay, out of any group.
        Assert.Equal(8 - leftOut.Length, plan.Relays.Count);
    }

    [Theory]
    [InlineData("groups", 8, 0, 0, 2, 2, 2, 1, 2)]
    [InlineData("schedules", 8, 0, 2, 0, 0, 4, 3, 0)]
    [InlineData("actions", 8, 0, 2, 0, 4, 0, 0, 3)]
    public void Should_DropWhatIsUnticked(
        string unticked, int relaysKept, int relaysDeleted, int groupsKept, int groupsDeleted, int schedulesKept, int schedulesDeleted, int actionsKept, int actionsDeleted)
    {
        var choices = unticked switch
        {
            "groups" => ReplaceChoices.All with { Groups = false },
            "schedules" => ReplaceChoices.All with { Schedules = false },
            _ => ReplaceChoices.All with { InputActions = false },
        };
        var old = Workshop();

        var plan = BoardReplacePlan.Make(old, SameSize, choices, ReplaceMapping.Default(old, SameSize, choices), Now, Stockholm);

        Assert.Equal(new ReplaceCount(relaysKept, relaysDeleted), plan.Counts.Relays);
        Assert.Equal(new ReplaceCount(groupsKept, groupsDeleted), plan.Counts.Groups);
        Assert.Equal(new ReplaceCount(schedulesKept, schedulesDeleted), plan.Counts.Schedules);
        Assert.Equal(new ReplaceCount(actionsKept, actionsDeleted), plan.Counts.InputActions);

        // Unticking groups: the actions on them go with a note, as a group left out does; no group is "too few".
        int[] noted = unticked == "groups" ? [62, 63] : [];
        Assert.Equal(noted, plan.ActionNotes.Select(n => n.InputActionId));
        Assert.Empty(plan.GroupNotes);
    }

    [Fact]
    public void Should_ResetNamesAndAutoOffToTheNewChannelsDefaults_WhenUnticked()
    {
        var old = Workshop();
        var choices = ReplaceChoices.All with { Names = false, AutoOff = false };
        var mapping = Mapping(old, SameSize, relays: [(11, 3), (13, 1)]);

        var plan = BoardReplacePlan.Make(old, SameSize, choices, mapping, Now, Stockholm);

        var fan = plan.Relays.Single(r => r.RelayId == 11);
        Assert.Equal(("Relay 3", true, 3, (int?)Relay.DefaultMaxOnMinutes), (fan.Name, fan.IsActive, fan.SortOrder, fan.MaxOnMinutes));
        Assert.Equal(("Relay 8", true), (plan.Relays.Single(r => r.RelayId == 18).Name, plan.Relays.Single(r => r.RelayId == 18).IsActive));
        Assert.Equal(("Input 1", true, false, false), (plan.Inputs[0].Name, plan.Inputs[0].IsActive, plan.Inputs[0].NotifyOnOpen, plan.Inputs[0].NotifyOnClose));
        Assert.Equal(
            new KeptAnalogInput(51, 1, 1, "Analog 1", true, AnalogUnits.None, "", null),
            plan.AnalogInputs[0]);
        Assert.All(plan.Groups, g => Assert.Equal(RelayGroup.DefaultMaxOnMinutes, g.MaxOnMinutes));
    }

    [Theory]
    [InlineData(11, 2, ReplaceRefusalKind.RelayTwice, 12)]
    [InlineData(11, 9, ReplaceRefusalKind.RelayOutOfRange, 11)]
    [InlineData(11, 0, ReplaceRefusalKind.RelayOutOfRange, 11)]
    [InlineData(11, -1, ReplaceRefusalKind.RelayOutOfRange, 11)]
    [InlineData(99, 3, ReplaceRefusalKind.UnknownRelay, 99)]
    public void Should_RefuseAMapping_ThatTakesARelayTwiceOrOneTheNewBoardHasNot(int relayId, int channel, ReplaceRefusalKind kind, int refusedId)
    {
        var old = Workshop();

        var plan = Make(old, SameSize, Mapping(old, SameSize, relays: [(relayId, channel)]));

        Assert.False(plan.IsAllowed);
        Assert.Contains(plan.Refusals, r => r.Kind == kind && r.OldId == refusedId);
    }

    [Fact]
    public void Should_LetAnotherRelayTakeAChannel_ARefusedRelayWanted()
    {
        var old = Workshop();
        var board = SameSize with { Unavailable = ChannelMask.Of(2) };

        // Heat (in Fan heater, kept with Fan) may not have channel 2, so it takes nothing: Compressor (in no group) gets 2, not "twice".
        var plan = Make(old, board, Mapping(old, board, relays: [(12, 2), (16, 2)]));

        Assert.Equal([new ReplaceRefusal(ReplaceRefusalKind.UnavailableForGroup, 12, 2)], plan.Refusals);
        Assert.DoesNotContain(plan.Relays, r => r.RelayId == 12);
        Assert.Equal(2, plan.Relays.Single(r => r.RelayId == 16).Channel);
    }

    [Fact]
    public void Should_RefuseInputsAndAnalogInputsTakenTwiceOrOutOfRange()
    {
        var old = Workshop();
        var mapping = Mapping(old, SameSize) with
        {
            Inputs = new Dictionary<int, int?> { [41] = 2, [42] = 2 },
            AnalogInputs = new Dictionary<int, int?> { [51] = 2 },
        };

        var plan = Make(old, SameSize, mapping);

        Assert.Equal(
            [new ReplaceRefusal(ReplaceRefusalKind.InputTwice, 42, 2), new ReplaceRefusal(ReplaceRefusalKind.AnalogInputOutOfRange, 51, 2)],
            plan.Refusals);
    }

    [Fact]
    public void Should_NeverGiveAKeptGroupsRelay_ARelayTheNewBoardControlsByItself()
    {
        var old = Workshop();
        var board = SameSize with { Unavailable = ChannelMask.Of([2, 6]) };

        // By default, Heat (in Fan heater) is left out rather than given channel 2; relay 16 (in no group) takes 6.
        var plan = Make(old, board);
        Assert.True(plan.IsAllowed);
        Assert.Equal([12], plan.LeftOutRelayIds);
        Assert.True(plan.Relays.Single(r => r.RelayId == 16).Unavailable);

        // Given by hand while Fan is kept, Fan heater is kept: it is refused, and step 4 doesn't offer it. Without groups
        // kept it is allowed.
        var mapping = Mapping(old, board, relays: [(12, 2)]);
        Assert.Equal([new ReplaceRefusal(ReplaceRefusalKind.UnavailableForGroup, 12, 2)], Make(old, board, mapping).Refusals);
        Assert.False(BoardReplacePlan.MayTake(old, board, ReplaceChoices.All, mapping, 12, 2));
        Assert.True(BoardReplacePlan.MayTake(old, board, ReplaceChoices.All, mapping, 16, 2));
        Assert.True(BoardReplacePlan.Make(old, board, ReplaceChoices.All with { Groups = false }, mapping, Now, Stockholm).IsAllowed);
        Assert.True(BoardReplacePlan.MayTake(old, board, ReplaceChoices.All with { Groups = false }, mapping, 12, 2));
    }

    [Fact]
    public void Should_LetAGroupsRelayTakeARelayTheNewBoardControlsByItself_WhenItsGroupIsLeftOut()
    {
        var old = Workshop();
        var board = SameSize with { Unavailable = ChannelMask.Of(2) };

        // Fan is left out, so Fan heater goes for too few relays, and Heat may have channel 2 on its own.
        var mapping = Mapping(old, board, relays: [(11, null), (12, 2)]);
        var plan = Make(old, board, mapping);

        Assert.True(plan.IsAllowed);
        Assert.True(BoardReplacePlan.MayTake(old, board, ReplaceChoices.All, mapping, 12, 2));
        Assert.True(plan.Relays.Single(r => r.RelayId == 12).Unavailable);
        Assert.Equal([FanHeater], plan.DeletedGroupIds);
        Assert.Equal(new ReplaceGroupNote(FanHeater, [11], 1, 1), Assert.Single(plan.GroupNotes), new GroupNoteComparer());
    }

    [Fact]
    public void Should_RefuseAGroupsRelayARelayTheNewBoardControlsByItself_WhenTheGroupIsKeptWithIt()
    {
        var old = Workshop();
        var board = SameSize with { Unavailable = ChannelMask.Of(5) };

        // Booth without Fan 1 and Fan 2 still has Paint and Lamp, so it is kept with Paint on channel 5: Paint is refused,
        // although Booth without Paint would be left out. Without Lamp too, Booth goes and Paint may have channel 5.
        var kept = Mapping(old, board, relays: [(13, null), (14, null), (15, 5)]);
        Assert.Equal([new ReplaceRefusal(ReplaceRefusalKind.UnavailableForGroup, 15, 5)], Make(old, board, kept).Refusals);
        Assert.False(BoardReplacePlan.MayTake(old, board, ReplaceChoices.All, kept, 15, 5));

        var leftOut = Mapping(old, board, relays: [(13, null), (14, null), (15, 5), (18, null)]);
        Assert.True(Make(old, board, leftOut).IsAllowed);
        Assert.True(BoardReplacePlan.MayTake(old, board, ReplaceChoices.All, leftOut, 15, 5));
    }

    [Fact]
    public void Should_AgreeWithMayTake_AndKeepNoRelayTheNewBoardControlsByItselfInAGroup_ForEveryMapping()
    {
        var old = Workshop();
        var board = SameSize with { Unavailable = ChannelMask.Of([3, 5]) };
        int[] booth = [13, 14, 15, 18];

        // Each of Booth's relays on its own channel or left out.
        for (var leftOut = 0; leftOut < 1 << booth.Length; leftOut++)
        {
            var mapping = Mapping(old, board, relays: [.. booth.Select((id, i) => (id, (leftOut & (1 << i)) == 0 ? id - 10 : (int?)null))]);
            var plan = Make(old, board, mapping);

            foreach (var id in booth.Where((_, i) => (leftOut & (1 << i)) == 0))
            {
                var refused = plan.Refusals.Any(r => r.OldId == id);
                Assert.Equal(!refused, BoardReplacePlan.MayTake(old, board, ReplaceChoices.All, mapping, id, id - 10));
            }

            if (plan.IsAllowed)
            {
                var unavailable = plan.Relays.Where(r => r.Unavailable).Select(r => r.RelayId).ToHashSet();
                Assert.DoesNotContain(plan.Groups.SelectMany(g => g.Steps).SelectMany(s => s.RelayIds), unavailable.Contains);
            }
        }
    }

    [Fact]
    public void Should_LeaveOutInputsAndAnalogInputs_TheNewBoardHasNot_WithTheirActions()
    {
        var old = Workshop();
        var board = new ReplaceNewBoard(8, 0, 0, ChannelMask.None);

        var plan = Make(old, board);

        Assert.True(plan.IsAllowed);
        Assert.Empty(plan.Inputs);
        Assert.Empty(plan.AnalogInputs);
        Assert.Equal([41, 42], plan.LeftOutInputIds);
        Assert.Equal([51], plan.LeftOutAnalogInputIds);
        Assert.Equal([61, 62, 63], plan.DeletedInputActionIds);
        Assert.All(plan.ActionNotes, n => Assert.Equal(ReplaceActionCause.Input, n.Cause));
        Assert.Equal(3, plan.ActionNotes.Count);
    }

    [Fact]
    public void Should_MoveInputsAndAnalogInputs_AndLeaveOneOut_WithItsActions()
    {
        var old = Workshop();
        var board = new ReplaceNewBoard(8, 4, 2, ChannelMask.None);
        var mapping = Mapping(old, board) with
        {
            Inputs = new Dictionary<int, int?> { [41] = null, [42] = 4 },
            AnalogInputs = new Dictionary<int, int?> { [51] = 2 },
        };

        var plan = Make(old, board, mapping);

        Assert.Equal((42, 2, 4), (plan.Inputs.Single().InputId, plan.Inputs.Single().OldChannel, plan.Inputs.Single().Channel));
        Assert.Equal((1, 2), (plan.AnalogInputs.Single().OldChannel, plan.AnalogInputs.Single().Channel));
        Assert.Equal([61, 63], plan.DeletedInputActionIds);
        Assert.Equal([1, 2, 3], plan.FreshInputChannels);
        Assert.Equal([1], plan.FreshAnalogInputChannels);
    }

    [Fact]
    public void Should_LeaveOutTheRelaysAFourRelayBoardHasNot()
    {
        var plan = Make(Workshop(), Vm204);

        Assert.True(plan.IsAllowed);
        Assert.Equal([15, 16, 17, 18], plan.LeftOutRelayIds);
        Assert.Equal(["1:101=11|102=12", "2:201=13.14"], plan.Groups.Select(Shape));
        Assert.Equal([31, 34], plan.DeletedScheduleIds);
        Assert.Equal([61], plan.DeletedInputActionIds);
        Assert.Empty(plan.FreshRelayChannels);
        Assert.Equal([3, 4], plan.FreshInputChannels);
        Assert.Equal([51], plan.LeftOutAnalogInputIds);
    }

    [Fact]
    public void Should_KeepAll64Relays_AndSeedTheNewChannels()
    {
        var old = Workshop() with { Relays = [.. Enumerable.Range(1, 40).Select(c => new Relay { Id = 100 + c, Channel = c, Name = $"R{c}", IsActive = true })] };
        var board = new ReplaceNewBoard(ChannelMask.MaxChannels, 0, 0, ChannelMask.None);

        var plan = Make(old, board);

        Assert.Equal(40, plan.Relays.Count);
        Assert.Equal(Enumerable.Range(41, 24), plan.FreshRelayChannels);
        Assert.Throws<ArgumentOutOfRangeException>(() => Make(old, board with { RelayCount = ChannelMask.MaxChannels + 1 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => Make(old, board with { InputCount = -1 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => Make(old, board with { AnalogInputCount = ChannelMask.MaxChannels + 1 }));
    }

    [Fact]
    public void Should_KeepNothing_FromABoardWithNothing()
    {
        var old = new ReplaceOldBoard([], [], [], [], [], []);

        var plan = Make(old, Vm204);

        Assert.True(plan.IsAllowed);
        Assert.Equal(new ReplaceCounts(new(0, 0), new(0, 0), new(0, 0), new(0, 0), new(0, 0), new(0, 0)), plan.Counts);
        Assert.Equal([1, 2, 3, 4], plan.FreshRelayChannels);
    }

    [Fact]
    public void Should_Throw_OnAnIdTwice()
    {
        var old = Workshop();
        var twice = old with { Schedules = [.. old.Schedules, MakeSchedule(31, relayId: 17, ScheduleDays.All, 6, 7)] };

        Assert.Throws<ArgumentException>(() => BoardReplacePlan.Make(twice, SameSize, ReplaceChoices.All, Mapping(old, SameSize), Now, Stockholm));
    }

    [Theory]
    // Tuesday 07:00: relay 16's weekday run, until 08:00.
    [InlineData(2026, 11, 3, 6, 0, "relay 16 until 07:00")]
    // Wednesday 01:30: Fan heater's Tuesday run over midnight, until 02:00.
    [InlineData(2026, 11, 4, 0, 30, "group 1 until 01:00")]
    // Wednesday 03:00: nothing.
    [InlineData(2026, 11, 4, 2, 0, "")]
    // Saturday 09:00: Booth, until 12:00; relay 17's paused schedule doesn't count.
    [InlineData(2026, 11, 7, 8, 0, "group 2 until 11:00")]
    // Sunday 29 March, 01:45 CET: Fan heater's Saturday run ends at 02:00, which the spring change skips, so at 03:00 CEST.
    [InlineData(2026, 3, 29, 0, 45, "group 1 until 01:00")]
    // Sunday 25 October, 01:30 CEST: Fan heater's Saturday run ends at the first 02:00 of the autumn change.
    [InlineData(2026, 10, 24, 23, 30, "group 1 until 00:00")]
    public void Should_ListTheSchedulesRunningNow_AsWhatTurnsOnAtOnce(int year, int month, int day, int hour, int minute, string expected)
    {
        var old = Workshop();
        var now = new DateTime(year, month, day, hour, minute, 0, DateTimeKind.Utc);

        var plan = BoardReplacePlan.Make(old, SameSize, ReplaceChoices.All, Mapping(old, SameSize), now, Stockholm);

        Assert.Equal(expected, string.Join("; ", plan.TurnsOnAtOnce.Select(Describe)));
    }

    [Fact]
    public void Should_ListASunScheduleRunningNow_AndSkipARelayTheNewBoardControlsByItself()
    {
        var old = Workshop();
        // Relay 17: sunset to 23:00 every day; at 18:00 in November the sun has set in Stockholm.
        var sun = MakeSchedule(35, relayId: 17, ScheduleDays.All, 0, 23);
        sun.OnKind = ScheduleTimeKind.Sunset;
        old = old with { Schedules = [.. old.Schedules, sun] };
        var now = new DateTime(2026, 11, 3, 17, 0, 0, DateTimeKind.Utc);
        var location = new AppLocation(null, 59.33, 18.07);

        var plan = BoardReplacePlan.Make(old, SameSize, ReplaceChoices.All, Mapping(old, SameSize), now, Stockholm, location);
        Assert.Equal(["relay 17 until 22:00"], plan.TurnsOnAtOnce.Select(Describe));

        var unavailable = SameSize with { Unavailable = ChannelMask.Of(7) };
        Assert.Empty(BoardReplacePlan.Make(old, unavailable, ReplaceChoices.All, Mapping(old, unavailable), now, Stockholm, location).TurnsOnAtOnce);
    }

    [Fact]
    public void Should_KeepTheFingerprint_ForTheSameInputs_AndChangeIt_WhenWhatIsKeptChanges()
    {
        var old = Workshop();
        var fingerprint = Make(old, SameSize).Fingerprint;

        // The same, in another order, renamed and at another time.
        var shuffled = Workshop() with { Relays = [.. Workshop().Relays.Reverse()], Schedules = [.. Workshop().Schedules.Reverse()] };
        shuffled.Relays[0].Name = "Renamed";
        Assert.Equal(fingerprint, BoardReplacePlan.Make(shuffled, SameSize, ReplaceChoices.All, Mapping(shuffled, SameSize), Now.AddHours(5), Stockholm).Fingerprint);

        // A schedule added meanwhile, a group added, another mapping, another tick.
        var withSchedule = old with { Schedules = [.. old.Schedules, MakeSchedule(36, relayId: 18, ScheduleDays.All, 6, 7)] };
        var withGroup = Workshop();
        withGroup = withGroup with { Groups = [.. withGroup.Groups, Group(3, (301, [16]), (302, [17]))] };
        Assert.NotEqual(fingerprint, Make(withSchedule, SameSize).Fingerprint);
        Assert.NotEqual(fingerprint, Make(withGroup, SameSize).Fingerprint);
        Assert.NotEqual(fingerprint, Make(old, SameSize, Mapping(old, SameSize, relays: [(16, null)])).Fingerprint);
        Assert.NotEqual(fingerprint, BoardReplacePlan.Make(old, SameSize, ReplaceChoices.All with { AutoOff = false }, Mapping(old, SameSize), Now, Stockholm).Fingerprint);
    }

    [Fact]
    public void Should_ChangeTheFingerprint_WhenTheNewBoardsCountsChange()
    {
        var old = Workshop();
        var two = new ReplaceNewBoard(8, 2, 1, ChannelMask.None);
        var eight = two with { InputCount = 8 };

        Assert.NotEqual(Make(old, two).Fingerprint, Make(old, eight).Fingerprint);
    }

    [Fact]
    public void Should_KeepTheStepsInPositionOrder_WhenTheyAreListedOutOfOrder()
    {
        var old = Workshop();
        var booth = old.Groups.Single(g => g.Id == Booth);
        booth.Steps.Reverse();

        var plan = Make(old, SameSize, Mapping(old, SameSize, relays: [(15, null)]));

        var kept = plan.Groups.Single(g => g.GroupId == Booth);
        Assert.Equal("2:201=13.14|203=18", Shape(kept));
        Assert.Equal([1, 2], kept.Steps.Select(s => s.Position));
        Assert.Equal([202], kept.RemovedStepIds);
    }

    private static BoardReplacePlan Make(ReplaceOldBoard old, ReplaceNewBoard board, ReplaceMapping? mapping = null)
    {
        return BoardReplacePlan.Make(old, board, ReplaceChoices.All, mapping ?? ReplaceMapping.Default(old, board, ReplaceChoices.All), Now, Stockholm);
    }

    // The default mapping, with the given relays changed.
    private static ReplaceMapping Mapping(ReplaceOldBoard old, ReplaceNewBoard board, IReadOnlyList<(int Id, int? Channel)>? relays = null)
    {
        var mapping = ReplaceMapping.Default(old, board, ReplaceChoices.All);
        var changed = mapping.Relays.ToDictionary(p => p.Key, p => p.Value);
        foreach (var (id, channel) in relays ?? [])
        {
            changed[id] = channel;
        }

        return mapping with { Relays = changed };
    }

    private static string Shape(KeptGroup group)
    {
        return $"{group.GroupId}:{string.Join('|', group.Steps.Select(s => $"{s.StepId}={string.Join('.', s.RelayIds)}"))}";
    }

    private static string Describe(ReplaceStart start)
    {
        var what = start.RelayId is { } relayId ? $"relay {relayId}" : $"group {start.GroupId}";
        return $"{what} until {start.OffUtc:HH:mm}";
    }

    private static ReplaceOldBoard Workshop()
    {
        string[] names = ["Fan", "Heat", "Fan 1", "Fan 2", "Paint", "Compressor", "Lights", "Lamp"];
        List<Relay> relays = [.. names.Select((name, i) => new Relay
        {
            Id = 11 + i,
            BoardId = 1,
            Channel = i + 1,
            Name = name,
            IsActive = i != 6,
            MaxOnMinutes = i == 0 ? 60 : Relay.DefaultMaxOnMinutes,
            SortOrder = i + 1,
        })];
        List<Input> inputs =
        [
            new() { Id = 41, BoardId = 1, Channel = 1, Name = "Door", NotifyOnOpen = true, NotifyOnClose = true },
            new() { Id = 42, BoardId = 1, Channel = 2, Name = "Thermostat", IsActive = false },
        ];
        List<AnalogInput> analog =
        [
            new() { Id = 51, BoardId = 1, Channel = 1, Name = "Heat probe", Unit = AnalogUnits.Celsius, Volts1 = 0, Value1 = -20, Volts2 = 10, Value2 = 80 },
        ];
        var fanHeater = Group(FanHeater, (101, [11]), (102, [12]));
        fanHeater.MaxOnMinutes = 240;
        var booth = Group(Booth, (201, [13, 14]), (202, [15]), (203, [18]));
        var paused = MakeSchedule(34, relayId: 17, ScheduleDays.All, 0, 23);
        paused.IsEnabled = false;
        List<Schedule> schedules =
        [
            MakeSchedule(31, relayId: 16, ScheduleDays.Weekdays, 6, 8, onMinute: 30),
            MakeSchedule(32, groupId: FanHeater, days: ScheduleDays.All, onHour: 22, offHour: 2),
            MakeSchedule(33, groupId: Booth, days: ScheduleDays.Saturday, onHour: 8, offHour: 12),
            paused,
        ];
        List<InputAction> actions =
        [
            new() { Id = 61, InputId = 41, RelayId = 16, WhenClosed = true },
            new() { Id = 62, InputId = 42, GroupId = FanHeater, WhenClosed = true, WhenOpened = false },
            new() { Id = 63, InputId = 41, GroupId = Booth, WhenOpened = true },
        ];
        return new ReplaceOldBoard(relays, inputs, analog, [fanHeater, booth], schedules, actions);
    }

    private static RelayGroup Group(int id, params (int StepId, int[] RelayIds)[] steps)
    {
        var group = new RelayGroup { Id = id, BoardId = 1, Name = $"Group {id}", SortOrder = id };
        foreach (var (stepId, relayIds) in steps)
        {
            group.AddStep($"Step {stepId}", relayIds).Id = stepId;
        }

        return group;
    }

    private static Schedule MakeSchedule(int id, int? relayId = null, ScheduleDays days = ScheduleDays.All, int onHour = 0, int offHour = 0, int? groupId = null, int onMinute = 0)
    {
        return new Schedule
        {
            Id = id,
            RelayId = relayId,
            GroupId = groupId,
            Days = days,
            OnTime = new TimeOnly(onHour, onMinute),
            OffTime = new TimeOnly(offHour, 0),
            IsEnabled = true,
            CreatedBy = "ted@example.com",
        };
    }

    // Records compare their lists by reference: compare a note by its parts.
    private sealed class GroupNoteComparer : IEqualityComparer<ReplaceGroupNote>
    {
        public bool Equals(ReplaceGroupNote? x, ReplaceGroupNote? y)
        {
            return x is not null && y is not null
                && (x.GroupId, x.RelaysLeft, x.Schedules) == (y.GroupId, y.RelaysLeft, y.Schedules)
                && x.LeftOutRelayIds.SequenceEqual(y.LeftOutRelayIds);
        }

        public int GetHashCode(ReplaceGroupNote obj)
        {
            return obj.GroupId;
        }
    }
}
