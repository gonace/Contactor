using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Contactor.Boards;
using Contactor.Web.Features.Groups;
using Contactor.Web.Features.Location;
using Contactor.Web.Features.Schedules;
using Contactor.Web.Persistence;

namespace Contactor.Web.Features.Boards;

/// <summary>
/// What a board replace keeps and what goes (Issue #32): the one place for it. Pure: it takes the old board as saved,
/// the new board as it answered, the person's ticks (<see cref="ReplaceChoices"/>) and where each goes
/// (<see cref="ReplaceMapping"/>), and reads and writes nothing.
/// <list type="bullet">
/// <item>A relay, input or analog input given a channel is kept; one given none, or refused, is left out.</item>
/// <item>A left-out relay leaves its group's step, and a step left without relays goes
/// (<see cref="GroupEditor.Remove"/>); the steps left are renumbered from 1. A group with fewer than
/// <see cref="RelayGroup.MinMembers"/> relays left is left out, with its schedules and input actions, and a red note.</item>
/// <item>A schedule goes with its relay or group; an input action with its input, relay or group, with a red note.</item>
/// <item>A mapping is allowed when no new channel is taken twice, each is on the new board, and no relay of a group that
/// is kept goes to a relay the new board controls by itself (<see cref="MayTake"/>). Which groups are kept is worked out
/// first, counting every relay the mapping gives a channel on the new board, the refused ones too: a refusal only takes
/// relays away, so a group left out by that count is left out by the plan, and its relays may have any channel.</item>
/// <item>What comes on at once: the kept schedules whose run is going on now, as the scheduler reconciles at a
/// reconnect (<see cref="SchedulerService.Decide"/>), with now floored to its minute as the scheduler floors it
/// (<see cref="BoardScheduler.FloorToMinute"/>); a relay the new board controls by itself is skipped, as the
/// scheduler skips it.</item>
/// </list>
/// </summary>
public sealed class BoardReplacePlan
{
    // An input as seeding makes it (PersistenceServiceCollectionExtensions): an unticked input's settings follow it.
    private static readonly Input Seeded = new();

    private BoardReplacePlan(
        IReadOnlyList<ReplaceRefusal> refusals,
        IReadOnlyList<KeptRelay> relays,
        IReadOnlyList<KeptInput> inputs,
        IReadOnlyList<KeptAnalogInput> analogInputs,
        IReadOnlyList<KeptGroup> groups,
        Left left,
        IReadOnlyList<int> keptScheduleIds,
        IReadOnlyList<int> keptInputActionIds,
        IReadOnlyList<ReplaceActionNote> actionNotes,
        IReadOnlyList<ReplaceGroupNote> groupNotes,
        IReadOnlyList<ReplaceStart> turnsOnAtOnce,
        Fresh fresh,
        string fingerprint)
    {
        Refusals = refusals;
        Relays = relays;
        Inputs = inputs;
        AnalogInputs = analogInputs;
        Groups = groups;
        LeftOutRelayIds = left.Relays;
        LeftOutInputIds = left.Inputs;
        LeftOutAnalogInputIds = left.AnalogInputs;
        DeletedGroupIds = left.Groups;
        DeletedScheduleIds = left.Schedules;
        DeletedInputActionIds = left.InputActions;
        KeptScheduleIds = keptScheduleIds;
        KeptInputActionIds = keptInputActionIds;
        ActionNotes = actionNotes;
        GroupNotes = groupNotes;
        TurnsOnAtOnce = turnsOnAtOnce;
        FreshRelayChannels = fresh.Relays;
        FreshInputChannels = fresh.Inputs;
        FreshAnalogInputChannels = fresh.AnalogInputs;
        Fingerprint = fingerprint;
        Counts = new ReplaceCounts(
            new ReplaceCount(relays.Count, left.Relays.Count),
            new ReplaceCount(inputs.Count, left.Inputs.Count),
            new ReplaceCount(analogInputs.Count, left.AnalogInputs.Count),
            new ReplaceCount(groups.Count, left.Groups.Count),
            new ReplaceCount(keptScheduleIds.Count, left.Schedules.Count),
            new ReplaceCount(keptInputActionIds.Count, left.InputActions.Count));
    }

    /// <summary>Whether the mapping may be carried out: no refusals.</summary>
    public bool IsAllowed => Refusals.Count == 0;

