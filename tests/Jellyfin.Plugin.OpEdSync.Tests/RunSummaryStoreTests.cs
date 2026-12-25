using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using Jellyfin.Plugin.OpEdSync.Reports;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Model.Serialization;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Jellyfin.Plugin.OpEdSync.Tests;

// Plugin.Instance is static: these tests run alone, and put back what they found.
[CollectionDefinition(nameof(RunSummaryStoreTests), DisableParallelization = true)]
[Collection(nameof(RunSummaryStoreTests))]
public sealed class RunSummaryStoreTests : IDisposable
{
    private static readonly PropertyInfo InstanceProperty = typeof(Plugin).GetProperty(nameof(Plugin.Instance))!;

    private readonly Plugin? _previous = Plugin.Instance;
    private readonly string _root = Directory.CreateTempSubdirectory("opedsync-tests-").FullName;
    private readonly Warnings _log = new();

    public void Dispose()
    {
        InstanceProperty.SetValue(null, _previous);
        Directory.Delete(_root, true);
    }

    [Fact]
    public void WithoutThePlugin_NothingIsWrittenNorRead()
    {
        InstanceProperty.SetValue(null, null);
        var store = new RunSummaryStore(_log);

        store.Save(new RunSummary { Added = 1 });

        Assert.Null(store.Load());
        Assert.Empty(_log.Exceptions);
    }

    [Fact]
    public void BeforeTheFirstRun_ThereIsNoSummary()
    {
        StartPlugin();

        Assert.Null(new RunSummaryStore(_log).Load());
        Assert.Empty(_log.Exceptions);
    }

    [Fact]
    public void TheLastSummarySaved_IsTheOneLoaded()
    {
        var file = StartPlugin();
        var store = new RunSummaryStore(_log);
        var item = Guid.NewGuid();

        store.Save(new RunSummary { Added = 9 });
        store.Save(new RunSummary
        {
            StartedUtc = new DateTime(2026, 12, 25, 1, 0, 0, DateTimeKind.Utc),
            EndedUtc = new DateTime(2026, 12, 25, 1, 5, 0, DateTimeKind.Utc),
            Cancelled = true,
            Crashed = true,
            Added = 3,
            Failed = 2,
            Reasons = new Dictionary<Guid, MissingReason> { [item] = MissingReason.DownloadFailed },
        });
        var loaded = store.Load()!;

        Assert.Equal(new DateTime(2026, 12, 25, 1, 0, 0, DateTimeKind.Utc), loaded.StartedUtc);
        Assert.Equal(new DateTime(2026, 12, 25, 1, 5, 0, DateTimeKind.Utc), loaded.EndedUtc);
        Assert.True(loaded.Cancelled);
        Assert.True(loaded.Crashed);
        Assert.Equal(3, loaded.Added);
        Assert.Equal(2, loaded.Failed);
        Assert.Equal(MissingReason.DownloadFailed, loaded.Reasons[item]);

        // By name, so that a new reason inserted in the list does not change what an older file says.
        Assert.Contains("\"DownloadFailed\"", File.ReadAllText(file), StringComparison.Ordinal);
        Assert.False(File.Exists(file + ".tmp"));
    }

    [Fact]
    public void AnUnreadableSummary_IsIgnoredWithAWarning()
    {
        var file = StartPlugin();
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, "{ \"Added\": ");

        Assert.Null(new RunSummaryStore(_log).Load());
        Assert.Single(_log.Exceptions);
    }

    [Fact]
    public void ASummaryThatCannotBeWritten_DoesNotStopTheRun()
    {
        // A file sits where the data folder should be.
        var file = StartPlugin();
        File.WriteAllText(Path.GetDirectoryName(file)!, string.Empty);

        new RunSummaryStore(_log).Save(new RunSummary());

        Assert.IsAssignableFrom<IOException>(Assert.Single(_log.Exceptions));
    }

    // Starts a plugin whose folders are in the temporary directory, and gives the path of its summary.
    private string StartPlugin()
    {
        var paths = DispatchProxy.Create<IApplicationPaths, Paths>();
        ((Paths)(object)paths).Root = _root;

        var plugin = new Plugin(paths, DispatchProxy.Create<IXmlSerializer, Paths>(), DispatchProxy.Create<IServerConfigurationManager, Paths>());
        Assert.StartsWith(_root, plugin.DataFolderPath, StringComparison.Ordinal);
        return Path.Combine(plugin.DataFolderPath, "last-run.json");
    }

    public class Paths : DispatchProxy
    {
        public string Root { get; set; } = string.Empty;

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
            => targetMethod?.ReturnType == typeof(string) ? Root : null;
    }

    private sealed class Warnings : ILogger<RunSummaryStore>
    {
        public List<Exception?> Exceptions { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull
            => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Exceptions.Add(exception);
    }
}
