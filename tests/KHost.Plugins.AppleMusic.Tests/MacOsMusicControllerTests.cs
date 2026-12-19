using KHost.Plugins.AppleMusic.Control;
using Microsoft.Extensions.Logging.Abstractions;

namespace KHost.Plugins.AppleMusic.Tests;

public class MacOsMusicControllerTests
{
    private readonly List<(string File, string Script)> _runs = [];
    private readonly Queue<ProcessResult> _answers = new();
    private readonly MemoryPendingLevel _pending = new();
    private bool _launch = true;

    private MacOsMusicController Make(Func<TimeSpan, CancellationToken, Task>? delay = null)
        => new(NullLogger.Instance, () => _launch, RunAsync, delay ?? ((_, _) => Task.CompletedTask), _pending);

    private Task<ProcessResult> RunAsync(string file, IEnumerable<string> arguments, CancellationToken token)
    {
        var args = arguments.ToList();
        _runs.Add((file, file == "osascript" ? args[1] : string.Join(' ', args)));

        return Task.FromResult(_answers.Count > 0 ? _answers.Dequeue() : Ok("ok"));
    }

    private static ProcessResult Ok(string output) => new(0, output + "\n", "");

    private void Answer(params ProcessResult[] answers)
    {
        foreach (var answer in answers)
            _answers.Enqueue(answer);
    }

    [Fact]
    public async Task Start_WhenMusicIsClosed_OpensItInTheBackgroundAndTriesAgain()
    {
        Answer(Ok("notrunning"), Ok(""), Ok("ok\t50"));

        var result = await Make().StartAsync("Bed", true, TimeSpan.Zero);

        Assert.Equal(MusicCommandResult.Done, result);
        Assert.Equal(["osascript", "open", "osascript"], _runs.Select(r => r.File));
        Assert.Equal("-gj -a Music", _runs[1].Script);
    }

    [Fact]
    public async Task Start_WhenMusicIsClosedAndOpeningIsOff_SaysSoWithoutOpeningIt()
    {
        _launch = false;
        Answer(Ok("notrunning"));

        Assert.Equal(MusicCommandResult.NotRunning, await Make().StartAsync(null, false, TimeSpan.Zero));
        Assert.Single(_runs);
    }

    [Fact]
    public async Task Start_ReportsAMissingPlaylist()
    {
        Answer(Ok("noplaylist"));

        Assert.Equal(MusicCommandResult.NoSuchPlaylist, await Make().StartAsync("Nope", false, TimeSpan.Zero));
    }

    [Fact]
    public async Task AutomationRefused_IsReportedAsNotAuthorized()
    {
        Answer(new ProcessResult(1, "", "execution error: Not authorized to send Apple events to Music. (-1743)"));

        Assert.Equal(MusicCommandResult.NotAuthorized, await Make().StartAsync(null, false, TimeSpan.Zero));
    }

    [Fact]
    public async Task Start_WithALevelOwed_RestoresItAndClearsTheRecord()
    {
        _pending.Level = 64;
        Answer(Ok("ok\t64"));

        await Make().StartAsync(null, false, TimeSpan.Zero);

        Assert.Contains("set targetLevel to 64", _runs[0].Script);
        Assert.Null(_pending.Level);
    }

    [Fact]
    public async Task Start_WhenItFails_KeepsTheLevelOwed()
    {
        _pending.Level = 64;
        Answer(new ProcessResult(1, "", "boom"));

        await Make().StartAsync(null, false, TimeSpan.Zero);

        Assert.Equal(64, _pending.Level);
    }

    [Fact]
    public async Task Pause_WithoutFade_OnlyPauses()
    {
        await Make().PauseAsync(TimeSpan.Zero);

        Assert.Single(_runs);
        Assert.DoesNotContain("sound volume", _runs[0].Script);
    }

    [Fact]
    public async Task Pause_WithFade_OwesTheLevelUntilTheFadeHasPutItBack()
    {
        Answer(Ok("ok\t70"));
        int? owedDuringFade = null;

        var controller = new MacOsMusicController(
            NullLogger.Instance, () => true,
            (file, args, token) =>
            {
                if (_runs.Count == 1)
                    owedDuringFade = _pending.Level;
                return RunAsync(file, args, token);
            },
            (_, _) => Task.CompletedTask, _pending);

        Assert.Equal(MusicCommandResult.Done, await controller.PauseAsync(TimeSpan.FromSeconds(2)));

        Assert.Equal(70, owedDuringFade);
        Assert.Contains("set rampFrom to 70", _runs[1].Script);
        Assert.Contains("set sound volume to 70", _runs[1].Script);
        Assert.Null(_pending.Level);
    }

