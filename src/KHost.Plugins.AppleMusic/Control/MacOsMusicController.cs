using Microsoft.Extensions.Logging;
using System.Runtime.Versioning;

namespace KHost.Plugins.AppleMusic.Control;

/// <summary>Drives Music.app through its AppleScript dictionary, which has discrete play, pause and
/// next commands and its own 0 to 100 <c>sound volume</c> to fade, so the system volume is never
/// touched.</summary>
public sealed class MacOsMusicController : IMusicController, IDisposable
{
    /// <summary>osascript's code for an Apple event the user has not granted Automation access to.</summary>
    private const string NotAuthorizedCode = "-1743";

    /// <summary>Music accepts Apple events some way into launching, and the first command after a
    /// cold start is otherwise dropped. Only paid when Music was not already running.</summary>
    internal static readonly TimeSpan LaunchSettle = TimeSpan.FromSeconds(3);

    /// <summary>Each ask is an osascript process, so this is a compromise: a track turning over is
    /// noticed within a few seconds, without a process every second all shift.</summary>
    internal static readonly TimeSpan WatchInterval = TimeSpan.FromSeconds(3);

    /// <summary>Nothing is loaded, so a change can only come from someone reaching for Music's own
    /// window. Worth noticing, not worth the same cadence.</summary>
    internal static readonly TimeSpan IdleWatchInterval = TimeSpan.FromSeconds(10);

    private readonly ILogger _logger;
    private readonly Func<bool> _launchIfNotRunning;
    private readonly Func<string, IEnumerable<string>, CancellationToken, Task<ProcessResult>> _run;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private readonly IPendingLevel _pending;
    private readonly CancellationTokenSource _watchStopping = new();
    private Task? _watch;
    private string? _lastSeen;

    /// <summary>The level from before a mute that has not been undone yet.</summary>
    private int? _mutedFrom;

    [SupportedOSPlatform("macos")]
    public MacOsMusicController(ILogger logger, Func<bool> launchIfNotRunning)
        : this(logger, launchIfNotRunning,
            (file, arguments, token) => ProcessRunner.RunAsync(file, arguments, token),
            Task.Delay,
            (IPendingLevel?)PendingLevelFile.ForThisUser() ?? new NoPendingLevel())
    {
    }

    /// <summary>The seams the tests drive: without them a test spawns osascript or waits out a
    /// real interval.</summary>
    internal MacOsMusicController(
        ILogger logger,
        Func<bool> launchIfNotRunning,
        Func<string, IEnumerable<string>, CancellationToken, Task<ProcessResult>> run,
        Func<TimeSpan, CancellationToken, Task> delay,
        IPendingLevel pending)
    {
        _logger = logger;
        _launchIfNotRunning = launchIfNotRunning;
        _run = run;
        _delay = delay;
        _pending = pending;
    }

    public string? Limitation => null;

    public event EventHandler? PlaybackChanged;

    /// <summary>Polls, since macOS offers this process nothing to subscribe to without
    /// Objective-C interop this plugin does not have.</summary>
    public Task StartWatchingAsync(CancellationToken cancellationToken = default)
    {
        _watch ??= Task.Run(() => WatchAsync(_watchStopping.Token), CancellationToken.None);

        return Task.CompletedTask;
    }