    /// <summary>Why the mapping is not allowed, one per old row given a channel it can't have; empty when allowed.</summary>
    public IReadOnlyList<ReplaceRefusal> Refusals { get; }

    /// <summary>The relays kept, by old channel.</summary>
    public IReadOnlyList<KeptRelay> Relays { get; }

    /// <summary>The inputs kept, by old channel.</summary>
    public IReadOnlyList<KeptInput> Inputs { get; }

    /// <summary>The analog inputs kept, by old channel.</summary>
    public IReadOnlyList<KeptAnalogInput> AnalogInputs { get; }

    /// <summary>The groups kept, with their steps pruned.</summary>
    public IReadOnlyList<KeptGroup> Groups { get; }

    /// <summary>The old relays left out: their rows go.</summary>
    public IReadOnlyList<int> LeftOutRelayIds { get; }

    /// <summary>The old inputs left out: their rows go.</summary>
    public IReadOnlyList<int> LeftOutInputIds { get; }

    /// <summary>The old analog inputs left out: their rows go.</summary>
    public IReadOnlyList<int> LeftOutAnalogInputIds { get; }

    /// <summary>The groups that go, with their steps, members and runtime.</summary>
    public IReadOnlyList<int> DeletedGroupIds { get; }

    /// <summary>The schedules kept.</summary>
    public IReadOnlyList<int> KeptScheduleIds { get; }

    /// <summary>The schedules that go.</summary>
    public IReadOnlyList<int> DeletedScheduleIds { get; }

    /// <summary>The input actions kept.</summary>
    public IReadOnlyList<int> KeptInputActionIds { get; }

    /// <summary>The input actions that go.</summary>
    public IReadOnlyList<int> DeletedInputActionIds { get; }

    /// <summary>Red notes: input actions that go with a left-out input, relay or group (only while input actions are kept).</summary>
    public IReadOnlyList<ReplaceActionNote> ActionNotes { get; }

    /// <summary>Red notes: groups left out for too few relays (only while groups are kept).</summary>
    public IReadOnlyList<ReplaceGroupNote> GroupNotes { get; }

    /// <summary>What comes on as soon as the new board answers, relays by channel and then groups.</summary>
    public IReadOnlyList<ReplaceStart> TurnsOnAtOnce { get; }

    /// <summary>The new board's relays no old relay takes: seeded as new.</summary>
    public IReadOnlyList<int> FreshRelayChannels { get; }

    /// <summary>The new board's inputs no old input takes: seeded as new.</summary>
    public IReadOnlyList<int> FreshInputChannels { get; }

    /// <summary>The new board's analog inputs no old analog input takes: seeded as new.</summary>
    public IReadOnlyList<int> FreshAnalogInputChannels { get; }

    /// <summary>The review's counts.</summary>
    public ReplaceCounts Counts { get; }

    /// <summary>
    /// What the review showed, to compare with the plan made again at "Replace the board": the ticks, the rows kept (with
    /// their new channels), the groups' steps left and what goes, by id, and the new board's counts and the relays it
    /// controls by itself. The same inputs give the same text in any order and in any process; names, settings and the
    /// time don't count.
    /// </summary>
    public string Fingerprint { get; }

    /// <summary>
    /// Whether the old relay may go to the new relay <paramref name="channel"/>, with the others where
    /// <paramref name="mapping"/> puts them: the new board has it, and it isn't a relay the new board controls by itself
    /// while the old relay is in a group that is kept. Whether the group is kept counts the old relay on
    /// <paramref name="channel"/>, as <see cref="Make"/> counts it, so step 4 offers exactly what <see cref="Make"/>
    /// allows for this relay; whether another relay takes the channel is <see cref="Make"/>'s to check. A change to another
    /// relay can change the answer (leaving a group's relay out can drop the group, and giving one back can keep it), so step
    /// 4 asks again after each change.
    /// </summary>
    public static bool MayTake(ReplaceOldBoard old, ReplaceNewBoard board, ReplaceChoices choices, ReplaceMapping mapping, int relayId, int channel)
    {
        ArgumentNullException.ThrowIfNull(old);
        ArgumentNullException.ThrowIfNull(board);
        ArgumentNullException.ThrowIfNull(choices);
        ArgumentNullException.ThrowIfNull(mapping);
        if (channel < 1 || channel > board.RelayCount)
        {
            return false;
        }

        if (!choices.Groups || !board.Unavailable.Contains(channel))
        {
            return true;
        }

        var wanted = mapping.Relays.ToDictionary(p => p.Key, p => p.Value);
        wanted[relayId] = channel;
        return !KeptGroupMembers(old, board, choices, wanted).Contains(relayId);
    }

