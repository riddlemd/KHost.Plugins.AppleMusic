using KHost.Abstractions.Exceptions;
using KHost.Abstractions.Messaging;
using KHost.Abstractions.Messaging.Messages;
using KHost.Abstractions.Models;
using KHost.Abstractions.Services;
using KHost.Plugins.AppleMusic.Control;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace KHost.Plugins.AppleMusic.Tests;

public class AppleMusicBreakMusicProviderTests
{
    private readonly FakeMusicController _music = new();
    private readonly AppleMusicSettings _settings = new() { PlaylistName = "Break Bed", Shuffle = true };
    private readonly IMessageBroker _broker = Substitute.For<IMessageBroker>();
    private readonly IBreakMusicSettings _breakMusic = Substitute.For<IBreakMusicSettings>();

    public AppleMusicBreakMusicProviderTests()
        => _breakMusic.FadeDuration.Returns(TimeSpan.FromSeconds(2));

    private AppleMusicBreakMusicProvider Make(IMusicController? controller = null)
    {
        var options = Substitute.For<IOptionsMonitor<AppleMusicSettings>>();
        options.CurrentValue.Returns(_ => _settings);

        return new AppleMusicBreakMusicProvider(
            NullLogger<AppleMusicBreakMusicProvider>.Instance, options, controller ?? _music, _broker, _breakMusic,
            (_, _) => Task.CompletedTask);
    }

    private static MusicState Playing(string title = "Song", string? playlist = "Break Bed")
        => new(MusicPlayback.Playing, title, "Artist", playlist);

    private static MusicState Paused(string title = "Song", string? playlist = "Break Bed")
        => new(MusicPlayback.Paused, title, "Artist", playlist);

    [Fact]
    public void NamesItselfAppleMusic()
    {
        var provider = Make();

        Assert.Equal("Apple Music", provider.DisplayName);
        Assert.Equal("AppleMusicBreakMusicProvider", provider.SourceName);
    }

    [Fact]
    public async Task Start_WhenMusicIsAlreadyPlaying_LeavesItAlone()
    {
        _music.States.Enqueue(Playing("Already On"));

        Assert.True(await Make().StartAsync());

        Assert.Empty(_music.Starts);
    }

    [Fact]
    public async Task Start_PlaysTheChosenPlaylistWithTheVenueFade()
    {
        _music.States.Enqueue(MusicState.Stopped);
        _music.States.Enqueue(Playing("First"));

        var provider = Make();
        await provider.StartAsync();

        Assert.Equal(("Break Bed", true, TimeSpan.FromSeconds(2)), _music.Starts.Single());
        Assert.Equal("First", provider.CurrentTrack?.Title);
    }

    [Fact]
    public async Task Start_WithBlankPlaylist_ResumesWhatMusicHasLoaded()
    {
        _settings.PlaylistName = "  ";
        _music.States.Enqueue(MusicState.Stopped);
        _music.States.Enqueue(Playing());

        await Make().StartAsync();

        Assert.Null(_music.Starts.Single().Playlist);
    }

    [Fact]
    public async Task Start_AfterASong_ResumesTheTrackItLeftWhenItIsFromThePlaylist()
    {
        _music.States.Enqueue(Paused(playlist: "break bed"));
        _music.States.Enqueue(Playing());

        await Make().StartAsync();

        Assert.Null(_music.Starts.Single().Playlist);
    }

    [Fact]
    public async Task Start_WhenAnotherPlaylistIsPaused_PlaysTheChosenOne()
    {
        _music.States.Enqueue(Paused(playlist: "Workout"));
        _music.States.Enqueue(Playing());

        await Make().StartAsync();

        Assert.Equal("Break Bed", _music.Starts.Single().Playlist);
    }

    [Theory]
    [InlineData(MusicCommandResult.NotAuthorized, "KH-APPLEMUSIC-NOT-ALLOWED")]
    [InlineData(MusicCommandResult.NoSuchPlaylist, "KH-APPLEMUSIC-NO-PLAYLIST")]
    [InlineData(MusicCommandResult.NotRunning, "KH-APPLEMUSIC-NOT-RUNNING")]
    [InlineData(MusicCommandResult.Failed, "KH-APPLEMUSIC-START-FAILED")]
    public async Task Start_Refused_TellsTheHostWhy(MusicCommandResult result, string code)
    {
        _music.States.Enqueue(MusicState.Stopped);
        _music.StartResult = result;

        var error = await Assert.ThrowsAsync<KHostException>(() => Make().StartAsync());

        Assert.Equal(code, error.ReferenceCode);
    }

