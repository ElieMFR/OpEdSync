using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.OpEdSync.Configuration;
using Jellyfin.Plugin.OpEdSync.Models;
using Jellyfin.Plugin.OpEdSync.Reports;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.IO;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.OpEdSync.Tests;

// The download and the removal of theme files, with a stand-in for ffmpeg (a script that writes, or fails) and for the
// network. The services of BaseItem are static: these tests run alone, and put back what they found.
[CollectionDefinition(nameof(DownloadAndRemovalTests), DisableParallelization = true)]
[Collection(nameof(DownloadAndRemovalTests))]
public sealed class DownloadAndRemovalTests : IDisposable
{
    private const string Link = "https://a.animethemes.moe/Show-OP1.ogg";

    private readonly string _root = Directory.CreateTempSubdirectory("opedsync-tests-").FullName;
    private readonly ILibraryManager _previousLibrary = BaseItem.LibraryManager;
    private readonly IProviderManager _previousProviders = BaseItem.ProviderManager;
    private readonly IFileSystem _previousFileSystem = BaseItem.FileSystem;
    private readonly Movie _item;
    private int _requests;

    public DownloadAndRemovalTests()
    {
        BaseItem.LibraryManager = DispatchProxy.Create<ILibraryManager, Quiet>();
        BaseItem.ProviderManager = DispatchProxy.Create<IProviderManager, Quiet>();
        BaseItem.FileSystem = DispatchProxy.Create<IFileSystem, Quiet>();
        _item = new Movie { Id = Guid.NewGuid(), Name = "Show", Path = Path.Combine(_root, "Show.mkv") };
    }

    public void Dispose()
    {
        BaseItem.LibraryManager = _previousLibrary;
        BaseItem.ProviderManager = _previousProviders;
        BaseItem.FileSystem = _previousFileSystem;
        Directory.Delete(_root, true);
    }

    [Fact]
    public async Task ADownload_EndsAsACompleteFile()
    {
        var result = await Download(Downloader(Ffmpeg()));

        Assert.Equal(DownloadResult.Downloaded, result);
        Assert.Equal(["Show-OP1__50.mp3"], Music());
        Assert.Equal(1, _requests);
    }

