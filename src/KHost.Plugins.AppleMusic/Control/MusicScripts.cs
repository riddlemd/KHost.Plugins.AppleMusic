using System.Globalization;
using System.Text;

namespace KHost.Plugins.AppleMusic.Control;

/// <summary>The AppleScript each command sends to the Music app. Split out from the backend so the
/// script a setting produces can be asserted without Music, or a Mac, being involved.</summary>
/// <remarks>Every script is guarded: naming an application inside a <c>tell</c> launches it, so an
/// unguarded pause would open Music in order to pause it. Each prints one line the controller
/// reads: <see cref="NotRunning"/>, <see cref="NoPlaylist"/>, or <c>ok</c> plus any values,
/// tab separated (AppleScript joins lists with commas, which a track title may contain).</remarks>
public static class MusicScripts
{
    public const string NotRunning = "notrunning";
    public const string NoPlaylist = "noplaylist";

    /// <summary>The pause between level writes in a fade. AppleScript's <c>delay</c> overshoots by
    /// 50 to 100 ms whatever it is asked for, so a fade counted in fixed steps ran two to three
    /// times its length; the ramp is timed by the clock instead, and this only sets how often it
    /// writes.</summary>
    internal const string FadeTick = "0.02";

    /// <summary>ProcessRunner cuts every run off at ten seconds, and a fade killed part way would
    /// leave the room at whatever level it had reached.</summary>
    internal static readonly TimeSpan LongestFade = TimeSpan.FromSeconds(8);

    /// <summary>Waits after a pause before the level goes back up, so the last of the buffer is not
    /// heard as a burst at full level.</summary>
    internal const string QuietDelay = "0.3";

    /// <summary>Plays <paramref name="playlist"/> from the library, or resumes what is loaded when
    /// it is null, fading up from silence over <paramref name="fade"/>.</summary>
    /// <param name="owedLevel">A level an earlier fade never gave back (KHost closed part way).
    /// Used only when Music reads 0, which is what that fade left it at.</param>
    /// <returns>Prints <c>ok</c>, tab, the level it finished at.</returns>
    public static string Play(string? playlist, bool shuffle, TimeSpan fade, int? owedLevel = null)
    {
        var body = new StringBuilder();

        if (playlist is not null)
            body.AppendLine($"if not (exists playlist {Quote(playlist)}) then return \"{NoPlaylist}\"");

        body.AppendLine("set targetLevel to sound volume");

        if (owedLevel is > 0 and <= 100)
            body.AppendLine($"if targetLevel < 1 then set targetLevel to {owedLevel}");

        var fades = Clamp(fade) > TimeSpan.Zero;

        if (fades)
            body.AppendLine("set sound volume to 0");

        // Shuffle is only ever switched on: a host who turned it off here may still want it on in
        // Music itself, so leaving it alone is the safer reading of "off".
        if (shuffle && playlist is not null)
            body.AppendLine("set shuffle enabled to true");

        body.AppendLine(playlist is null ? "play" : $"play playlist {Quote(playlist)}");

        if (fades)
            body.Append(Ramp("0", "targetLevel", fade));

        body.Append(Settle("targetLevel"));
        body.AppendLine("return \"ok\" & tab & (targetLevel as text)");

        return Guarded(body.ToString());
    }

    /// <summary>Pauses, fading from <paramref name="level"/> to silence first when there is a fade,
    /// and puts the level back once Music is quiet. Pause rather than stop: Music's stop rewinds the
    /// track, and the host brings music back on the track it left.</summary>
    /// <param name="level">Music's level now, which the pause leaves it at. Null pauses with no fade
    /// and touches no level.</param>
    public static string Pause(int? level, TimeSpan fade)
    {
        if (level is null)
            return Guarded("pause");

        var body = new StringBuilder();

        if (Clamp(fade) > TimeSpan.Zero)
            body.Append(Ramp(level.Value.ToString(CultureInfo.InvariantCulture), "0", fade));

        body.AppendLine("pause");
        body.AppendLine($"delay {QuietDelay}");
        body.Append(Settle(level.Value.ToString(CultureInfo.InvariantCulture)));

        return Guarded(body.ToString());
    }

    /// <summary>Moves Music's own level from wherever it is to <paramref name="target"/> over
    /// <paramref name="fade"/>, leaving it playing.</summary>
    /// <param name="onlyFromSilence">Set for an unmute: a level other than 0 was set by the host
    /// while the music was silent, and is kept rather than overwritten.</param>
    /// <returns>Prints <c>ok</c>, tab, the level it started from, tab, the level it landed on.</returns>
    public static string Fade(int target, TimeSpan fade, bool onlyFromSilence = false)
    {
        target = Math.Clamp(target, 0, 100);

        var body = new StringBuilder();
        body.AppendLine("set startLevel to sound volume");

        if (onlyFromSilence)
            body.AppendLine("if startLevel > 0 then return \"ok\" & tab & (startLevel as text) & tab & (startLevel as text)");

        if (Clamp(fade) > TimeSpan.Zero)
            body.Append(Ramp("startLevel", target.ToString(CultureInfo.InvariantCulture), fade));

        body.Append(Settle(target.ToString(CultureInfo.InvariantCulture)));
        body.AppendLine("return \"ok\" & tab & (startLevel as text) & tab & ((sound volume) as text)");

        return Guarded(body.ToString());
    }

    /// <summary>Music's own level, 0 to 100.</summary>
    public static string Level() => Guarded("return \"ok\" & tab & ((sound volume) as text)");

    /// <summary>The next track, playing even from a pause: Music's <c>next track</c> keeps a paused
    /// player paused, and the host expects a skip to play.</summary>
    public static string Skip() => Guarded(
        """
        next track
        if player state is not playing then play
        """);