    [Fact]
    public async Task Start_NamesTheMissingPlaylist()
    {
        _music.States.Enqueue(MusicState.Stopped);
        _music.StartResult = MusicCommandResult.NoSuchPlaylist;

        var error = await Assert.ThrowsAsync<KHostException>(() => Make().StartAsync());

        Assert.Contains("'Break Bed'", error.WhatHappened);
    }

    [Fact]
    public async Task Start_OffAMac_SaysItIsMacOnly()
    {
        var error = await Assert.ThrowsAsync<KHostException>(() => Make(new UnsupportedMusicController()).StartAsync());

        Assert.Equal("KH-APPLEMUSIC-MAC-ONLY", error.ReferenceCode);
    }

    [Fact]
    public async Task Start_WhenMusicDoesNotStayPlaying_SaysSoRatherThanShowingPlaying()
    {
        _music.States.Enqueue(MusicState.Stopped);
        _music.Fallback = Paused();

        var error = await Assert.ThrowsAsync<KHostException>(() => Make().StartAsync());

        Assert.Equal("KH-APPLEMUSIC-NOT-PLAYING", error.ReferenceCode);
    }

    [Fact]
    public async Task Start_WithNothingLoadedAndNoPlaylist_SaysThereIsNothingToPlay()
    {
        _settings.PlaylistName = "";
        _music.States.Enqueue(MusicState.Stopped);
        _music.Fallback = new MusicState(MusicPlayback.Paused);

        var error = await Assert.ThrowsAsync<KHostException>(() => Make().StartAsync());

        Assert.Equal("KH-APPLEMUSIC-NOTHING-LOADED", error.ReferenceCode);
    }

    [Fact]
    public async Task Start_WhenStateCannotBeRead_TrustsTheCommand()
    {
        _music.Fallback = null;

        Assert.True(await Make().StartAsync());
    }

    [Fact]
    public async Task Resume_WithNothingLoaded_StartsThePlaylist()
    {
        _music.States.Enqueue(new MusicState(MusicPlayback.Paused));
        _music.States.Enqueue(Playing());

        await Make().ResumeAsync();

        Assert.Equal("Break Bed", _music.Starts.Single().Playlist);
    }

    [Fact]
    public async Task Resume_WithATrackLoaded_ResumesIt()
    {
        _music.States.Enqueue(Paused());
        _music.States.Enqueue(Playing());

        await Make().ResumeAsync();

        Assert.Null(_music.Starts.Single().Playlist);
    }

    [Fact]
    public async Task PauseAndStop_UseTheVenueFadeNotTheHint()
    {
        var provider = Make();

        await provider.PauseAsync();
        await provider.StopAsync(TimeSpan.FromSeconds(9));

        Assert.Equal([TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(2)], _music.Fades);
    }

    [Fact]
    public async Task Skip_ReadsTheNewTrackBack()
    {
        _music.States.Enqueue(Playing("Old"));
        _music.States.Enqueue(Playing("Old"));
        _music.States.Enqueue(Playing("New"));

        var provider = Make();
        await provider.SkipAsync();

        Assert.Equal(1, _music.Skips);
        Assert.Equal("New", provider.CurrentTrack?.Title);
    }

    [Fact]
    public async Task Skip_WhenMusicIsClosed_StartsIt()
    {
        _music.SkipResult = MusicCommandResult.NotRunning;
        _music.States.Enqueue(MusicState.Stopped);
        _music.States.Enqueue(MusicState.Stopped);
        _music.States.Enqueue(Playing());

        await Make().SkipAsync();

        Assert.Single(_music.Starts);
    }

    [Fact]
    public async Task Skip_Refused_TellsTheHostWhy()
    {
        _music.SkipResult = MusicCommandResult.NotAuthorized;

        await Assert.ThrowsAsync<KHostException>(() => Make().SkipAsync());
    }

