namespace Contactor.Web.Features.Boards;

/// <summary>A relay that moves to the new board: its row stays, with its id, on <see cref="Channel"/>, with these settings.</summary>
/// <param name="RelayId">Its row.</param>
/// <param name="OldChannel">Its channel on the old board.</param>
/// <param name="Channel">Its channel on the new board.</param>
/// <param name="Name">Its name: kept, or the new channel's default.</param>
/// <param name="IsActive">Whether it is in use: kept, or true.</param>
/// <param name="SortOrder">Its place in the list: kept, or the new channel.</param>
/// <param name="MaxOnMinutes">"Turn off automatically after": kept, or <c>Relay.DefaultMaxOnMinutes</c>.</param>
/// <param name="Unavailable">The new board controls that relay by itself: its schedules and auto-off are skipped until it is reset.</param>
public sealed record KeptRelay(int RelayId, int OldChannel, int Channel, string Name, bool IsActive, int SortOrder, int? MaxOnMinutes, bool Unavailable);

/// <summary>An input that moves to the new board: its row stays on <see cref="Channel"/>, with these settings.</summary>
/// <param name="InputId">Its row.</param>
/// <param name="OldChannel">Its channel on the old board.</param>
/// <param name="Channel">Its channel on the new board.</param>
/// <param name="Name">Its name: kept, or the new channel's default.</param>
/// <param name="IsActive">Whether it is in use: kept, or true.</param>
/// <param name="NotifyOnOpen">Whether people are notified when it opens: kept, or false as a new input is seeded.</param>
/// <param name="NotifyOnClose">Whether people are notified when it closes: kept, or false as a new input is seeded.</param>
public sealed record KeptInput(int InputId, int OldChannel, int Channel, string Name, bool IsActive, bool NotifyOnOpen, bool NotifyOnClose);

/// <summary>An analog input that moves to the new board: its row stays on <see cref="Channel"/>, with these settings.</summary>
/// <param name="AnalogInputId">Its row.</param>
/// <param name="OldChannel">Its channel on the old board.</param>
/// <param name="Channel">Its channel on the new board.</param>
/// <param name="Name">Its name: kept, or the new channel's default.</param>
/// <param name="IsActive">Whether it is in use: kept, or true.</param>
/// <param name="Unit">Its unit: kept, or none.</param>
/// <param name="UnitText">Its own unit's text: kept, or "".</param>
/// <param name="Scale">Its scale's two points (volts, value): kept, or null for none.</param>
public sealed record KeptAnalogInput(int AnalogInputId, int OldChannel, int Channel, string Name, bool IsActive, string Unit, string UnitText, AnalogScalePoints? Scale);

/// <summary>An analog input's scale as saved: the four are all set (a scale with two equal points included), as the row holds them.</summary>
public sealed record AnalogScalePoints(decimal Volts1, decimal Value1, decimal Volts2, decimal Value2);

/// <summary>A group that moves to the new board, with what is left of its steps.</summary>
/// <param name="GroupId">Its row.</param>
/// <param name="MaxOnMinutes">Its "Turn off automatically after": kept, or <c>RelayGroup.DefaultMaxOnMinutes</c>.</param>
/// <param name="Steps">Its steps left, in start order, renumbered from 1.</param>
/// <param name="RemovedStepIds">Its steps that go, left without relays.</param>
public sealed record KeptGroup(int GroupId, int? MaxOnMinutes, IReadOnlyList<KeptStep> Steps, IReadOnlyList<int> RemovedStepIds)
{
    /// <summary>Its relays left, in start order.</summary>
    public IEnumerable<int> RelayIds => Steps.SelectMany(s => s.RelayIds);
}

/// <summary>A step of a kept group.</summary>
/// <param name="StepId">Its row.</param>
/// <param name="Position">Its new place, from 1.</param>
/// <param name="RelayIds">Its relays left, in their order in the step (their new <c>Order</c> is their place here, from 1).</param>
public sealed record KeptStep(int StepId, int Position, IReadOnlyList<int> RelayIds);