    /// <summary>The plan for these inputs, with <paramref name="nowUtc"/> for what comes on at once.</summary>
    /// <param name="old">The old board as saved; ids are unique per kind.</param>
    /// <param name="board">The new board.</param>
    /// <param name="choices">What to keep.</param>
    /// <param name="mapping">Where each goes.</param>
    /// <param name="nowUtc">Now, in UTC; floored to its minute, as the scheduler floors it.</param>
    /// <param name="zone">The schedules' time zone.</param>
    /// <param name="location">The installation's location, for schedules that follow the sun; null without one.</param>
    public static BoardReplacePlan Make(
        ReplaceOldBoard old,
        ReplaceNewBoard board,
        ReplaceChoices choices,
        ReplaceMapping mapping,
        DateTime nowUtc,
        TimeZoneInfo zone,
        AppLocation? location = null)
    {
        ArgumentNullException.ThrowIfNull(old);
        ArgumentNullException.ThrowIfNull(board);
        ArgumentNullException.ThrowIfNull(choices);
        ArgumentNullException.ThrowIfNull(mapping);
        ArgumentNullException.ThrowIfNull(zone);
        ArgumentOutOfRangeException.ThrowIfNegative(board.RelayCount);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(board.RelayCount, ChannelMask.MaxChannels);
        ArgumentOutOfRangeException.ThrowIfNegative(board.InputCount);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(board.InputCount, ChannelMask.MaxChannels);
        ArgumentOutOfRangeException.ThrowIfNegative(board.AnalogInputCount);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(board.AnalogInputCount, ChannelMask.MaxChannels);
        if (Twice(old.Relays.Select(r => r.Id)) || Twice(old.Inputs.Select(i => i.Id)) || Twice(old.AnalogInputs.Select(a => a.Id))
            || Twice(old.Groups.Select(g => g.Id)) || Twice(old.Schedules.Select(s => s.Id)) || Twice(old.InputActions.Select(a => a.Id)))
        {
            throw new ArgumentException("The old board has a row id twice.", nameof(old));
        }

        List<ReplaceRefusal> refusals = [];

        // First the groups that are kept, then the relays: a relay of one of them is refused a relay the new board
        // controls by itself.
        var keptMembers = choices.Groups && !board.Unavailable.IsEmpty ? KeptGroupMembers(old, board, choices, mapping.Relays) : [];

        // The relays, by old channel so "taken twice" names the later one.
        var relayChannels = Place(
            old.Relays.OrderBy(r => r.Channel).ThenBy(r => r.Id).Select(r => r.Id),
            mapping.Relays,
            board.RelayCount,
            (id, channel) => !(board.Unavailable.Contains(channel) && keptMembers.Contains(id)),
            ReplaceRefusalKind.UnknownRelay,
            ReplaceRefusalKind.RelayOutOfRange,
            ReplaceRefusalKind.RelayTwice,
            ReplaceRefusalKind.UnavailableForGroup,
            refusals);
        var inputChannels = Place(
            old.Inputs.OrderBy(i => i.Channel).ThenBy(i => i.Id).Select(i => i.Id),
            mapping.Inputs,
            board.InputCount,
            null,
            ReplaceRefusalKind.UnknownInput,
            ReplaceRefusalKind.InputOutOfRange,
            ReplaceRefusalKind.InputTwice,
            ReplaceRefusalKind.InputTwice,
            refusals);
        var analogChannels = Place(
            old.AnalogInputs.OrderBy(a => a.Channel).ThenBy(a => a.Id).Select(a => a.Id),
            mapping.AnalogInputs,
            board.AnalogInputCount,
            null,
            ReplaceRefusalKind.UnknownAnalogInput,
            ReplaceRefusalKind.AnalogInputOutOfRange,
            ReplaceRefusalKind.AnalogInputTwice,
            ReplaceRefusalKind.AnalogInputTwice,
            refusals);

        var relays = old.Relays
            .Where(r => relayChannels.ContainsKey(r.Id))
            .OrderBy(r => r.Channel).ThenBy(r => r.Id)
            .Select(r => KeepRelay(r, relayChannels[r.Id], choices, board))
            .ToList();
        var inputs = old.Inputs
            .Where(i => inputChannels.ContainsKey(i.Id))
            .OrderBy(i => i.Channel).ThenBy(i => i.Id)
            .Select(i => KeepInput(i, inputChannels[i.Id], choices))
            .ToList();
        var analogInputs = old.AnalogInputs
            .Where(a => analogChannels.ContainsKey(a.Id))
            .OrderBy(a => a.Channel).ThenBy(a => a.Id)
            .Select(a => KeepAnalogInput(a, analogChannels[a.Id], choices))
            .ToList();

        var oldRelayIds = old.Relays.Select(r => r.Id).ToHashSet();
        var oldGroupIds = old.Groups.Select(g => g.Id).ToHashSet();
        var oldInputIds = old.Inputs.Select(i => i.Id).ToHashSet();

        // Only the old board's schedules count; one of another board's relay or group isn't this replace's.
        var schedules = old.Schedules
            .Where(s => (s.RelayId is { } relayId && oldRelayIds.Contains(relayId)) || (s.GroupId is { } groupId && oldGroupIds.Contains(groupId)))
            .OrderBy(s => s.Id)
            .ToList();

        // The groups, their steps pruned as the group's page prunes them.
        List<KeptGroup> groups = [];
        List<ReplaceGroupNote> groupNotes = [];
        if (choices.Groups)
        {
            foreach (var group in old.Groups.OrderBy(g => g.SortOrder).ThenBy(g => g.Id))
            {
                var kept = Prune(group, relayChannels, choices);
                if (kept is not null)
                {
                    groups.Add(kept);
                    continue;
                }

                var all = Steps(group).SelectMany(s => Members(s)).Select(m => m.RelayId).ToList();
                var leftOut = all.Where(id => !relayChannels.ContainsKey(id)).ToList();
                var lost = choices.Schedules ? schedules.Count(s => s.GroupId == group.Id) : 0;
                groupNotes.Add(new ReplaceGroupNote(group.Id, leftOut, all.Count - leftOut.Count, lost));
            }
        }

        var keptGroupIds = groups.Select(g => g.GroupId).ToHashSet();
        var keptSchedules = choices.Schedules
            ? schedules.Where(s => s.RelayId is { } relayId ? relayChannels.ContainsKey(relayId) : s.GroupId is { } groupId && keptGroupIds.Contains(groupId)).ToList()
            : [];
        var keptScheduleIds = keptSchedules.Select(s => s.Id).ToHashSet();

        // Only the actions that touch the old board count, as removal deletes them.
        List<int> keptActionIds = [];
        List<int> deletedActionIds = [];
        List<ReplaceActionNote> actionNotes = [];
        foreach (var action in old.InputActions.OrderBy(a => a.Id))
        {
            var inputGoes = oldInputIds.Contains(action.InputId) && !inputChannels.ContainsKey(action.InputId);
            var relayGoes = action.RelayId is { } relayId && oldRelayIds.Contains(relayId) && !relayChannels.ContainsKey(relayId);
            var groupGoes = action.GroupId is { } groupId && oldGroupIds.Contains(groupId) && !keptGroupIds.Contains(groupId);
            var touches = oldInputIds.Contains(action.InputId)
                || (action.RelayId is { } r && oldRelayIds.Contains(r))
                || (action.GroupId is { } g && oldGroupIds.Contains(g));
            if (!touches)
            {
                continue;
            }

            if (choices.InputActions && !inputGoes && !relayGoes && !groupGoes)
            {
                keptActionIds.Add(action.Id);
                continue;
            }

            deletedActionIds.Add(action.Id);
            if (choices.InputActions)
            {
                var cause = inputGoes ? ReplaceActionCause.Input : relayGoes ? ReplaceActionCause.Relay : ReplaceActionCause.Group;
                actionNotes.Add(new ReplaceActionNote(action.Id, action.InputId, action.RelayId, action.GroupId, cause));
            }
        }

        var left = new Left(
            [.. old.Relays.Where(r => !relayChannels.ContainsKey(r.Id)).OrderBy(r => r.Channel).ThenBy(r => r.Id).Select(r => r.Id)],
            [.. old.Inputs.Where(i => !inputChannels.ContainsKey(i.Id)).OrderBy(i => i.Channel).ThenBy(i => i.Id).Select(i => i.Id)],
            [.. old.AnalogInputs.Where(a => !analogChannels.ContainsKey(a.Id)).OrderBy(a => a.Channel).ThenBy(a => a.Id).Select(a => a.Id)],
            [.. old.Groups.Where(g => !keptGroupIds.Contains(g.Id)).Select(g => g.Id).Order()],
            [.. schedules.Where(s => !keptScheduleIds.Contains(s.Id)).Select(s => s.Id)],
            deletedActionIds);
        var fresh = new Fresh(
            Unused(board.RelayCount, relayChannels.Values),
            Unused(board.InputCount, inputChannels.Values),
            Unused(board.AnalogInputCount, analogChannels.Values));
        var turnsOn = TurnsOn(keptSchedules, relays, BoardScheduler.FloorToMinute(nowUtc), zone, location);
        var fingerprint = FingerprintOf(choices, board, relays, inputs, analogInputs, groups, [.. keptScheduleIds.Order()], keptActionIds, left);

        return new BoardReplacePlan(
            refusals, relays, inputs, analogInputs, groups, left, [.. keptScheduleIds.Order()], keptActionIds, actionNotes, groupNotes, turnsOn, fresh, fingerprint);
    }

