namespace KHost.Plugins.AppleMusic.Control;

public enum MusicPlayback
{
    /// <summary>Music is not running, or is running with nothing loaded.</summary>
    Stopped,
    Paused,
    Playing,
}

/// <summary>What the Music app is actually doing, read back rather than remembered. Title and
/// artist are null when nothing is loaded; <paramref name="Playlist"/> names the playlist the
/// track is playing from, when Music says.</summary>
public sealed record MusicState(MusicPlayback Playback, string? Title = null, string? Artist = null, string? Playlist = null)
{
    public static readonly MusicState Stopped = new(MusicPlayback.Stopped);
}

/// <summary>How a command sent to Music went, so the provider can tell a host what to fix.</summary>
public enum MusicCommandResult
{
    Done,

    /// <summary>Music is not running, and this command does not start it.</summary>
    NotRunning,

    /// <summary>macOS has not let KHost control Music (Privacy &amp; Security → Automation).</summary>
    NotAuthorized,

    /// <summary>The library has no playlist by the name in the settings.</summary>
    NoSuchPlaylist,

    /// <summary>Music could not be reached or refused for another reason; the log says which.</summary>
    Failed,
}