    [Theory]
    [InlineData(MusicPlayback.Playing, BreakMusicPlayback.Playing)]
    [InlineData(MusicPlayback.Paused, BreakMusicPlayback.Paused)]
    [InlineData(MusicPlayback.Stopped, BreakMusicPlayback.Stopped)]
    public async Task ReadPlayback_MapsMusicsState(MusicPlayback music, BreakMusicPlayback expected)
    {
        _music.States.Enqueue(new MusicState(music, "T", "A"));

        Assert.Equal(expected, await Make().ReadPlaybackAsync());
    }

    [Fact]
    public async Task ReadPlayback_Unreadable_IsNull()
    {
        _music.Fallback = null;

        Assert.Null(await Make().ReadPlaybackAsync());
    }

    [Fact]
    public void MusicMovingOnItsOwn_IsAnnouncedUnderThisSource()
    {
        var provider = Make();

        _music.RaiseChanged();

        _broker.Received(1).Announce(Arg.Is<BreakMusicTrackChanged>(m => m.ProviderSourceName == provider.SourceName));
    }

    [Fact]
    public async Task Mute_PassesTheHostsFadeAndReportsTheOutcome()
    {
        _music.MuteResult = false;

        Assert.False(await Make().MuteAsync(TimeSpan.FromSeconds(3)));
        Assert.Equal([TimeSpan.FromSeconds(3)], _music.Fades);
    }

    [Fact]
    public async Task Dispose_WhileMuted_StopsSoMusicIsNotLeftSilent()
    {
        var provider = Make();
        await provider.MuteAsync(TimeSpan.Zero);

        provider.Dispose();

        Assert.Equal(1, _music.Stops);
    }

    [Fact]
    public async Task Dispose_AfterUnmute_LeavesMusicAlone()
    {
        var provider = Make();
        await provider.MuteAsync(TimeSpan.Zero);
        await provider.UnmuteAsync(TimeSpan.Zero);

        provider.Dispose();

        Assert.Equal(0, _music.Stops);
    }

    private sealed class FakeMusicController : IMusicController
    {
        public Queue<MusicState?> States { get; } = new();

        /// <summary>Read once the queue runs out.</summary>
        public MusicState? Fallback { get; set; } = new(MusicPlayback.Playing, "Song", "Artist", "Break Bed");

        public List<(string? Playlist, bool Shuffle, TimeSpan Fade)> Starts { get; } = [];
        public List<TimeSpan> Fades { get; } = [];
        public MusicCommandResult StartResult { get; set; } = MusicCommandResult.Done;
        public MusicCommandResult SkipResult { get; set; } = MusicCommandResult.Done;
        public bool MuteResult { get; set; } = true;
        public int Skips { get; private set; }
        public int Stops { get; private set; }

        public string? Limitation => null;

        public event EventHandler? PlaybackChanged;

        public void RaiseChanged() => PlaybackChanged?.Invoke(this, EventArgs.Empty);

        public Task<MusicState?> GetStateAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(States.Count > 0 ? States.Dequeue() : Fallback);

        public Task<MusicCommandResult> StartAsync(string? playlist, bool shuffle, TimeSpan fade, CancellationToken cancellationToken = default)
        {
            Starts.Add((playlist, shuffle, fade));
            return Task.FromResult(StartResult);
        }

        public Task<MusicCommandResult> PauseAsync(TimeSpan fade, CancellationToken cancellationToken = default)
        {
            Fades.Add(fade);
            return Task.FromResult(MusicCommandResult.Done);
        }

        public Task<MusicCommandResult> StopAsync(TimeSpan fade, CancellationToken cancellationToken = default)
        {
            Stops++;
            Fades.Add(fade);
            return Task.FromResult(MusicCommandResult.Done);
        }

        public Task<MusicCommandResult> SkipAsync(CancellationToken cancellationToken = default)
        {
            Skips++;
            return Task.FromResult(SkipResult);
        }

        public Task<bool> MuteAsync(TimeSpan fade, CancellationToken cancellationToken = default)
        {
            Fades.Add(fade);
            return Task.FromResult(MuteResult);
        }

        public Task UnmuteAsync(TimeSpan fade, CancellationToken cancellationToken = default)
            => Task.CompletedTask;
    }
}