    internal async Task WatchAsync(CancellationToken cancellationToken)
    {
        // The first read is the baseline, not news: the provider has already asked by now.
        _lastSeen = await SignatureAsync(cancellationToken);

        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await _delay(_lastSeen is null or "stopped" ? IdleWatchInterval : WatchInterval, cancellationToken);

                var seen = await SignatureAsync(cancellationToken);

                if (seen == _lastSeen)
                    continue;

                _lastSeen = seen;
                PlaybackChanged?.Invoke(this, EventArgs.Empty);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                // Music quitting, or Automation access withdrawn mid-shift. The host still asks
                // before every decision; only the live display is lost, so this keeps trying.
                _logger.LogDebug(ex, "Could not read Music while watching it");
            }
        }
    }

    /// <summary>Transport plus track: the track alone misses a pause, the case this watch is for.</summary>
    private async Task<string?> SignatureAsync(CancellationToken cancellationToken)
    {
        if (await GetStateAsync(cancellationToken) is not { } state)
            return null;

        return state.Playback == MusicPlayback.Stopped
            ? "stopped"
            : $"{state.Playback}\u0000{state.Title}\u0000{state.Artist}";
    }

    /// <summary>Stopped, not null, when Music is not running: the guard declining to start it is a
    /// definite answer, unlike osascript failing to run at all.</summary>
    public async Task<MusicState?> GetStateAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var result = await _run("osascript", ["-e", MusicScripts.State()], cancellationToken);

            if (!result.Succeeded)
                return null;

            if (IsNotRunning(result.StandardOutput))
                return MusicState.Stopped;

            return MusicScripts.ParseState(result.StandardOutput);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _logger.LogDebug(ex, "Could not read Music's state");
            return null;
        }
    }

    public async Task<MusicCommandResult> StartAsync(
        string? playlist, bool shuffle, TimeSpan fade, CancellationToken cancellationToken = default)
    {
        var owed = ReadPending();
        var script = MusicScripts.Play(playlist, shuffle, fade, owed);

        var (result, output) = await RunAsync(script, cancellationToken);

        if (result == MusicCommandResult.NotRunning)
        {
            if (!_launchIfNotRunning())
            {
                _logger.LogInformation("Music is not running and this plugin is set not to open it");
                return result;
            }

            if (!await LaunchAsync(cancellationToken))
                return MusicCommandResult.Failed;

            (result, output) = await RunAsync(script, cancellationToken);
        }

        // Music is back at a level of the host's, so nothing is owed any more.
        if (result == MusicCommandResult.Done && owed is not null && MusicScripts.ParseNumbers(output) is [> 0])
            WritePending(null);

        return result;
    }

    public async Task<MusicCommandResult> PauseAsync(TimeSpan fade, CancellationToken cancellationToken = default)
    {
        if (fade <= TimeSpan.Zero)
            return (await RunAsync(MusicScripts.Pause(level: null, fade), cancellationToken)).Result;

        var level = await ReadLevelAsync(cancellationToken);

        // Nothing to fade from: Music is silent or out of reach, so a plain pause is all there is.
        if (level is not > 0)
            return (await RunAsync(MusicScripts.Pause(level: null, fade), cancellationToken)).Result;

        // Saved first: closing KHost mid-fade would otherwise leave Music down with nothing owed.
        WritePending(level);

        var (result, _) = await RunAsync(MusicScripts.Pause(level, fade), cancellationToken);

        if (result == MusicCommandResult.Done)
            WritePending(null);

        return result;
    }

    public async Task<MusicCommandResult> StopAsync(TimeSpan fade, CancellationToken cancellationToken = default)
    {
        if (_mutedFrom is not { } level)
            return await PauseAsync(fade, cancellationToken);

        // Already silent: nothing to fade, only the level to give back once paused.
        var (result, _) = await RunAsync(MusicScripts.Pause(level, TimeSpan.Zero), cancellationToken);

        if (result is MusicCommandResult.Done or MusicCommandResult.NotRunning)
        {
            _mutedFrom = null;
            WritePending(null);
        }

        return result;
    }

    public async Task<MusicCommandResult> SkipAsync(CancellationToken cancellationToken = default)
        => (await RunAsync(MusicScripts.Skip(), cancellationToken)).Result;

    public async Task<bool> MuteAsync(TimeSpan fade, CancellationToken cancellationToken = default)
    {
        var level = await ReadLevelAsync(cancellationToken);

        if (level is null)
            return false;

        if (level > 0)
            WritePending(level);

        var (result, _) = await RunAsync(MusicScripts.Fade(0, fade), cancellationToken);

        if (result != MusicCommandResult.Done)
        {
            WritePending(null);
            return false;
        }

        // A level of 0 before the mute is the host's own silence, and comes back as 0.
        _mutedFrom = level;

        return true;
    }

    public async Task UnmuteAsync(TimeSpan fade, CancellationToken cancellationToken = default)
    {
        if (_mutedFrom is not { } level)
            return;

        var (result, output) = await RunAsync(MusicScripts.Fade(level, fade, onlyFromSilence: true), cancellationToken);

        if (result != MusicCommandResult.Done)
            throw new InvalidOperationException($"Music could not be brought back up ({result}).");

        if (MusicScripts.ParseNumbers(output) is [var start, _] && start > 0)
            _logger.LogInformation("Music was set to {Level} while silent; keeping that rather than {Before}", start, level);

        _mutedFrom = null;
        WritePending(null);
    }

    private async Task<int?> ReadLevelAsync(CancellationToken cancellationToken)
    {
        var (result, output) = await RunAsync(MusicScripts.Level(), cancellationToken);

        return result == MusicCommandResult.Done && MusicScripts.ParseNumbers(output) is [var level]
            ? level
            : null;
    }

    private async Task<(MusicCommandResult Result, string Output)> RunAsync(string script, CancellationToken cancellationToken)
    {
        try
        {
            var result = await _run("osascript", ["-e", script], cancellationToken);

            if (result.Succeeded)
            {
                var output = result.StandardOutput;

                if (IsNotRunning(output))
                    return (MusicCommandResult.NotRunning, output);

                if (output.Trim() == MusicScripts.NoPlaylist)
                    return (MusicCommandResult.NoSuchPlaylist, output);

                return (MusicCommandResult.Done, output);
            }

            if (result.Message.Contains(NotAuthorizedCode, StringComparison.Ordinal))
            {
                _logger.LogError(
                    "macOS has not let KHost control Music. Allow it under System Settings > "
                    + "Privacy & Security > Automation.");

                return (MusicCommandResult.NotAuthorized, string.Empty);
            }

            _logger.LogWarning("Music rejected a command: {Message}", result.Message);
            return (MusicCommandResult.Failed, string.Empty);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            _logger.LogWarning("Music did not answer in time");
            return (MusicCommandResult.Failed, string.Empty);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not reach Music");
            return (MusicCommandResult.Failed, string.Empty);
        }
    }

    private static bool IsNotRunning(string output)
        => output.Trim().Equals(MusicScripts.NotRunning, StringComparison.Ordinal);

    private async Task<bool> LaunchAsync(CancellationToken cancellationToken)
    {
        try
        {
            // -g and -j keep it behind the console: Music taking the window mid-shift is worse
            // than no break music.
            var result = await _run("open", ["-gj", "-a", "Music"], cancellationToken);

            if (!result.Succeeded)
            {
                _logger.LogWarning("Could not open Music: {Message}", result.Message);
                return false;
            }

            await _delay(LaunchSettle, cancellationToken);

            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Could not open Music");
            return false;
        }
    }

    private int? ReadPending()
    {
        try
        {
            return _pending.Read();
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not read the level owed to Music");
            return null;
        }
    }

    private void WritePending(int? level)
    {
        try
        {
            _pending.Write(level);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not save the level owed to Music");
        }
    }

    public void Dispose()
    {
        _watchStopping.Cancel();
        _watchStopping.Dispose();
    }
}
