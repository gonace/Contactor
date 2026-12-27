namespace Contactor.Boards.Tasmota;

/// <summary>
/// The device's MQTT topics as the app read them, to tell whether a detached button's <c>ButtonTopic</c> or a detached
/// switch's <c>SwitchTopic</c> reaches the device itself (<see cref="Reaches"/>): a press then still switches the relay,
/// through the broker (<c>SendKey</c>, <c>support_tasmota.ino</c>). <c>Topic</c>, <c>ButtonTopic</c> and
/// <c>SwitchTopic</c> come from <c>Status</c>; <c>SetOption3</c>, <c>FullTopic</c> and <c>GroupTopic</c> are only read
/// while a button or switch topic is set.
/// </summary>
/// <param name="Topic">The running topic, <c>Status</c>'s <c>Topic</c> (<c>TasmotaGlobal.mqtt_topic</c>, already expanded).</param>
/// <param name="ButtonTopic">The stored button topic, <c>Status</c>'s <c>ButtonTopic</c>; <c>""</c> or <c>"0"</c> for none.</param>
/// <param name="SwitchTopic">The stored switch topic, <c>Status</c>'s <c>SwitchTopic</c>; <c>""</c> or <c>"0"</c> for none.</param>
/// <param name="Mqtt">
/// <c>SetOption3</c>, MQTT on; null when it wasn't read because no button or switch topic is set.
/// </param>
/// <param name="FullTopic"><c>FullTopic</c>, e.g. <c>%prefix%/%topic%/</c>; <c>""</c> when it wasn't read.</param>
/// <param name="GroupTopics"><c>GroupTopic1</c> to <c>GroupTopic4</c> as answered; empty when they weren't read.</param>
public sealed record TasmotaTopics(string Topic, string ButtonTopic, string SwitchTopic, bool? Mqtt, string FullTopic, IReadOnlyList<string> GroupTopics)
{
    /// <summary>The token for the device's topic in <c>FullTopic</c>: <c>MQTT_TOKEN_TOPIC</c> (<c>my_user_config.h</c>).</summary>
    public const string TopicToken = "%topic%";

    /// <summary>
    /// The end of the device's fallback topic, <c>&lt;MqttClient&gt;_fb</c> (<c>GetFallbackTopic_P</c>,
    /// <c>support_tasmota.ino</c>), which the device listens on too while <c>FullTopic</c> holds <c>%topic%</c>.
    /// </summary>
    public const string FallbackEnd = "_fb";

    /// <summary>A device whose topics weren't read: nothing reaches it.</summary>
    public static TasmotaTopics None { get; } = new("", "", "", null, "", []);

    /// <summary>Whether the button topic reaches the device itself (<see cref="Reaches"/>).</summary>
    public bool ButtonTopicReaches => Reaches(ButtonTopic);

    /// <summary>Whether the switch topic reaches the device itself (<see cref="Reaches"/>).</summary>
    public bool SwitchTopicReaches => Reaches(SwitchTopic);

    /// <summary>
    /// Whether a stored button or switch topic is set: <c>SendKey</c> sends nothing for <c>""</c> or <c>"0"</c>
    /// (<c>strlen(key_topic) != 0 &amp;&amp; strcmp(key_topic, "0")</c>).
    /// </summary>
    public static bool IsSet(string topic)
    {
        ArgumentNullException.ThrowIfNull(topic);
        return topic is not ("" or "0");
    }

    /// <summary>
    /// Whether a press sent to <paramref name="topic"/> comes back to the device itself, over rather than under, as the
    /// app can't see the broker: only while MQTT is on (<c>SetOption3</c>) and the topic is set (<see cref="IsSet"/>);
    /// then when it is the device's running topic, when <c>FullTopic</c> has no <c>%topic%</c> (every topic gives the
    /// same full topic as the device's own subscription), or, with <c>%topic%</c>, when it is a set group topic or ends in
    /// <c>_fb</c>, the fallback topic (<c>MqttConnected</c>, <c>xdrv_02_9_mqtt.ino</c>; <c>GetTopic_P</c>). A <c>%</c> in
    /// the button or switch topic itself is expanded by <c>SendKey</c> (<c>Format</c>) with the device's own MAC, which
    /// the app can't do: it counts. A group topic with a <c>%</c> counts only when it equals the topic as stored: the app
    /// doesn't guess that it expands to another device's topic. Compared as the firmware does, by <c>strcmp</c>: case
    /// counts.
    /// </summary>
    public bool Reaches(string topic)
    {
        ArgumentNullException.ThrowIfNull(topic);
        if (Mqtt != true || !IsSet(topic))
        {
            return false;
        }

        return topic == Topic
            || topic.Contains('%', StringComparison.Ordinal)
            || !FullTopic.Contains(TopicToken, StringComparison.Ordinal)
            || topic.EndsWith(FallbackEnd, StringComparison.Ordinal)
            || GroupTopics.Any(g => g.Length > 0 && g == topic);
    }

    public bool Equals(TasmotaTopics? other)
    {
        return other is not null
            && Topic == other.Topic
            && ButtonTopic == other.ButtonTopic
            && SwitchTopic == other.SwitchTopic
            && Mqtt == other.Mqtt
            && FullTopic == other.FullTopic
            && GroupTopics.SequenceEqual(other.GroupTopics);
    }

    public override int GetHashCode()
    {
        return HashCode.Combine(Topic, ButtonTopic, SwitchTopic, Mqtt, FullTopic, GroupTopics.Count);
    }
}
