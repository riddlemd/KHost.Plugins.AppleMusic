using System.Diagnostics;
using KHost.Abstractions.Exceptions;
using KHost.Abstractions.Messaging;
using KHost.Abstractions.Messaging.Messages;
using KHost.Abstractions.Services;
using KHost.Plugins.AppleMusic.Control;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit.Abstractions;

namespace KHost.Plugins.AppleMusic.Tests;

/// <summary>Drives the real Music app through the real provider and controller, and reads Music
/// back with a separate osascript after each step. Plays audio and opens/quits Music, so it runs
/// only with KHOST_MUSIC_LIVE=1, and needs a library playlist named by KHOST_MUSIC_PLAYLIST
/// (default "KHost Test Bed") of tracks long enough to outlast it.</summary>
public class LiveMusicTests(ITestOutputHelper output)
{
    private static readonly bool Enabled =
        OperatingSystem.IsMacOS() && Environment.GetEnvironmentVariable("KHOST_MUSIC_LIVE") == "1";

    private static readonly string PlaylistName =
        Environment.GetEnvironmentVariable("KHOST_MUSIC_PLAYLIST") ?? "KHost Test Bed";

    private const int TestLevel = 40;
    private static readonly TimeSpan Fade = TimeSpan.FromSeconds(1.5);

    [Fact]
    public async Task EveryCommand_AgainstTheRealMusicApp()
    {
        if (!Enabled)
            return;

        var originalLevel = int.Parse(await Ask("sound volume"));
        await Ask($"set sound volume to {TestLevel}");

        var settings = new AppleMusicSettings { PlaylistName = PlaylistName, Shuffle = false, LaunchIfNotRunning = true };
        var options = Substitute.For<IOptionsMonitor<AppleMusicSettings>>();
        options.CurrentValue.Returns(_ => settings);
        var breakMusic = Substitute.For<IBreakMusicSettings>();
        breakMusic.FadeDuration.Returns(Fade);
        var broker = Substitute.For<IMessageBroker>();

        await Ask("pause");

        using var provider = new AppleMusicBreakMusicProvider(
            NullLogger<AppleMusicBreakMusicProvider>.Instance, options, broker, breakMusic);

        try
        {
            await Step("Start plays the chosen playlist and fades up to the room's level", async () =>
            {
                await Ask("stop");
                Assert.True(await provider.StartAsync());
                Assert.Equal("playing", await Ask("player state"));
                Assert.Equal(PlaylistName, await Ask("name of current playlist"));
                Assert.StartsWith("Break Song", provider.CurrentTrack?.Title);
                Assert.Equal(TestLevel, await Level());
                return $"playing '{provider.CurrentTrack?.Title}' by {provider.CurrentTrack?.Artist}";
            });

            await Step("Skip moves to the next track and reads it back", async () =>
            {
                var before = await Ask("name of current track");
                await provider.SkipAsync();
                var after = await Ask("name of current track");
                Assert.NotEqual(before, after);
                Assert.Equal(after, provider.CurrentTrack?.Title);
                Assert.Equal("playing", await Ask("player state"));
                return $"'{before}' -> '{after}'";
            });

            string pausedOn = "";
            double pausedAt = 0;

            await Step("Pause fades down, pauses, and puts the level back", async () =>
            {
                await Task.Delay(2000);
                var watch = Stopwatch.StartNew();
                await provider.PauseAsync();
                watch.Stop();
                Assert.Equal("paused", await Ask("player state"));
                Assert.Equal(TestLevel, await Level());
                Assert.True(watch.Elapsed >= Fade, $"pause took {watch.Elapsed}, shorter than the fade");
                pausedOn = await Ask("name of current track");
                pausedAt = double.Parse(await Ask("player position"), System.Globalization.CultureInfo.InvariantCulture);
                return $"took {watch.Elapsed.TotalSeconds:0.0}s, paused on '{pausedOn}' at {pausedAt:0.0}s";
            });

            await Step("Start after a song resumes the track it left, not the playlist's start", async () =>
            {
                await provider.StartAsync();
                Assert.Equal(pausedOn, await Ask("name of current track"));
                var at = double.Parse(await Ask("player position"), System.Globalization.CultureInfo.InvariantCulture);
                Assert.True(at >= pausedAt, $"position {at} went back from {pausedAt}");
                Assert.Equal(TestLevel, await Level());
                return $"'{pausedOn}' from {at:0.0}s";
            });

            await Step("Mute keeps it playing at 0; unmute brings the level back", async () =>
            {
                Assert.True(await provider.MuteAsync(Fade));
                Assert.Equal("playing", await Ask("player state"));
                Assert.Equal(0, await Level());
                var mutedAt = await Ask("player position");
                await Task.Delay(1500);
                Assert.NotEqual(mutedAt, await Ask("player position"));
                await provider.UnmuteAsync(Fade);
                Assert.Equal(TestLevel, await Level());
                Assert.Equal("playing", await Ask("player state"));
                return "silent but moving, then back to " + TestLevel;
            });

            await Step("A level the host sets while muted is kept on unmute", async () =>
            {
                await provider.MuteAsync(TimeSpan.Zero);
                await Ask("set sound volume to 25");
                await provider.UnmuteAsync(Fade);
                Assert.Equal(25, await Level());
                await Ask($"set sound volume to {TestLevel}");
                return "kept 25";
            });

            await Step("Stop while muted pauses at once and gives the level back", async () =>
            {
                await provider.MuteAsync(TimeSpan.Zero);
                var watch = Stopwatch.StartNew();
                await provider.StopAsync();
                Assert.Equal("paused", await Ask("player state"));
                Assert.Equal(TestLevel, await Level());
                return $"took {watch.Elapsed.TotalSeconds:0.0}s";
            });

            await Step("Skip from a pause plays", async () =>
            {
                await provider.SkipAsync();
                Assert.Equal("playing", await Ask("player state"));
                return $"now '{await Ask("name of current track")}'";
            });

            await Step("Music moving on its own is announced", async () =>
            {
                broker.ClearReceivedCalls();
                await Ask("pause");
                var waited = Stopwatch.StartNew();

                while (waited.Elapsed < TimeSpan.FromSeconds(12)
                    && !broker.ReceivedCalls().Any(c => c.GetArguments().FirstOrDefault() is BreakMusicTrackChanged))
                    await Task.Delay(250);

                broker.Received().Announce(Arg.Is<BreakMusicTrackChanged>(m => m.ProviderSourceName == provider.SourceName));
                Assert.Equal(KHost.Abstractions.Models.BreakMusicPlayback.Paused, await provider.ReadPlaybackAsync());
                return $"announced after {waited.Elapsed.TotalSeconds:0.0}s";
            });

            await Step("A playlist that doesn't exist is named in the error", async () =>
            {
                settings.PlaylistName = "No Such Playlist 123";
                await Ask("stop");
                var error = await Assert.ThrowsAsync<KHostException>(() => provider.StartAsync());
                settings.PlaylistName = PlaylistName;
                Assert.Equal("KH-APPLEMUSIC-NO-PLAYLIST", error.ReferenceCode);
                return error.WhatHappened;
            });

            await Step("A level owed by a fade KHost never finished is given back", async () =>
            {
                var pending = PendingLevelFile.ForThisUser()!;
                pending.Write(TestLevel);
                await Ask("set sound volume to 0");
                await Ask("stop");
                await provider.StartAsync();
                Assert.Equal(TestLevel, await Level());
                Assert.Null(pending.Read());
                Assert.False(File.Exists(pending.Path));
                return $"Music at 0 came back to {TestLevel}";
            });

            await Step("Music closed and opening turned off: says so and leaves it closed", async () =>
            {
                await QuitMusic();
                settings.LaunchIfNotRunning = false;
                var error = await Assert.ThrowsAsync<KHostException>(() => provider.StartAsync());
                Assert.Equal("KH-APPLEMUSIC-NOT-RUNNING", error.ReferenceCode);
                Assert.False(await IsRunning());
                return error.WhatHappened;
            });

            await Step("Pause, stop and state reads never open a closed Music", async () =>
            {
                await provider.PauseAsync();
                await provider.StopAsync();
                Assert.Equal(KHost.Abstractions.Models.BreakMusicPlayback.Stopped, await provider.ReadPlaybackAsync());
                await Task.Delay(4000);
                Assert.False(await IsRunning());
                return "still closed";
            });

            await Step("Music closed and opening on: opens it in the background and plays", async () =>
            {
                settings.LaunchIfNotRunning = true;
                await provider.StartAsync();
                Assert.True(await IsRunning());
                Assert.Equal("playing", await Ask("player state"));
                Assert.Equal(PlaylistName, await Ask("name of current playlist"));
                Assert.NotEqual("Music", await Frontmost());
                return $"playing '{await Ask("name of current track")}', front app: {await Frontmost()}";
            });

            await provider.StopAsync();
        }
        finally
        {
            if (await IsRunning())
            {
                await Ask("pause");
                await Ask($"set sound volume to {originalLevel}");
            }
        }
    }

