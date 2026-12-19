using System.Diagnostics;
using KHost.Plugins.AppleMusic.Control;

namespace KHost.Plugins.AppleMusic.Tests;

public class MusicScriptsTests
{
    [Fact]
    public void Play_WithPlaylist_ChecksItExistsAndPlaysIt()
    {
        var script = MusicScripts.Play("Break Bed", shuffle: false, TimeSpan.Zero);

        Assert.Contains("if not (exists playlist \"Break Bed\") then return \"noplaylist\"", script);
        Assert.Contains("play playlist \"Break Bed\"", script);
        Assert.DoesNotContain("shuffle", script);
    }

    [Fact]
    public void Play_WithShuffle_SwitchesShuffleOnBeforePlaying()
    {
        var script = MusicScripts.Play("Bed", shuffle: true, TimeSpan.Zero);

        Assert.True(script.IndexOf("set shuffle enabled to true", StringComparison.Ordinal)
            < script.IndexOf("play playlist", StringComparison.Ordinal));
    }

    [Fact]
    public void Play_WithoutPlaylist_ResumesAndLeavesShuffleAlone()
    {
        var script = MusicScripts.Play(null, shuffle: true, TimeSpan.Zero);

        Assert.DoesNotContain("playlist", script);
        Assert.DoesNotContain("shuffle", script);
        Assert.Matches(@"(?m)^\s*play\s*$", script);
    }

    [Fact]
    public void Play_WithFade_StartsSilentAndRampsUpToTheLevelItFound()
    {
        var script = MusicScripts.Play(null, false, TimeSpan.FromSeconds(3));

        var silent = script.IndexOf("set sound volume to 0", StringComparison.Ordinal);
        var play = script.IndexOf("\t\tplay", StringComparison.Ordinal);

        Assert.True(silent >= 0 && silent < play, "silenced before play");
        Assert.Contains("set rampTo to targetLevel", script);
        Assert.Contains("if rampGone >= 3 then exit repeat", script);
    }

    [Fact]
    public void Play_WithoutFade_WritesNoRamp()
        => Assert.DoesNotContain("rampFrom", MusicScripts.Play(null, false, TimeSpan.Zero));

    [Fact]
    public void Play_WithAnOwedLevel_UsesItOnlyWhenMusicReadsSilent()
    {
        Assert.Contains("if targetLevel < 1 then set targetLevel to 64", MusicScripts.Play(null, false, TimeSpan.Zero, owedLevel: 64));
        Assert.DoesNotContain("targetLevel < 1", MusicScripts.Play(null, false, TimeSpan.Zero, owedLevel: null));
    }

    [Fact]
    public void Fade_IsCappedBelowTheProcessTimeout()
    {
        var script = MusicScripts.Fade(0, TimeSpan.FromSeconds(60));

        Assert.Contains("if rampGone >= 8 then exit repeat", script);
    }

    [Fact]
    public void Fade_IsTimedByTheClockNotByCountingDelays()
    {
        var script = MusicScripts.Fade(0, TimeSpan.FromSeconds(1.5));

        Assert.StartsWith("use framework \"Foundation\"\nuse scripting additions\n", script);
        Assert.Contains("set rampGone to ((current application's NSDate's timeIntervalSinceReferenceDate()) as real) - rampStart", script);
        Assert.Contains("* rampGone / 1.5", script);
    }

    [Fact]
    public void ScriptsWithoutAFade_DoNotLoadFoundation()
    {
        Assert.DoesNotContain("use framework", MusicScripts.State());
        Assert.DoesNotContain("use framework", MusicScripts.Fade(0, TimeSpan.Zero));
        Assert.DoesNotContain("use framework", MusicScripts.Pause(50, TimeSpan.Zero));
    }

