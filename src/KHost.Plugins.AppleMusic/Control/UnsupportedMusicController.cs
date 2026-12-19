namespace KHost.Plugins.AppleMusic.Control;

/// <summary>Off a Mac: there is no Music app to script. Every command fails and nothing is read,
/// and the provider tells a host who picks it that it is Mac only.</summary>
internal sealed class UnsupportedMusicController : IMusicController
{
    public string? Limitation => "Apple Music break music works only on a Mac.";

    public event EventHandler? PlaybackChanged { add { } remove { } }

    public Task<MusicState?> GetStateAsync(CancellationToken cancellationToken = default)
        => Task.FromResult<MusicState?>(null);

    public Task<MusicCommandResult> StartAsync(string? playlist, bool shuffle, TimeSpan fade, CancellationToken cancellationToken = default)
        => Task.FromResult(MusicCommandResult.Failed);

    public Task<MusicCommandResult> PauseAsync(TimeSpan fade, CancellationToken cancellationToken = default)
        => Task.FromResult(MusicCommandResult.Failed);

    public Task<MusicCommandResult> StopAsync(TimeSpan fade, CancellationToken cancellationToken = default)
        => Task.FromResult(MusicCommandResult.Failed);

    public Task<MusicCommandResult> SkipAsync(CancellationToken cancellationToken = default)
        => Task.FromResult(MusicCommandResult.Failed);

    public Task<bool> MuteAsync(TimeSpan fade, CancellationToken cancellationToken = default)
        => Task.FromResult(false);

    public Task UnmuteAsync(TimeSpan fade, CancellationToken cancellationToken = default)
        => Task.CompletedTask;
}