    private async Task Step(string name, Func<Task<string>> body)
    {
        try
        {
            var detail = await body();
            output.WriteLine($"PASS  {name}: {detail}");
            await File.AppendAllTextAsync(ReportPath, $"PASS  {name}: {detail}\n");
        }
        catch (Exception ex)
        {
            output.WriteLine($"FAIL  {name}: {ex.Message}");
            await File.AppendAllTextAsync(ReportPath, $"FAIL  {name}: {ex.Message}\n");
            throw;
        }
    }

    private static string ReportPath =>
        Environment.GetEnvironmentVariable("KHOST_MUSIC_REPORT") ?? Path.Combine(Path.GetTempPath(), "khost-music-live.txt");

    private static async Task<int> Level() => int.Parse(await Ask("sound volume"));

    private static async Task<string> Ask(string expression)
        => await Osa($"tell application \"Music\" to {expression}");

    private static async Task<bool> IsRunning() => await Osa("application \"Music\" is running") == "true";

    private static async Task<string> Frontmost()
        => await Osa("tell application \"System Events\" to name of first process whose frontmost is true");

    private static async Task QuitMusic()
    {
        await Osa("tell application \"Music\" to quit");

        for (var i = 0; i < 40 && await IsRunning(); i++)
            await Task.Delay(250);
    }

    private static async Task<string> Osa(string script)
    {
        var result = await ProcessRunner.RunAsync("osascript", ["-e", script]);

        if (!result.Succeeded)
            throw new InvalidOperationException($"osascript: {result.Message} ({script})");

        return result.StandardOutput.Trim();
    }
}