    [Fact]
    public async Task AFileAlreadyThere_IsNotDownloadedAgain()
    {
        Existing("Show-OP1__50.mp3");

        var result = await Download(Downloader(Ffmpeg()));

        Assert.Equal(DownloadResult.AlreadyThere, result);
        Assert.Equal(0, _requests);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound, false, Link)]
    [InlineData(HttpStatusCode.OK, true, Link)]
    [InlineData(HttpStatusCode.OK, false, "https://elsewhere.test/Show-OP1.ogg")]
    public async Task AFailedDownload_LeavesNoFile(HttpStatusCode status, bool ffmpegFails, string link)
    {
        var result = await Download(Downloader(Ffmpeg(ffmpegFails), status), link);

        Assert.Equal(DownloadResult.Failed, result);
        Assert.Empty(Music());
    }

    // The folder was renamed since the library was read: writing there would bring the old one back.
    [Fact]
    public async Task AFolderThatIsGone_IsNotRecreated()
    {
        var folder = Path.Combine(_root, "Renamed");
        var item = new Movie { Id = Guid.NewGuid(), Name = "Show", Path = Path.Combine(folder, "Show.mkv") };

        var result = await Downloader(Ffmpeg()).Download(MediaType.Audio, Link, item, Path.Combine("theme-music", "Show-OP1__50.mp3"), 0.5);

        Assert.Equal(DownloadResult.Failed, result);
        Assert.False(Directory.Exists(folder));
        Assert.Equal(0, _requests);
    }

    [Fact]
    public async Task ACancelledRun_IsNotReportedAsAFailure()
    {
        using var run = new CancellationTokenSource();
        var downloader = Downloader(Ffmpeg(), onRequest: run.Cancel);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await Download(downloader, token: run.Token));

        Assert.Empty(Music());
    }

    // The volume changed: the file of the old volume goes, what the selection does not cover stays.
    [Fact]
    public async Task WithoutForcedSync_OnlyTheOtherVolumeIsRemoved()
    {
        Existing("Show-OP1__30.mp3", "Show-OP9__50.mp3", "theme.mp3");

        var report = await Handle(Downloader(Ffmpeg()), FetchType.Single, forceSync: false);

        Assert.Equal(["Show-OP1__50.mp3", "Show-OP9__50.mp3", "theme.mp3"], Music());
        Assert.Equal((1, 1, 0), Counts(report));
    }

    [Fact]
    public async Task WithForcedSync_TheFilesOutsideTheSelectionGoToo_ButNeverTheUsersOwn()
    {
        Existing("Show-OP1__30.mp3", "Show-OP9__50.mp3", "theme.mp3");

        var report = await Handle(Downloader(Ffmpeg()), FetchType.Single, forceSync: true);

        Assert.Equal(["Show-OP1__50.mp3", "theme.mp3"], Music());
        Assert.Equal((1, 2, 0), Counts(report));
    }

    [Fact]
    public async Task AFailedDownload_CostsNoExistingTheme()
    {
        Existing("Show-OP1__30.mp3", "Show-OP9__50.mp3", "theme.mp3");

        var report = await Handle(Downloader(Ffmpeg(fails: true)), FetchType.Single, forceSync: true);

        Assert.Equal(["Show-OP1__30.mp3", "Show-OP9__50.mp3", "theme.mp3"], Music());
        Assert.Equal((0, 0, 1), Counts(report));
        Assert.Equal(MissingReason.DownloadFailed, report.ToSummary(false).Reasons[_item.Id]);
    }

    [Theory]
    [InlineData(false, 3)]
    [InlineData(true, 1)]
    public async Task ASelectionOfNone_ClearsThePluginFiles_OnlyWithForcedSync(bool forceSync, int left)
    {
        Existing("Show-OP1__50.mp3", "Show-OP9__50.mp3", "theme.mp3");

        await Handle(Downloader(Ffmpeg()), FetchType.None, forceSync);

        Assert.Equal(left, Music().Length);
        Assert.Contains("theme.mp3", Music());
        Assert.Equal(0, _requests);
    }

    // No theme to take is not "everything is there": nothing may go, even with forced sync.
    [Fact]
    public async Task AnAnimeWithoutUsableTheme_CostsNoExistingTheme()
    {
        Existing("Show-OP1__30.mp3", "Show-OP9__50.mp3", "theme.mp3");
        var configuration = new PluginConfiguration { ForceSync = true };
        configuration.AudioSettings.FetchType = FetchType.Single;
        configuration.VideoSettings.FetchType = FetchType.None;

        await Downloader(Ffmpeg()).HandleAsync(_item, new Anime(1, "Show", "show", 2020, [], []), configuration, new RunReport(), CancellationToken.None);

        Assert.Equal(["Show-OP1__30.mp3", "Show-OP9__50.mp3", "theme.mp3"], Music());
    }

    // "All themes" with one download failing: the old volume goes only for the theme that was replaced.
    [Fact]
    public async Task APartialDownload_RemovesOnlyTheOldVolumeOfWhatWasReplaced()
    {
        Existing("Show-OP1__30.mp3", "Show-OP2__30.mp3");
        var configuration = new PluginConfiguration { ForceSync = true };
        configuration.AudioSettings.FetchType = FetchType.All;
        configuration.AudioSettings.Volume = 0.5;
        configuration.VideoSettings.FetchType = FetchType.None;
        var anime = new Anime(1, "Show", "show", 2020, [], [Theme(1), Theme(2)]);

        await Downloader(Ffmpeg(), missing: "OP2").HandleAsync(_item, anime, configuration, new RunReport(), CancellationToken.None);

        Assert.Equal(["Show-OP1__50.mp3", "Show-OP2__30.mp3"], Music());
    }

    // "One per title" and a media processed again for its missing video: the music it already had, the user's own
    // or one of the plugin, gets no second one next to it.
    [Theory]
    [InlineData("theme.mp3")]
    [InlineData("Show-OP9__50.mp3")]
    public async Task OnePerTitle_AddsNothingToATypeThatHasATheme(string existing)
    {
        Existing(existing);

        var report = await HandleBoth(FetchType.Single);

        Assert.Equal([existing], Music());
        Assert.Equal(["Show-OP1__0.webm"], Videos());
        Assert.Equal((1, 0, 0), Counts(report));
    }

    [Theory]
    [InlineData("backdrop.webm")]
    [InlineData("Show-OP9__0.webm")]
    public async Task OnePerTitle_AddsNoSecondVideo(string existing)
    {
        var directory = Directory.CreateDirectory(Path.Combine(_root, "backdrops")).FullName;
        await File.WriteAllTextAsync(Path.Combine(directory, existing), "old");

        await HandleBoth(FetchType.Single);

        Assert.Equal([existing], Videos());
        Assert.Equal(["Show-OP1__50.mp3"], Music());
    }

    // A theme.mp3 beside the media is in no theme folder: only Jellyfin knows it is a theme song.
    [Fact]
    public async Task OnePerTitle_AddsNothingNextToAThemeKnownToJellyfinAlone()
    {
        var library = DispatchProxy.Create<ILibraryManager, OwnThemeSong>();
        BaseItem.LibraryManager = library;
        Assert.Single(_item.GetThemeSongs());

        await HandleBoth(FetchType.Single);

        Assert.Empty(Music());
        Assert.Equal(["Show-OP1__0.webm"], Videos());
    }

    // The volume changed: the plugin's file is replaced, even when the theme now chosen is another one.
    [Fact]
    public async Task OnePerTitle_StillReplacesAThemeAtAnotherVolume()
    {
        Existing("Show-OP9__30.mp3", "theme.mp3");

        await Handle(Downloader(Ffmpeg()), FetchType.Single, forceSync: false);

        Assert.Equal(["Show-OP1__50.mp3", "theme.mp3"], Music());
    }

    [Fact]
    public async Task AllThemes_StillCompleteWhatIsThere()
    {
        Existing("Show-OP9__50.mp3");

        await Handle(Downloader(Ffmpeg()), FetchType.All, forceSync: false);

        Assert.Equal(["Show-OP1__50.mp3", "Show-OP9__50.mp3"], Music());
    }

    private async Task<RunReport> HandleBoth(FetchType fetchType)
    {
        var configuration = new PluginConfiguration();
        configuration.AudioSettings.FetchType = fetchType;
        configuration.AudioSettings.Volume = 0.5;
        configuration.VideoSettings.FetchType = fetchType;
        configuration.VideoSettings.Volume = 0;
        var report = new RunReport();

        await Downloader(Ffmpeg()).HandleAsync(_item, new Anime(1, "Show", "show", 2020, [], [Theme(1)]), configuration, report, CancellationToken.None);
        return report;
    }

    private string[] Videos()
    {
        var directory = Path.Combine(_root, "backdrops");
        return Directory.Exists(directory)
            ? Directory.GetFiles(directory).Select(it => Path.GetFileName(it)).Order(StringComparer.Ordinal).ToArray()
            : [];
    }

    private static AnimeTheme Theme(int number)
    {
        var audio = new Audio("Show-OP" + number, $"https://a.animethemes.moe/Show-OP{number}.ogg");
        var video = new Models.Video(number, "Show-OP" + number, VideoSource.BD, OverlapType.None, $"https://v.animethemes.moe/Show-OP{number}.webm", true, audio);
        return new AnimeTheme(number, ThemeType.OP, null, null, "OP" + number, [new AnimeThemeEntry(number, 1, false, false, [video])]);
    }

    private static (int Added, int Removed, int Failed) Counts(RunReport report)
    {
        var summary = report.ToSummary(false);
        return (summary.Added, report.Removed, summary.Failed);
    }

    private async Task<RunReport> Handle(AnimeThemesDownloader downloader, FetchType fetchType, bool forceSync)
    {
        var configuration = new PluginConfiguration { ForceSync = forceSync };
        configuration.AudioSettings.FetchType = fetchType;
        configuration.AudioSettings.Volume = 0.5;
        configuration.VideoSettings.FetchType = FetchType.None;

        var audio = new Audio("Show-OP1", Link);
        var video = new Models.Video(1, "Show-OP1", VideoSource.BD, OverlapType.None, "https://v.animethemes.moe/Show-OP1.webm", true, audio);
        var theme = new AnimeTheme(1, ThemeType.OP, null, null, "OP1", [new AnimeThemeEntry(1, 1, false, false, [video])]);
        var report = new RunReport();

        await downloader.HandleAsync(_item, new Anime(1, "Show", "show", 2020, [], [theme]), configuration, report, CancellationToken.None);
        return report;
    }

    private ValueTask<DownloadResult> Download(AnimeThemesDownloader downloader, string link = Link, CancellationToken token = default)
        => downloader.Download(MediaType.Audio, link, _item, Path.Combine("theme-music", "Show-OP1__50.mp3"), 0.5, token);

    private AnimeThemesDownloader Downloader(string ffmpeg, HttpStatusCode status = HttpStatusCode.OK, Action? onRequest = null, string? missing = null)
    {
        var encoder = DispatchProxy.Create<IMediaEncoder, Encoder>();
        ((Encoder)(object)encoder).Executable = ffmpeg;
        var handler = new Handler(request =>
        {
            _requests++;
            onRequest?.Invoke();
            var gone = missing is not null && request.RequestUri!.AbsoluteUri.Contains(missing, StringComparison.Ordinal);
            return new HttpResponseMessage(gone ? HttpStatusCode.NotFound : status) { Content = new StringContent("audio") };
        });
        return new AnimeThemesDownloader(encoder, BaseItem.LibraryManager, new Factory(handler), NullLogger<AnimeThemesDownloader>.Instance);
    }

    // Writes its last argument, the output of ffmpeg, then ends well or not.
    private string Ffmpeg(bool fails = false)
    {
        var code = fails ? 1 : 0;
        if (OperatingSystem.IsWindows())
        {
            var script = Path.Combine(_root, $"ffmpeg{code}.cmd");
            File.WriteAllText(script, $"@echo off\r\n:next\r\nif \"%~2\"==\"\" goto write\r\nshift\r\ngoto next\r\n:write\r\necho theme> \"%~1\"\r\nexit /b {code}\r\n");
            return script;
        }

        var shell = Path.Combine(_root, $"ffmpeg{code}.sh");
        File.WriteAllText(shell, $"#!/bin/sh\nfor last; do :; done\necho theme > \"$last\"\nexit {code}\n");
        File.SetUnixFileMode(shell, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return shell;
    }

    private void Existing(params string[] names)
    {
        var directory = Directory.CreateDirectory(Path.Combine(_root, "theme-music")).FullName;
        foreach (var name in names)
        {
            File.WriteAllText(Path.Combine(directory, name), "old");
        }
    }

    // Every file of the folder, so that a leftover ".part" shows too.
    private string[] Music()
    {
        var directory = Path.Combine(_root, "theme-music");
        return Directory.Exists(directory)
            ? Directory.GetFiles(directory).Select(it => Path.GetFileName(it)).Order(StringComparer.Ordinal).ToArray()
            : [];
    }

    public class Encoder : DispatchProxy
    {
        public string Executable { get; set; } = string.Empty;

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
            => targetMethod?.Name == "get_EncoderPath" ? Executable : throw new NotSupportedException(targetMethod?.Name);
    }

    // A library that holds one theme song for any item, and nothing else.
    public class OwnThemeSong : Quiet
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
            => targetMethod!.Name switch
            {
                nameof(ILibraryManager.GetItemList) => new List<BaseItem> { new MediaBrowser.Controller.Entities.Audio.Audio { Id = Guid.NewGuid(), ExtraType = MediaBrowser.Model.Entities.ExtraType.ThemeSong, Path = "theme.mp3" } },

                // GetThemeSongs sorts what it reads.
                nameof(ILibraryManager.Sort) => args![0],
                _ => base.Invoke(targetMethod, args),
            };
    }

    // A service of Jellyfin that has nothing: empty lists, finished tasks.
    public class Quiet : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            var type = targetMethod!.ReturnType;
            if (type == typeof(void))
            {
                return null;
            }

            if (typeof(Task).IsAssignableFrom(type))
            {
                return type.IsGenericType
                    ? typeof(Task).GetMethod(nameof(Task.FromResult))!.MakeGenericMethod(type.GenericTypeArguments).Invoke(null, [Default(type.GenericTypeArguments[0])])
                    : Task.CompletedTask;
            }

            return Default(type);
        }

        private static object? Default(Type type)
        {
            if (type.IsValueType)
            {
                return Activator.CreateInstance(type);
            }

            if (type.IsArray)
            {
                return Array.CreateInstance(type.GetElementType()!, 0);
            }

            return type.IsInterface && type.IsGenericType
                ? Array.CreateInstance(type.GenericTypeArguments[0], 0)
                : null;
        }
    }

    private sealed class Factory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, false) { BaseAddress = new Uri("https://api.animethemes.moe") };
    }

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = answer(request);
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(response);
        }
    }
}