    /// <summary>The real clock: a fade asked for 1 s must take about 1 s. Before the ramp was timed
    /// by the clock, 30 fixed delays made a 1.5 s fade take over 4 s. Runs without Music: the ramp is
    /// lifted out of its guard and pointed at a variable instead of Music's level.</summary>
    [Fact]
    public async Task Ramp_TakesAboutAsLongAsAsked()
    {
        if (!OperatingSystem.IsMacOS())
            return;

        var fade = MusicScripts.Fade(0, TimeSpan.FromSeconds(1));
        var start = fade.IndexOf("set rampFrom", StringComparison.Ordinal);
        var end = fade.IndexOf("end repeat", start, StringComparison.Ordinal) + "end repeat".Length;
        var ramp = string.Join("\n", fade[start..end].Split('\n').Select(l => l.Trim()))
            .Replace("set sound volume to", "set fakeLevel to", StringComparison.Ordinal)
            .Replace("startLevel", "40", StringComparison.Ordinal);
        var script = "use framework \"Foundation\"\nuse scripting additions\n"
            + "set testStart to ((current application's NSDate's timeIntervalSinceReferenceDate()) as real)\n" + ramp + "\n"
            + "return (fakeLevel as text) & tab & ((round ((((current application's NSDate's timeIntervalSinceReferenceDate()) as real) - testStart) * 1000)) as text)";

        // Timed inside the script: osascript's start-up (several tenths of a second on a busy
        // machine) is not the fade's, and counting it made this test fail at random.
        var result = await ProcessRunner.RunAsync("osascript", ["-e", script]);

        Assert.True(result.Succeeded, result.Message);
        var parts = result.StandardOutput.Trim().Split('\t');
        Assert.InRange(int.Parse(parts[0]), 0, 3);
        Assert.InRange(int.Parse(parts[1]), 950, 1300);
    }

    [Fact]
    public void EveryEndLevel_IsWrittenUntilMusicReadsItBack()
    {
        Assert.Contains("if (sound volume) = targetLevel then exit repeat", MusicScripts.Play(null, false, TimeSpan.FromSeconds(1)));
        Assert.Contains("if (sound volume) = 55 then exit repeat", MusicScripts.Pause(55, TimeSpan.FromSeconds(1)));
        Assert.Contains("if (sound volume) = 40 then exit repeat", MusicScripts.Fade(40, TimeSpan.FromSeconds(1), onlyFromSilence: true));
    }

    [Fact]
    public void Quote_EscapesSoANameCannotEndTheString()
    {
        Assert.Equal("\"a\\\"b\\\\c\"", MusicScripts.Quote("a\"b\\c"));

        var script = MusicScripts.Play("x\") \ndo shell script \"rm", false, TimeSpan.Zero);

        Assert.Contains("play playlist \"x\\\")  do shell script \\\"rm\"", script);
    }

    [Fact]
    public void Pause_WithoutLevel_OnlyPauses()
    {
        var script = MusicScripts.Pause(null, TimeSpan.FromSeconds(2));

        Assert.Contains("pause", script);
        Assert.DoesNotContain("sound volume", script);
    }

    [Fact]
    public void Pause_WithLevel_FadesPausesThenPutsTheLevelBackOnceQuiet()
    {
        var script = MusicScripts.Pause(55, TimeSpan.FromSeconds(2));

        var ramp = script.IndexOf("set rampFrom", StringComparison.Ordinal);
        var pause = script.IndexOf("\t\tpause", StringComparison.Ordinal);
        var quiet = script.IndexOf("delay 0.3", StringComparison.Ordinal);
        var restore = script.IndexOf("set sound volume to 55", StringComparison.Ordinal);

        Assert.True(ramp < pause && pause < quiet && quiet < restore);
        Assert.Contains("set rampFrom to 55", script);
    }

    [Fact]
    public void Fade_ForAnUnmute_KeepsALevelTheHostSet()
    {
        var script = MusicScripts.Fade(40, TimeSpan.FromSeconds(1), onlyFromSilence: true);

        Assert.Contains("if startLevel > 0 then return", script);
        Assert.Contains("set sound volume to 40", script);
    }

