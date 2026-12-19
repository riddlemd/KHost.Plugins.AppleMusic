namespace KHost.Plugins.AppleMusic.Control;

/// <summary>Drives the Music app on this machine. Nothing here chooses its level: the room's level
/// is set in Music, and a fade or mute only ever comes back to it.</summary>
public interface IMusicController
{
    /// <summary>What this backend cannot do, logged once at startup; null when nothing.</summary>
    string? Limitation { get; }

    /// <summary>Raised when Music moved without being asked: the host pressed pause in its window,
    /// or a track ended. Silence means "no news", never "nothing changed".</summary>
    event EventHandler? PlaybackChanged;

    /// <summary>Begins watching for <see cref="PlaybackChanged"/>.</summary>
    Task StartWatchingAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

    /// <summary>What Music is doing now, or null when this backend cannot see.</summary>
    Task<MusicState?> GetStateAsync(CancellationToken cancellationToken = default);

    /// <summary>Plays <paramref name="playlist"/> from the library, or resumes what Music has loaded
    /// when it is null, fading up over <paramref name="fade"/>. Opens Music first when allowed.</summary>
    Task<MusicCommandResult> StartAsync(string? playlist, bool shuffle, TimeSpan fade, CancellationToken cancellationToken = default);

    /// <summary>Fades down over <paramref name="fade"/>, pauses, and puts the level back.</summary>
    Task<MusicCommandResult> PauseAsync(TimeSpan fade, CancellationToken cancellationToken = default);

    /// <summary>Like <see cref="PauseAsync"/>, except that music muted by <see cref="MuteAsync"/> is
    /// paused at once and put back at the level from before the mute.</summary>
    Task<MusicCommandResult> StopAsync(TimeSpan fade, CancellationToken cancellationToken = default);

    Task<MusicCommandResult> SkipAsync(CancellationToken cancellationToken = default);

    /// <summary>Takes Music to silence over <paramref name="fade"/> and leaves it playing. False
    /// when its level could not be reached.</summary>
    Task<bool> MuteAsync(TimeSpan fade, CancellationToken cancellationToken = default);

    /// <summary>Brings back the level a <see cref="MuteAsync"/> took away. A level the host set in
    /// the meantime is kept. Throws when Music could not be reached.</summary>
    Task UnmuteAsync(TimeSpan fade, CancellationToken cancellationToken = default);
}
