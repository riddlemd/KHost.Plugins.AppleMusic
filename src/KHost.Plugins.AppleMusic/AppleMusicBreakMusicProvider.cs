using KHost.Abstractions.Exceptions;
using KHost.Abstractions.Messaging;
using KHost.Abstractions.Messaging.Messages;
using KHost.Abstractions.Models;
using KHost.Abstractions.Services;
using KHost.Plugins.AppleMusic.Control;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace KHost.Plugins.AppleMusic;

/// <summary>Break music out of the Music app on this Mac. The host carries none of this audio, so
/// nothing here routes it to a screen or Cast. Music's own level is only ever faded away from and
/// back to wherever the host set it; the Mac's system volume is never touched.</summary>
public sealed class AppleMusicBreakMusicProvider : IBreakMusicProvider, IDisposable
{
    /// <summary>A track that cannot play (not downloaded, region locked, no network) may report
    /// Playing for a moment and then stop, so the first read is taken past that.</summary>
    internal static readonly TimeSpan PlayConfirmSettle = TimeSpan.FromMilliseconds(1000);
    internal static readonly TimeSpan PlayConfirmInterval = TimeSpan.FromMilliseconds(250);
    internal static readonly TimeSpan PlayConfirmLimit = TimeSpan.FromSeconds(5);

    internal static readonly TimeSpan SkipSettleInterval = TimeSpan.FromMilliseconds(150);
    internal const int SkipSettleAttempts = 10;

    /// <summary>Long enough for a stop and the level put back behind it.</summary>
    private static readonly TimeSpan DisposeStopLimit = TimeSpan.FromSeconds(5);

    private readonly ILogger<AppleMusicBreakMusicProvider> _logger;
    private readonly IMusicController _controller;
    private readonly IOptionsMonitor<AppleMusicSettings> _settings;
    private readonly IBreakMusicSettings? _breakMusic;
    private readonly IMessageBroker? _broker;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;

    /// <summary>A mute landed and neither an unmute nor a stop has followed.</summary>
    private volatile bool _muted;

    public AppleMusicBreakMusicProvider(
        ILogger<AppleMusicBreakMusicProvider> logger, IOptionsMonitor<AppleMusicSettings> settings,
        IMessageBroker broker, IBreakMusicSettings breakMusic)
        : this(logger, settings, controller: null, broker, breakMusic)
    {
    }

    /// <param name="controller">A stand-in for the Music backend; null picks the one for this OS.</param>
    internal AppleMusicBreakMusicProvider(
        ILogger<AppleMusicBreakMusicProvider> logger,
        IOptionsMonitor<AppleMusicSettings> settings,
        IMusicController? controller,
        IMessageBroker? broker = null,
        IBreakMusicSettings? breakMusic = null,
        Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        _logger = logger;
        _settings = settings;
        _broker = broker;
        _breakMusic = breakMusic;
        _delay = delay ?? Task.Delay;
        _controller = controller ?? ForCurrentPlatform(logger, () => Settings.LaunchIfNotRunning);

        // Logged, not a host warning: the host flashes those, and this is nothing a host can act on
        // while another provider is selected.
        if (_controller.Limitation is { } limitation)
            _logger.LogInformation("Apple Music break music: {Limitation}", limitation);

        // Relayed onto the broker, which is how a provider reports moving on its own; the host
        // re-reads on it, so this carries no payload of its own.
        _controller.PlaybackChanged += (_, _) => _broker?.Announce(new BreakMusicTrackChanged(SourceName));

        // Fire and forget: the console must not wait on another app.
        _ = _controller.StartWatchingAsync();
    }

    private static IMusicController ForCurrentPlatform(ILogger logger, Func<bool> launchIfNotRunning)
        => OperatingSystem.IsMacOS()
            ? new MacOsMusicController(logger, launchIfNotRunning)
            : new UnsupportedMusicController();

    /// <summary>Read on each use: a save lands in CurrentValue without a restart.</summary>
    private AppleMusicSettings Settings => _settings.CurrentValue;

    /// <summary>The venue's fade, read live; this provider honours it rather than the per-call hint.</summary>
    private TimeSpan Fade => _breakMusic?.FadeDuration ?? TimeSpan.Zero;

    private string? Playlist => string.IsNullOrWhiteSpace(Settings.PlaylistName) ? null : Settings.PlaylistName.Trim();

    public string DisplayName => "Apple Music";

    public string SourceName => nameof(AppleMusicBreakMusicProvider);

