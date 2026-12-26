using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.OpEdSync.Api;
using Jellyfin.Plugin.OpEdSync.Configuration;
using Jellyfin.Plugin.OpEdSync.Reports;
using Jellyfin.Plugin.OpEdSync.Tasks;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.IO;
using MediaBrowser.Model.Querying;
using MediaBrowser.Model.Serialization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.OpEdSync.Tests;

// A whole run of the search task, and the figures of the configuration page, on a library of stand-ins.
// Plugin.Instance and the services of BaseItem are static: these tests run alone, and put back what they found.
[CollectionDefinition(nameof(RunAndStatsTests), DisableParallelization = true)]
[Collection(nameof(RunAndStatsTests))]
public sealed class RunAndStatsTests : IDisposable
{
    private static readonly PropertyInfo InstanceProperty = typeof(Plugin).GetProperty(nameof(Plugin.Instance))!;

    private readonly string _root = Directory.CreateTempSubdirectory("opedsync-tests-").FullName;
    private readonly Plugin? _previousPlugin = Plugin.Instance;
    private readonly ILibraryManager _previousLibrary = BaseItem.LibraryManager;
    private readonly IProviderManager _previousProviders = BaseItem.ProviderManager;
    private readonly IFileSystem _previousFileSystem = BaseItem.FileSystem;
    private readonly Library _library;
    private readonly RunSummaryStore _store = new(NullLogger<RunSummaryStore>.Instance);
    private readonly PluginConfiguration _configuration = new() { UseLibraryList = false };

    public RunAndStatsTests()
    {
        var manager = DispatchProxy.Create<ILibraryManager, Library>();
        _library = (Library)(object)manager;
        BaseItem.LibraryManager = manager;
        BaseItem.ProviderManager = DispatchProxy.Create<IProviderManager, DownloadAndRemovalTests.Quiet>();
        BaseItem.FileSystem = DispatchProxy.Create<IFileSystem, DownloadAndRemovalTests.Quiet>();

        var paths = DispatchProxy.Create<IApplicationPaths, RunSummaryStoreTests.Paths>();
        ((RunSummaryStoreTests.Paths)(object)paths).Root = _root;
        var plugin = new Plugin(
            paths,
            DispatchProxy.Create<IXmlSerializer, RunSummaryStoreTests.Paths>(),
            DispatchProxy.Create<IServerConfigurationManager, RunSummaryStoreTests.Paths>());
        typeof(Plugin).GetProperty(nameof(Plugin.Configuration))!.SetValue(plugin, _configuration);
        _configuration.AudioSettings.FetchType = FetchType.Single;
        _configuration.AudioSettings.Volume = 0.5;
        _configuration.VideoSettings.FetchType = FetchType.None;
    }

    public void Dispose()
    {
        InstanceProperty.SetValue(null, _previousPlugin);
        BaseItem.LibraryManager = _previousLibrary;
        BaseItem.ProviderManager = _previousProviders;
        BaseItem.FileSystem = _previousFileSystem;
        Directory.Delete(_root, true);
    }

    [Fact]
    public async Task ARun_DownloadsTheTheme_AndSavesItsSummary()
    {
        var known = Movie("Cowboy Bebop", "23");
        var unknown = Movie("Home video", null);
        _library.Items.AddRange([known, unknown]);
        var progress = new Progress();

        await Task(out _).ExecuteAsync(progress, CancellationToken.None);

        var summary = _store.Load()!;
        Assert.Equal((1, 0, false, false), (summary.Added, summary.Failed, summary.Cancelled, summary.Crashed));
        Assert.Equal(MissingReason.NoId, summary.Reasons[unknown.Id]);
        Assert.False(summary.Reasons.ContainsKey(known.Id));
        Assert.Single(Directory.GetFiles(Path.Combine(known.ContainingFolderPath, "theme-music"), "*.mp3"));
        Assert.Equal(100, progress.Last);
    }

    [Fact]
    public async Task ARunWithoutLibraryItems_StillSavesASummary()
    {
        await Task(out _).ExecuteAsync(new Progress(), CancellationToken.None);

        var summary = _store.Load()!;
        Assert.Equal((0, false, false), (summary.Added, summary.Cancelled, summary.Crashed));
    }

    [Fact]
    public async Task ARunThatBreaks_SaysSoInItsSummary()
    {
        _library.Broken = true;

        await Assert.ThrowsAsync<InvalidOperationException>(() => Task(out _).ExecuteAsync(new Progress(), CancellationToken.None));

        Assert.True(_store.Load()!.Crashed);
        Assert.False(_store.Load()!.Cancelled);
    }

    [Fact]
    public async Task ACancelledRun_SaysSoInItsSummary()
    {
        _library.Items.Add(Movie("Cowboy Bebop", "23"));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Task(out _).ExecuteAsync(new Progress(), new CancellationToken(true)));