    // The relays of the groups that are kept when every relay the mapping gives a channel on the new board keeps it,
    // refused or not. A relay refused (on a channel taken twice or one the new board controls by itself) takes none, so the
    // groups the plan keeps are among these: a relay of one left out here is never in a kept group, wherever it goes.
    private static HashSet<int> KeptGroupMembers(ReplaceOldBoard old, ReplaceNewBoard board, ReplaceChoices choices, IReadOnlyDictionary<int, int?> wanted)
    {
        var oldRelayIds = old.Relays.Select(r => r.Id).ToHashSet();
        var placed = wanted
            .Where(p => oldRelayIds.Contains(p.Key) && p.Value is { } channel && channel >= 1 && channel <= board.RelayCount)
            .ToDictionary(p => p.Key, p => p.Value!.Value);
        return [.. old.Groups
            .Where(g => Prune(g, placed, choices) is not null)
            .SelectMany(g => g.Steps.SelectMany(s => s.Members))
            .Select(m => m.RelayId)];
    }

    private static bool Twice(IEnumerable<int> ids)
    {
        var seen = new HashSet<int>();
        return !ids.All(seen.Add);
    }

    // The new channel of each old row that gets one it may have; the others are left out, and a refused one also refused.
    private static Dictionary<int, int> Place(
        IEnumerable<int> oldIds,
        IReadOnlyDictionary<int, int?> wanted,
        int count,
        Func<int, int, bool>? may,
        ReplaceRefusalKind unknown,
        ReplaceRefusalKind outOfRange,
        ReplaceRefusalKind twice,
        ReplaceRefusalKind notAllowed,
        List<ReplaceRefusal> refusals)
    {
        var ids = oldIds.ToList();
        var known = ids.ToHashSet();
        foreach (var (id, channel) in wanted.OrderBy(p => p.Key))
        {
            if (!known.Contains(id) && channel is { } given)
            {
                refusals.Add(new ReplaceRefusal(unknown, id, given));
            }
        }

        Dictionary<int, int> placed = [];
        var taken = new HashSet<int>();
        foreach (var id in ids)
        {
            if (wanted.GetValueOrDefault(id) is not { } channel)
            {
                continue;
            }

            if (channel < 1 || channel > count)
            {
                refusals.Add(new ReplaceRefusal(outOfRange, id, channel));
            }
            else if (may is not null && !may(id, channel))
            {
                // Refused before "taken": a refused row takes no channel, so the next one to want it isn't "twice".
                refusals.Add(new ReplaceRefusal(notAllowed, id, channel));
            }
            else if (!taken.Add(channel))
            {
                refusals.Add(new ReplaceRefusal(twice, id, channel));
            }
            else
            {
                placed[id] = channel;
            }
        }

        return placed;
    }