    /// <summary>Refreshed by the transport calls and reads rather than polled for its own sake.</summary>
    public BreakMusicTrack? CurrentTrack { get; private set; }

    public async Task<BreakMusicPlayback?> ReadPlaybackAsync(CancellationToken cancellationToken = default)
    {
        var state = await _controller.GetStateAsync(cancellationToken);

        if (state is null)
            return null;

        CurrentTrack = ToTrack(state) ?? CurrentTrack;

        return state.Playback switch
        {
            MusicPlayback.Playing => BreakMusicPlayback.Playing,
            MusicPlayback.Paused => BreakMusicPlayback.Paused,
            _ => BreakMusicPlayback.Stopped,
        };
    }

    public async Task<bool> StartAsync(CancellationToken cancellationToken = default)
    {
        // A host who put Music on themselves while waiting for a first singer is already doing what
        // was wanted, and the console should say so.
        var before = await _controller.GetStateAsync(cancellationToken);

        if (before?.Playback == MusicPlayback.Playing)
        {
            _logger.LogInformation("Music was already playing; leaving it as the host set it");
            CurrentTrack = ToTrack(before);
            return true;
        }

        var playlist = ResumesWhereItWas(before) ? null : Playlist;

        var result = await _controller.StartAsync(playlist, Settings.Shuffle, Fade, cancellationToken);

        ThrowIfRefused(result);

        await ConfirmPlayingAsync(cancellationToken);

        _logger.LogInformation("Break music playing from Music");
        return true;
    }

    /// <summary>A paused track is resumed rather than its playlist restarted, so the bed comes back
    /// on the track a song interrupted, but only when it is from the chosen playlist: something the
    /// host played in Music by hand gives way to the playlist they picked here.</summary>
    internal bool ResumesWhereItWas(MusicState? state)
    {
        if (state is not { Playback: MusicPlayback.Paused, Title: not null })
            return false;

        return Playlist is not { } chosen
            || string.Equals(state.Playlist?.Trim(), chosen, StringComparison.OrdinalIgnoreCase);
    }

    public async Task PauseAsync(CancellationToken cancellationToken = default)
        => LogIfRefused(await _controller.PauseAsync(Fade, cancellationToken), "pause");

    /// <summary>Starts the playlist instead when nothing is loaded: a freshly opened Music reports
    /// itself paused or stopped with no track, and a bare play then plays nothing.</summary>
    public async Task ResumeAsync(CancellationToken cancellationToken = default)
    {
        var state = await _controller.GetStateAsync(cancellationToken);

        var playlist = state is not null && string.IsNullOrWhiteSpace(state.Title) ? Playlist : null;

        ThrowIfRefused(await _controller.StartAsync(playlist, Settings.Shuffle, Fade, cancellationToken));

        await ConfirmPlayingAsync(cancellationToken);
    }

    /// <summary><paramref name="fadeDuration"/> is ignored: the fade is the venue's, read live, and
    /// the level is put back once paused so Music is never left turned down.</summary>
    public async Task StopAsync(TimeSpan? fadeDuration = null, CancellationToken cancellationToken = default)
    {
        LogIfRefused(await _controller.StopAsync(Fade, cancellationToken), "stop");
        _muted = false;
    }

    /// <summary>Reads the track back afterwards rather than trusting the console's last render.</summary>
    public async Task SkipAsync(CancellationToken cancellationToken = default)
    {
        var before = (await _controller.GetStateAsync(cancellationToken))?.Title;

        var result = await _controller.SkipAsync(cancellationToken);

        if (result == MusicCommandResult.NotRunning)
        {
            // Nothing to skip in a closed Music: start it instead, which is what the host wanted.
            await StartAsync(cancellationToken);
            return;
        }

        ThrowIfRefused(result);

        CurrentTrack = ToTrack(await ReadSettledStateAsync(before, cancellationToken)) ?? CurrentTrack;
    }

    private async Task<MusicState?> ReadSettledStateAsync(string? previousTitle, CancellationToken cancellationToken)
    {
        MusicState? state = null;

        for (var attempt = 0; attempt < SkipSettleAttempts; attempt++)
        {
            await _delay(SkipSettleInterval, cancellationToken);

            state = await _controller.GetStateAsync(cancellationToken);

            if (state?.Title is not { Length: > 0 } title || title != previousTitle)
                return state;
        }

        return state;
    }

    public async Task<bool> MuteAsync(TimeSpan fadeDuration, CancellationToken cancellationToken = default)
    {
        var muted = await _controller.MuteAsync(fadeDuration, cancellationToken);

        _muted = muted;

        _logger.LogInformation(muted
            ? "Break music muted in Music; it keeps playing, silent"
            : "Music could not be muted, so the host stops it instead");

        return muted;
    }