    /// <summary>The transport and track, tab separated.</summary>
    /// <remarks>Each track read is in its own <c>try</c>: with nothing loaded they fail with -1728,
    /// which would otherwise lose the transport along with them. A radio station has no track
    /// artist worth showing, so its stream title stands in for the title.</remarks>
    public static string State() => Guarded(
        """
        set stateLine to (player state as text)
        try
        	set stateLine to stateLine & tab & (name of current track) & tab & (artist of current track)
        on error
        	try
        		set stateLine to stateLine & tab & (current stream title) & tab
        	on error
        		set stateLine to stateLine & tab & tab
        	end try
        end try
        try
        	set stateLine to stateLine & tab & (name of current playlist)
        on error
        	set stateLine to stateLine & tab
        end try
        return "ok" & tab & stateLine
        """);

    /// <summary>Reads what <see cref="State"/> printed, or null when Music was not running.</summary>
    public static MusicState? ParseState(string standardOutput)
    {
        if (Values(standardOutput) is not { Length: > 0 } parts)
            return null;

        var playback = parts[0].Trim().ToLowerInvariant() switch
        {
            "playing" or "fast forwarding" or "rewinding" => MusicPlayback.Playing,
            "paused" => MusicPlayback.Paused,
            _ => MusicPlayback.Stopped,
        };

        return new MusicState(
            playback,
            parts.Length > 1 ? NullIfEmpty(parts[1]) : null,
            parts.Length > 2 ? NullIfEmpty(parts[2]) : null,
            parts.Length > 3 ? NullIfEmpty(parts[3]) : null);
    }

    /// <summary>The whole numbers after <c>ok</c>, or null when the output is not that.</summary>
    public static int[]? ParseNumbers(string standardOutput)
    {
        if (Values(standardOutput) is not { Length: > 0 } parts)
            return null;

        var numbers = new int[parts.Length];

        for (var i = 0; i < parts.Length; i++)
        {
            if (!int.TryParse(parts[i].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out numbers[i]))
                return null;
        }

        return numbers;
    }

    /// <summary>What followed <c>ok</c>, or null for any other answer.</summary>
    private static string[]? Values(string standardOutput)
    {
        var line = standardOutput.TrimEnd('\r', '\n');

        if (!line.StartsWith("ok\t", StringComparison.Ordinal))
            return null;

        return line[3..].Split('\t');
    }

    private static string? NullIfEmpty(string value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    /// <summary>An AppleScript string literal: backslash and quote escaped, so a playlist name can
    /// never end the string early and run as script.</summary>
    internal static string Quote(string value)
    {
        var escaped = value
            .Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("\"", "\\\"", StringComparison.Ordinal)
            .Replace("\r", " ", StringComparison.Ordinal)
            .Replace("\n", " ", StringComparison.Ordinal);

        return $"\"{escaped}\"";
    }

    private static TimeSpan Clamp(TimeSpan fade)
        => fade <= TimeSpan.Zero ? TimeSpan.Zero : fade > LongestFade ? LongestFade : fade;

    /// <summary>Moves from <paramref name="from"/> to <paramref name="to"/> (AppleScript
    /// expressions) over <paramref name="fade"/> by the clock: each write sets the level for the
    /// time actually gone, so the fade ends on time however long each delay really took. Stops
    /// short of the end level; the caller writes the exact one itself.</summary>
    /// <remarks>The clock is NSDate through AppleScriptObjC (<see cref="Clock"/>), the only
    /// sub-second clock AppleScript has; <c>current date</c> counts whole seconds.</remarks>
    private static string Ramp(string from, string to, TimeSpan fade)
    {
        var seconds = Clamp(fade).TotalSeconds.ToString("0.###", CultureInfo.InvariantCulture);

        return $"""
            set rampFrom to {from}
            set rampTo to {to}
            set rampStart to {Clock}
            repeat
            	set rampGone to ({Clock}) - rampStart
            	if rampGone >= {seconds} then exit repeat
            	set sound volume to (rampFrom + (rampTo - rampFrom) * rampGone / {seconds}) as integer
            	delay {FadeTick}
            end repeat

            """;
    }

    /// <summary>Writes the level a command ends on until Music reads it back. Music drops a volume
    /// write that lands right behind another (seen live: a fade to 40 ending on 39, its last ramp
    /// step), so the end level is written after a pause and checked. Gives up after a second rather
    /// than hold the console; the level is then a step off, never silent.</summary>
    private static string Settle(string level) => $"""
        repeat 10 times
        	delay {SettleDelay}
        	set sound volume to {level}
        	delay {SettleDelay}
        	if (sound volume) = {level} then exit repeat
        end repeat

        """;

    /// <summary>A write 50 ms behind another took in every live try; none at 0 ms did.</summary>
    internal const string SettleDelay = "0.05";

    private const string Clock = "(current application's NSDate's timeIntervalSinceReferenceDate()) as real";

    /// <summary>Lets <see cref="Clock"/> reach Foundation. Must come before anything else in the
    /// script, and keeps the standard additions (<c>delay</c>) that a <c>use</c> line otherwise
    /// switches off.</summary>
    private const string Header = "use framework \"Foundation\"\nuse scripting additions\n";

    private static string Guarded(string body)
    {
        var indented = string.Join(
            "\n",
            body.TrimEnd().Split('\n').Select(line => "\t\t" + line.TrimEnd('\r')));

        // Only a fade needs the clock, and loading Foundation costs every run about 0.2 s, which the
        // state reads made every few seconds should not pay.
        var header = body.Contains("NSDate", StringComparison.Ordinal) ? Header : string.Empty;

        return header + $"""
            if application "Music" is running then
            	tell application "Music"
            {indented}
            	end tell
            	return "ok"
            else
            	return "{NotRunning}"
            end if
            """;
    }
}