    private static KeptRelay KeepRelay(Relay relay, int channel, ReplaceChoices choices, ReplaceNewBoard board)
    {
        return new KeptRelay(
            relay.Id,
            relay.Channel,
            channel,
            choices.Names ? relay.Name : Relay.DefaultName(channel),
            !choices.Names || relay.IsActive,
            choices.Names ? relay.SortOrder : channel,
            choices.AutoOff ? relay.MaxOnMinutes : Relay.DefaultMaxOnMinutes,
            board.Unavailable.Contains(channel));
    }

    private static KeptInput KeepInput(Input input, int channel, ReplaceChoices choices)
    {
        return choices.Names
            ? new KeptInput(input.Id, input.Channel, channel, input.Name, input.IsActive, input.NotifyOnOpen, input.NotifyOnClose)
            : new KeptInput(input.Id, input.Channel, channel, Input.DefaultName(channel), Seeded.IsActive, Seeded.NotifyOnOpen, Seeded.NotifyOnClose);
    }

    private static KeptAnalogInput KeepAnalogInput(AnalogInput analog, int channel, ReplaceChoices choices)
    {
        if (!choices.Names)
        {
            return new KeptAnalogInput(analog.Id, analog.Channel, channel, AnalogInput.DefaultName(channel), true, AnalogUnits.None, "", null);
        }

        var scale = analog is { Volts1: { } volts1, Value1: { } value1, Volts2: { } volts2, Value2: { } value2 }
            ? new AnalogScalePoints(volts1, value1, volts2, value2)
            : null;
        return new KeptAnalogInput(analog.Id, analog.Channel, channel, analog.Name, analog.IsActive, analog.Unit, analog.UnitText, scale);
    }