/// <summary>Why an input action goes with something that is left out.</summary>
public enum ReplaceActionCause
{
    /// <summary>Its input is left out.</summary>
    Input,

    /// <summary>The relay it switches is left out.</summary>
    Relay,

    /// <summary>The group it starts and stops is left out.</summary>
    Group,
}

/// <summary>A red note: an input action goes with an input, relay or group that is left out ("Input 1's action on Heater goes with it").</summary>
/// <param name="InputActionId">The action.</param>
/// <param name="InputId">Its input.</param>
/// <param name="RelayId">The relay it switches, or null.</param>
/// <param name="GroupId">The group it starts and stops, or null.</param>
/// <param name="Cause">What it goes with; the input first, then the relay, then the group.</param>
public sealed record ReplaceActionNote(int InputActionId, int InputId, int? RelayId, int? GroupId, ReplaceActionCause Cause);

/// <summary>
/// A red note: a group is left out because fewer than <c>RelayGroup.MinMembers</c> of its relays are left ("Heater
/// leaves the group Fan heater, which then has 1 relay: the group and its 2 schedules are left out").
/// </summary>
/// <param name="GroupId">The group.</param>
/// <param name="LeftOutRelayIds">Its relays that are left out, in start order.</param>
/// <param name="RelaysLeft">How many of its relays would be left.</param>
/// <param name="Schedules">How many of its schedules go with it (0 when schedules aren't kept anyway).</param>
public sealed record ReplaceGroupNote(int GroupId, IReadOnlyList<int> LeftOutRelayIds, int RelaysLeft, int Schedules);

/// <summary>What makes a mapping not allowed.</summary>
public enum ReplaceRefusalKind
{
    /// <summary>A relay that isn't the old board's.</summary>
    UnknownRelay,

    /// <summary>An input that isn't the old board's.</summary>
    UnknownInput,

    /// <summary>An analog input that isn't the old board's.</summary>
    UnknownAnalogInput,

    /// <summary>A relay channel the new board doesn't have.</summary>
    RelayOutOfRange,

    /// <summary>An input channel the new board doesn't have.</summary>
    InputOutOfRange,

    /// <summary>An analog input channel the new board doesn't have.</summary>
    AnalogInputOutOfRange,

    /// <summary>A new relay another old relay already takes.</summary>
    RelayTwice,

    /// <summary>A new input another old input already takes.</summary>
    InputTwice,

    /// <summary>A new analog input another old analog input already takes.</summary>
    AnalogInputTwice,

    /// <summary>A new relay the board controls by itself, for a relay of a group that is kept.</summary>
    UnavailableForGroup,
}

/// <summary>Why a mapping is not allowed: one old row and the channel it was given.</summary>
/// <param name="Kind">What is wrong.</param>
/// <param name="OldId">The old relay's, input's or analog input's row.</param>
/// <param name="Channel">The new channel it was given.</param>
public sealed record ReplaceRefusal(ReplaceRefusalKind Kind, int OldId, int Channel);

/// <summary>What will come on as soon as the new board answers: a kept schedule's run going on now (decision 3 of 2026-12-28).</summary>
/// <param name="ScheduleId">The schedule whose run it is (the one that runs longest, when runs overlap).</param>
/// <param name="RelayId">The relay it turns on, or null for a group.</param>
/// <param name="GroupId">The group it starts, or null for a relay.</param>
/// <param name="OffUtc">When that run ends.</param>
public sealed record ReplaceStart(int ScheduleId, int? RelayId, int? GroupId, DateTime OffUtc);

/// <summary>How many of a kind are kept and how many go, for the review.</summary>
public sealed record ReplaceCount(int Kept, int Deleted);

/// <summary>The review's counts.</summary>
public sealed record ReplaceCounts(
    ReplaceCount Relays,
    ReplaceCount Inputs,
    ReplaceCount AnalogInputs,
    ReplaceCount Groups,
    ReplaceCount Schedules,
    ReplaceCount InputActions);