    [Fact]
    public void Skip_PlaysAfterwards()
        => Assert.Contains("if player state is not playing then play", MusicScripts.Skip());

    [Fact]
    public void EveryScript_IsGuardedSoMusicIsNeverOpenedByAsking()
    {
        foreach (var script in AllScripts())
        {
            Assert.StartsWith("if application \"Music\" is running then", script.Replace("use framework \"Foundation\"\nuse scripting additions\n", ""));
            Assert.Contains("return \"notrunning\"", script);
        }
    }

    [Theory]
    [InlineData("ok\tplaying\tHello, Goodbye\tThe Beatles\tBreak Bed\n", MusicPlayback.Playing, "Hello, Goodbye", "The Beatles", "Break Bed")]
    [InlineData("ok\tpaused\tSong\tArtist\t\n", MusicPlayback.Paused, "Song", "Artist", null)]
    [InlineData("ok\tfast forwarding\tSong\tArtist\tP\n", MusicPlayback.Playing, "Song", "Artist", "P")]
    [InlineData("ok\tstopped\t\t\t\n", MusicPlayback.Stopped, null, null, null)]
    [InlineData("ok\tplaying\tRadio Title\t\tStation\n", MusicPlayback.Playing, "Radio Title", null, "Station")]
    public void ParseState_ReadsEachField(string output, MusicPlayback playback, string? title, string? artist, string? playlist)
        => Assert.Equal(new MusicState(playback, title, artist, playlist), MusicScripts.ParseState(output));

    [Theory]
    [InlineData("notrunning\n")]
    [InlineData("ok\n")]
    [InlineData("")]
    public void ParseState_OtherAnswers_AreNull(string output)
        => Assert.Null(MusicScripts.ParseState(output));

    [Fact]
    public void ParseNumbers_ReadsWholeNumbersAfterOk()
    {
        Assert.Equal([30, 0], MusicScripts.ParseNumbers("ok\t30\t0\n")!);
        Assert.Null(MusicScripts.ParseNumbers("ok\t3,5\n"));
        Assert.Null(MusicScripts.ParseNumbers("notrunning"));
    }

    /// <summary>The real compiler, against Music's real dictionary: a typo in any script fails here
    /// rather than on a host's Mac. Compiling reads the dictionary without opening Music.</summary>
    [Fact]
    public void EveryScript_CompilesAgainstMusicsDictionary()
    {
        if (!OperatingSystem.IsMacOS())
            return;

        foreach (var script in AllScripts())
        {
            var output = Path.Combine(Path.GetTempPath(), $"khost-music-{Guid.NewGuid():N}.scpt");

            try
            {
                var start = new ProcessStartInfo("osacompile") { RedirectStandardError = true };
                start.ArgumentList.Add("-o");
                start.ArgumentList.Add(output);
                start.ArgumentList.Add("-e");
                start.ArgumentList.Add(script);

                using var process = Process.Start(start)!;
                var error = process.StandardError.ReadToEnd();
                process.WaitForExit();

                Assert.True(process.ExitCode == 0, $"{error}\n{script}");
            }
            finally
            {
                File.Delete(output);
            }
        }
    }

    private static IEnumerable<string> AllScripts() =>
    [
        MusicScripts.Play("Break \"Bed\"", shuffle: true, TimeSpan.FromSeconds(2), owedLevel: 50),
        MusicScripts.Play(null, shuffle: false, TimeSpan.Zero),
        MusicScripts.Pause(null, TimeSpan.Zero),
        MusicScripts.Pause(70, TimeSpan.FromSeconds(2)),
        MusicScripts.Pause(70, TimeSpan.Zero),
        MusicScripts.Fade(0, TimeSpan.FromSeconds(2)),
        MusicScripts.Fade(60, TimeSpan.FromSeconds(2), onlyFromSilence: true),
        MusicScripts.Level(),
        MusicScripts.Skip(),
        MusicScripts.State(),
    ];
}