    private static IEnumerable<RelayGroupStep> Steps(RelayGroup group)
    {
        return group.Steps.OrderBy(s => s.Position).ThenBy(s => s.Id);
    }

    private static IEnumerable<RelayGroupMember> Members(RelayGroupStep step)
    {
        return step.Members.OrderBy(m => m.Order).ThenBy(m => m.RelayId);
    }

    // The group with its left-out relays taken out, as the group's page takes them out (a step left empty goes with its
    // last relay); null when fewer than RelayGroup.MinMembers relays are left.
    private static KeptGroup? Prune(RelayGroup group, Dictionary<int, int> relayChannels, ReplaceChoices choices)
    {
        var steps = Steps(group).ToList();
        var editor = new GroupEditor([.. steps.Select(s => new GroupStepInfo(
            s.Name,
            s.StartDelaySec,
            s.RunOnSec,
            [.. Members(s).Select(m => new GroupRelayInfo(m.RelayId, relayChannels.GetValueOrDefault(m.RelayId), ""))]))]);

        // The editor's steps, as made, are the group's in order; they stay the same objects while relays are taken out.
        var stepIds = new Dictionary<EditStep, int>(ReferenceEqualityComparer.Instance);
        for (var i = 0; i < steps.Count; i++)
        {
            stepIds[editor.Steps[i]] = steps[i].Id;
        }

        foreach (var relayId in steps.SelectMany(s => s.Members).Select(m => m.RelayId).Where(id => !relayChannels.ContainsKey(id)).ToList())
        {
            editor.Remove(relayId);
        }

        if (editor.RelayCount < RelayGroup.MinMembers)
        {
            return null;
        }

        var kept = editor.Steps.Select((s, i) => new KeptStep(stepIds[s], i + 1, [.. s.Relays.Select(r => r.RelayId)])).ToList();
        var keptIds = kept.Select(s => s.StepId).ToHashSet();
        return new KeptGroup(
            group.Id,
            choices.AutoOff ? group.MaxOnMinutes : RelayGroup.DefaultMaxOnMinutes,
            kept,
            [.. steps.Where(s => !keptIds.Contains(s.Id)).Select(s => s.Id)]);
    }

    private static List<int> Unused(int count, IEnumerable<int> taken)
    {
        var used = taken.ToHashSet();
        return [.. Enumerable.Range(1, count).Where(c => !used.Contains(c))];
    }