    [Fact]
    public async Task Pause_WithFade_WhenMusicIsSilent_PausesWithoutFading()
    {
        Answer(Ok("ok\t0"));

        await Make().PauseAsync(TimeSpan.FromSeconds(2));

        Assert.DoesNotContain("rampFrom", _runs[1].Script);
        Assert.Null(_pending.Level);
    }

    [Fact]
    public async Task Mute_ThenStop_PausesAtOnceAndGivesTheLevelBack()
    {
        var controller = Make();
        Answer(Ok("ok\t45"), Ok("ok\t45\t0"));

        Assert.True(await controller.MuteAsync(TimeSpan.FromSeconds(1)));
        Assert.Equal(45, _pending.Level);
        Assert.Contains("set sound volume to 0", _runs[1].Script);

        await controller.StopAsync(TimeSpan.FromSeconds(2));

        var stop = _runs[2].Script;
        Assert.DoesNotContain("rampFrom", stop);
        Assert.Contains("set sound volume to 45", stop);
        Assert.Null(_pending.Level);
    }

    [Fact]
    public async Task Mute_WhenTheLevelCannotBeRead_SaysItCannot()
    {
        Answer(Ok("notrunning"));

        Assert.False(await Make().MuteAsync(TimeSpan.Zero));
        Assert.Single(_runs);
    }

    [Fact]
    public async Task Unmute_FadesBackOnlyFromSilence()
    {
        var controller = Make();
        Answer(Ok("ok\t45"), Ok("ok\t45\t0"), Ok("ok\t0\t45"));

        await controller.MuteAsync(TimeSpan.Zero);
        await controller.UnmuteAsync(TimeSpan.FromSeconds(1));

        Assert.Contains("if startLevel > 0 then return", _runs[2].Script);
        Assert.Contains("set sound volume to 45", _runs[2].Script);
        Assert.Null(_pending.Level);

        // Unmuted, a stop goes back to an ordinary pause.
        await controller.StopAsync(TimeSpan.Zero);
        Assert.DoesNotContain("sound volume", _runs[3].Script);
    }

    [Fact]
    public async Task Unmute_WhenMusicCannotBeReached_Throws()
    {
        var controller = Make();
        Answer(Ok("ok\t45"), Ok("ok\t45\t0"), new ProcessResult(1, "", "gone"));

        await controller.MuteAsync(TimeSpan.Zero);

        await Assert.ThrowsAsync<InvalidOperationException>(() => controller.UnmuteAsync(TimeSpan.Zero));
    }

    [Fact]
    public async Task Unmute_WithoutAMute_DoesNothing()
    {
        await Make().UnmuteAsync(TimeSpan.Zero);

        Assert.Empty(_runs);
    }

    [Fact]
    public async Task State_WhenMusicIsClosed_IsStoppedNotUnknown()
    {
        Answer(Ok("notrunning"));

        Assert.Equal(MusicState.Stopped, await Make().GetStateAsync());
    }

    [Fact]
    public async Task State_WhenOsascriptFails_IsUnknown()
    {
        Answer(new ProcessResult(1, "", "boom"));

        Assert.Null(await Make().GetStateAsync());
    }

    [Fact]
    public async Task Watch_RaisesOnlyWhenWhatIsPlayingChanges()
    {
        Answer(
            Ok("ok\tplaying\tA\tX\tP"),   // baseline
            Ok("ok\tplaying\tA\tX\tP"),   // same
            Ok("ok\tpaused\tA\tX\tP"),    // paused: news
            Ok("ok\tpaused\tA\tX\tP"),    // same
            Ok("ok\tplaying\tB\tY\tP"));  // next track: news

        using var stop = new CancellationTokenSource();
        var polls = 0;
        var controller = Make((_, _) =>
        {
            if (++polls > 4)
            {
                stop.Cancel();
                throw new OperationCanceledException(stop.Token);
            }

            return Task.CompletedTask;
        });

        var raised = 0;
        controller.PlaybackChanged += (_, _) => raised++;

        await controller.WatchAsync(stop.Token);

        Assert.Equal(2, raised);
    }

    private sealed class MemoryPendingLevel : IPendingLevel
    {
        public int? Level { get; set; }

        public int? Read() => Level;

        public void Write(int? level) => Level = level is > 0 ? level : null;
    }
}