    public async Task UnmuteAsync(TimeSpan fadeDuration, CancellationToken cancellationToken = default)
    {
        await _controller.UnmuteAsync(fadeDuration, cancellationToken);
        _muted = false;
    }

    /// <summary>Deliberately nothing: Music's level belongs to whoever set it there.</summary>
    public Task SetVolumeAsync(float volume, CancellationToken cancellationToken = default)
        => Task.CompletedTask;

    internal static BreakMusicTrack? ToTrack(MusicState? state)
        => string.IsNullOrWhiteSpace(state?.Title)
            ? null
            : new BreakMusicTrack { Title = state.Title, Artist = state.Artist ?? string.Empty };

    /// <summary>Music accepts play and then stops when it cannot play the track; without this the
    /// console shows Playing over silence.</summary>
    private async Task ConfirmPlayingAsync(CancellationToken cancellationToken)
    {
        await _delay(PlayConfirmSettle, cancellationToken);

        MusicState? state;

        for (var waited = PlayConfirmSettle; ; waited += PlayConfirmInterval)
        {
            state = await _controller.GetStateAsync(cancellationToken);

            if (state is null || state.Playback == MusicPlayback.Playing || waited >= PlayConfirmLimit)
                break;

            await _delay(PlayConfirmInterval, cancellationToken);
        }

        CurrentTrack = ToTrack(state) ?? CurrentTrack;

        // Unreadable is not refused: a backend that cannot see has nothing to confirm with.
        if (state is null || state.Playback == MusicPlayback.Playing)
            return;

        _logger.LogWarning("Music was asked to play {Title} but is {Playback}", state.Title, state.Playback);

        if (string.IsNullOrWhiteSpace(state.Title) && Playlist is null)
        {
            throw new KHostException(
                "Music has nothing to play.",
                "Set a playlist in the Apple Music plugin's settings, or play something in Music once.",
                "KH-APPLEMUSIC-NOTHING-LOADED");
        }

        throw new KHostException(
            "Music was asked to play but didn't start.",
            "Press play in Music itself. If it can't play the track (not downloaded, no internet), "
            + "the fault is in Music, not KHost.",
            "KH-APPLEMUSIC-NOT-PLAYING");
    }

    private void ThrowIfRefused(MusicCommandResult result)
    {
        switch (result)
        {
            case MusicCommandResult.Done:
                return;

            case MusicCommandResult.NotAuthorized:
                throw new KHostException(
                    "KHost isn't allowed to control Music.",
                    "Turn on Music for KHost under System Settings → Privacy & Security → Automation, then try again.",
                    "KH-APPLEMUSIC-NOT-ALLOWED");

            case MusicCommandResult.NoSuchPlaylist:
                throw new KHostException(
                    $"Music has no playlist called '{Playlist}'.",
                    "Check the playlist name in the Apple Music plugin's settings, or leave it blank to "
                    + "resume whatever Music has loaded.",
                    "KH-APPLEMUSIC-NO-PLAYLIST");

            case MusicCommandResult.NotRunning:
                throw new KHostException(
                    "Music isn't open.",
                    "Open Music, or turn on \"Open Music if it is not already running\" in the plugin's settings.",
                    "KH-APPLEMUSIC-NOT-RUNNING");

            default:
                if (_controller.Limitation is { } limitation)
                    throw new KHostException(limitation, "Pick another break music source on this machine.", "KH-APPLEMUSIC-MAC-ONLY");

                throw new KHostException(
                    "Music couldn't be started.",
                    "Check that Music opens on this Mac, then try again.",
                    "KH-APPLEMUSIC-START-FAILED");
        }
    }

    private void LogIfRefused(MusicCommandResult result, string command)
    {
        if (result is not (MusicCommandResult.Done or MusicCommandResult.NotRunning))
            _logger.LogWarning("Music did not {Command}: {Result}", command, result);
    }

    /// <summary>The host stops muted music when it closes. If it never did, Music is paused and its
    /// level put back here, so it is not left turned down to nothing.</summary>
    public void Dispose()
    {
        if (_muted)
        {
            try
            {
                if (!Task.Run(() => StopAsync()).Wait(DisposeStopLimit))
                    _logger.LogWarning("Music did not stop within {Limit} while muted; its level may still be down", DisposeStopLimit);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not put Music's level back while muted; it may still be down");
            }
        }

        (_controller as IDisposable)?.Dispose();
    }
}