    // As the scheduler at a reconnect: nothing on (the runs end at the replace), so a run going on now turns it on.
    private static List<ReplaceStart> TurnsOn(List<Schedule> schedules, List<KeptRelay> relays, DateTime nowUtc, TimeZoneInfo zone, AppLocation? location)
    {
        var windows = ScheduleCalendar.Windows(schedules, zone, nowUtc, nowUtc, location);
        List<ReplaceStart> starts = [];
        foreach (var relay in relays.OrderBy(r => r.Channel))
        {
            if (relay.Unavailable)
            {
                // The board controls it by itself and ignores the ON: the scheduler skips it until it is reset.
                continue;
            }

            if (Start(windows.Where(w => w.RelayId == relay.RelayId).ToList(), nowUtc) is { } start)
            {
                starts.Add(start);
            }
        }

        foreach (var groupId in schedules.Where(s => s.GroupId is not null).Select(s => s.GroupId!.Value).Distinct().Order())
        {
            if (Start(windows.Where(w => w.GroupId == groupId).ToList(), nowUtc) is { } start)
            {
                starts.Add(start);
            }
        }

        return starts;
    }

    private static ReplaceStart? Start(List<ScheduleWindow> windows, DateTime nowUtc)
    {
        if (SchedulerService.Decide(windows, isOn: false, turnedOnBySchedule: false, retry: null, nowUtc, nowUtc, reconcile: true) != true)
        {
            return null;
        }

        var running = windows.Where(w => w.Contains(nowUtc)).OrderByDescending(w => w.OffUtc).ThenBy(w => w.ScheduleId).First();
        return new ReplaceStart(running.ScheduleId, running.RelayId, running.GroupId, running.OffUtc);
    }

    private static string FingerprintOf(
        ReplaceChoices choices,
        ReplaceNewBoard board,
        List<KeptRelay> relays,
        List<KeptInput> inputs,
        List<KeptAnalogInput> analogInputs,
        List<KeptGroup> groups,
        List<int> keptScheduleIds,
        List<int> keptActionIds,
        Left left)
    {
        var text = new StringBuilder();
        void Add(string part, IEnumerable<string> items)
        {
            text.Append(part).Append(':').AppendJoin(',', items).Append(';');
        }

        static string N(int value) => value.ToString(CultureInfo.InvariantCulture);

        Add("c", [choices.Names ? "1" : "0", choices.Groups ? "1" : "0", choices.Schedules ? "1" : "0", choices.InputActions ? "1" : "0", choices.AutoOff ? "1" : "0"]);
        // The new board's counts and the relays it controls by itself: they decide the seeded new channels.
        Add("b", [N(board.RelayCount), N(board.InputCount), N(board.AnalogInputCount), board.Unavailable.Bits.ToString(CultureInfo.InvariantCulture)]);
        Add("r", relays.OrderBy(r => r.RelayId).Select(r => $"{N(r.RelayId)}>{N(r.Channel)}"));
        Add("i", inputs.OrderBy(i => i.InputId).Select(i => $"{N(i.InputId)}>{N(i.Channel)}"));
        Add("a", analogInputs.OrderBy(a => a.AnalogInputId).Select(a => $"{N(a.AnalogInputId)}>{N(a.Channel)}"));
        Add("g", groups.OrderBy(g => g.GroupId).Select(g =>
            $"{N(g.GroupId)}[{string.Join('|', g.Steps.Select(s => $"{N(s.StepId)}={string.Join('.', s.RelayIds.Select(N))}"))}]"));
        Add("s", keptScheduleIds.Select(N));
        Add("x", keptActionIds.Order().Select(N));
        Add("-r", left.Relays.Order().Select(N));
        Add("-i", left.Inputs.Order().Select(N));
        Add("-a", left.AnalogInputs.Order().Select(N));
        Add("-g", left.Groups.Order().Select(N));
        Add("-s", left.Schedules.Order().Select(N));
        Add("-x", left.InputActions.Order().Select(N));
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())));
    }

    private sealed record Left(
        IReadOnlyList<int> Relays,
        IReadOnlyList<int> Inputs,
        IReadOnlyList<int> AnalogInputs,
        IReadOnlyList<int> Groups,
        IReadOnlyList<int> Schedules,
        IReadOnlyList<int> InputActions);

    private sealed record Fresh(IReadOnlyList<int> Relays, IReadOnlyList<int> Inputs, IReadOnlyList<int> AnalogInputs);
}