        Assert.True(_store.Load()!.Cancelled);
        Assert.False(_store.Load()!.Crashed);
    }

    [Fact]
    public void TheFigures_TellWhyEachItemHasNoTheme()
    {
        var shared = Movie("B shared", "23");
        shared.IsInMixedFolder = true;
        _library.Items.AddRange([Movie("c waiting", "23"), shared, Movie("A nameless", null)]);

        var stats = Stats().Get();

        Assert.Equal((3, 0, 0), (stats.Total, stats.WithTheme, stats.FromPlugin));
        Assert.Equal(["A nameless", "B shared", "c waiting"], stats.Missing.Select(it => it.Name));
        Assert.Equal(1, stats.Reasons[nameof(MissingReason.NoId)]);
        Assert.Equal(1, stats.Reasons[nameof(MissingReason.SharedFolder)]);
        Assert.Equal(1, stats.Reasons[nameof(MissingReason.NotAnalysed)]);
        var library = Assert.Single(stats.Libraries);
        Assert.Equal(("Anime", true, 3), (library.Name, library.Included, library.ItemCount));
        Assert.Null(stats.LastRun);
    }

    [Fact]
    public void TheFigures_ShowTheLastRun()
    {
        _store.Save(new RunSummary { Added = 4, Failed = 1, Crashed = true });

        var run = Stats().Get().LastRun!;

        Assert.Equal((4, 1, false, true), (run.Added, run.Failed, run.Cancelled, run.Crashed));
    }

    [Fact]
    public void TheFigures_AreKept_UntilTheyAreDropped()
    {
        _library.Items.Add(Movie("Show", null));
        var service = Stats();
        var first = service.Get();
        _library.Items.Add(Movie("Other", null));

        Assert.Same(first, service.Get());
        Assert.Equal(2, service.Get(refresh: true).Total);

        _library.Items.Add(Movie("Third", null));
        service.Invalidate();

        Assert.Equal(3, service.Get().Total);
    }

    private Movie Movie(string name, string? aniDb)
    {
        var folder = Directory.CreateDirectory(Path.Combine(_root, name)).FullName;
        var movie = new Movie { Id = Guid.NewGuid(), Name = name, ProductionYear = 1998, Path = Path.Combine(folder, name + ".mkv") };
        if (aniDb is not null)
        {
            movie.ProviderIds["AniDB"] = aniDb;
        }

        return movie;
    }

    private AnimeThemesDownloader Downloader()
    {
        var encoder = DispatchProxy.Create<IMediaEncoder, DownloadAndRemovalTests.Encoder>();
        ((DownloadAndRemovalTests.Encoder)(object)encoder).Executable = Ffmpeg();
        return new AnimeThemesDownloader(encoder, BaseItem.LibraryManager, new Factory(), NullLogger<AnimeThemesDownloader>.Instance);
    }

    private LibrarySelector Selector() => new(BaseItem.LibraryManager, NullLogger<LibrarySelector>.Instance);

    private StatsService Stats()
    {
        var services = new ServiceCollection().AddScoped(_ => Downloader()).BuildServiceProvider();
        return new StatsService(Selector(), BaseItem.LibraryManager, _store, services.GetRequiredService<IServiceScopeFactory>());
    }

    private ScheduledThemeSearchTask Task(out StatsService stats)
    {
        stats = Stats();
        return new ScheduledThemeSearchTask(
            Downloader(),
            Selector(),
            _store,
            stats,
            DispatchProxy.Create<IServerConfigurationManager, RunSummaryStoreTests.Paths>(),
            NullLogger<ScheduledThemeSearchTask>.Instance);
    }

    // Writes its last argument, the output of ffmpeg.
    private string Ffmpeg()
    {
        if (OperatingSystem.IsWindows())
        {
            var script = Path.Combine(_root, "ffmpeg.cmd");
            File.WriteAllText(script, "@echo off\r\n:next\r\nif \"%~2\"==\"\" goto write\r\nshift\r\ngoto next\r\n:write\r\necho theme> \"%~1\"\r\n");
            return script;
        }

        var shell = Path.Combine(_root, "ffmpeg.sh");
        File.WriteAllText(shell, "#!/bin/sh\nfor last; do :; done\necho theme > \"$last\"\n");
        File.SetUnixFileMode(shell, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return shell;
    }

    // One library, "Anime", holding the items of the test.
    public class Library : DispatchProxy
    {
        private readonly Folder _folder = new() { Id = Guid.NewGuid(), Name = "Anime" };

        public List<BaseItem> Items { get; } = [];

        public bool Broken { get; set; }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod!.Name == nameof(ILibraryManager.GetItemList))
            {
                if (Broken)
                {
                    throw new InvalidOperationException("the library cannot be read");
                }

                var kinds = ((InternalItemsQuery)args![0]!).IncludeItemTypes;
                return kinds.Contains(Jellyfin.Data.Enums.BaseItemKind.CollectionFolder) ? new List<BaseItem> { _folder }
                    : kinds.Contains(Jellyfin.Data.Enums.BaseItemKind.Movie) ? Items.ToList()
                    : new List<BaseItem>();
            }

            if (targetMethod.Name == nameof(ILibraryManager.GetItemsResult))
            {
                return new QueryResult<BaseItem> { TotalRecordCount = Items.Count };
            }

            var type = targetMethod.ReturnType;
            if (type == typeof(void))
            {
                return null;
            }

            if (typeof(Task).IsAssignableFrom(type))
            {
                return System.Threading.Tasks.Task.CompletedTask;
            }

            return type.IsValueType ? Activator.CreateInstance(type)
                : type.IsInterface && type.IsGenericType ? Array.CreateInstance(type.GenericTypeArguments[0], 0)
                : null;
        }
    }

    private sealed class Progress : IProgress<double>
    {
        public double Last { get; private set; }

        public void Report(double value) => Last = value;
    }

    // The lookup answers with the three shows of the fixture, every download with a small file.
    private sealed class Factory : HttpMessageHandler, IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(this, false) { BaseAddress = new Uri("https://api.animethemes.moe") };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string body = "audio";
            if (request.Method == HttpMethod.Post)
            {
                using var stream = typeof(RunAndStatsTests).Assembly.GetManifestResourceStream("Jellyfin.Plugin.OpEdSync.Tests.Fixtures.animethemes-lookup-3-shows.json")!;
                using var reader = new StreamReader(stream);
                body = await reader.ReadToEndAsync(cancellationToken);
            }

            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) };
        }
    }
}
