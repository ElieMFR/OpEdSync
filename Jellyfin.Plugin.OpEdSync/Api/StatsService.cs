using System;
using System.Collections.Generic;
using System.Linq;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.OpEdSync.Reports;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Plugins;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.OpEdSync.Api;

/// <summary>
/// Computes the figures of the configuration page and keeps them for a few minutes: going through every theme of
/// the selected libraries takes about a second on a real library, too slow to redo on every page view.
/// The cache is dropped when a run ends or the settings change.
/// </summary>
public sealed class StatsService
{
    // The list of items without theme is for display only; a few hundred is plenty.
    private const int MaxMissingListed = 500;

    private static readonly TimeSpan CacheDuration = TimeSpan.FromMinutes(5);

    private readonly LibrarySelector _librarySelector;
    private readonly ILibraryManager _libraryManager;
    private readonly RunSummaryStore _summaryStore;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly object _lock = new();
    private readonly object _computeLock = new();
    private StatsResponse? _cached;
    private int _invalidations;
    private bool _subscribed;

    /// <summary>
    /// Initializes a new instance of the <see cref="StatsService"/> class.
    /// </summary>
    /// <param name="librarySelector">Library selector.</param>
    /// <param name="libraryManager">Library manager.</param>
    /// <param name="summaryStore">Store of the last run summary.</param>
    /// <param name="scopeFactory">Scope factory, for the scoped downloader.</param>
    public StatsService(LibrarySelector librarySelector, ILibraryManager libraryManager, RunSummaryStore summaryStore, IServiceScopeFactory scopeFactory)
    {
        _librarySelector = librarySelector;
        _libraryManager = libraryManager;
        _summaryStore = summaryStore;
        _scopeFactory = scopeFactory;
    }

    /// <summary>
    /// Drops the cached figures.
    /// </summary>
    public void Invalidate()
    {
        lock (_lock)
        {
            _cached = null;
            _invalidations++;
        }
    }

    /// <summary>
    /// Gets the figures, from the cache when they are recent enough.
    /// </summary>
    /// <param name="refresh">Whether to ignore the cache.</param>
    /// <returns>The statistics.</returns>
    public StatsResponse Get(bool refresh = false)
    {
        SubscribeToConfigurationChanges();

        return GetOrCompute(refresh, Compute);
    }

    internal StatsResponse GetOrCompute(bool refresh, Func<StatsResponse> compute)
    {
        var asked = DateTime.UtcNow;

        // One computation at a time: a second page view waits for the first one and reuses its figures.
        lock (_computeLock)
        {
            int invalidations;
            lock (_lock)
            {
                if (_cached is not null && (refresh ? _cached.ComputedUtc >= asked : DateTime.UtcNow - _cached.ComputedUtc < CacheDuration))
                {
                    return _cached;
                }

                invalidations = _invalidations;
            }

            var computed = compute();
            lock (_lock)
            {
                // Dropped while being computed: these figures may predate the change, the next request computes again.
                if (invalidations == _invalidations)
                {
                    _cached = computed;
                }
            }

            return computed;
        }
    }

    private void SubscribeToConfigurationChanges()
    {
        if (_subscribed || Plugin.Instance is not { } plugin)
        {
            return;
        }

        _subscribed = true;
        plugin.ConfigurationChanged += OnConfigurationChanged;
    }

    private void OnConfigurationChanged(object? sender, BasePluginConfiguration e) => Invalidate();

    private StatsResponse Compute()
    {
        var computedUtc = DateTime.UtcNow;
        var configuration = Plugin.Instance!.Configuration;
        var summary = _summaryStore.Load();

        var libraries = _librarySelector.GetAllLibraries()
            .Select(it => new LibraryInfo
            {
                Id = it.Id,
                Name = it.Name,
                Included = _librarySelector.IsIncluded(it, configuration),
                ItemCount = CountItems(it),
                CollectionType = (it as CollectionFolder)?.CollectionType?.ToString() ?? string.Empty,
            })
            .OrderBy(it => it.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();

        var response = new StatsResponse { Libraries = libraries, ComputedUtc = computedUtc };
        var reasons = Enum.GetValues<MissingReason>().ToDictionary(it => it.ToString(), _ => 0);
        var missing = new List<MissingItem>();

        using var scope = _scopeFactory.CreateScope();
        var downloader = scope.ServiceProvider.GetRequiredService<AnimeThemesDownloader>();

        foreach (var item in _librarySelector.GetItems(configuration))
        {
            response.Total++;
            var songs = item.GetThemeSongs();
            if (songs.Count > 0 || item.GetThemeVideos().Count > 0)
            {
                response.WithTheme++;
                if (IsFromPlugin(songs, item.GetThemeVideos()))
                {
                    response.FromPlugin++;
                }

                continue;
            }

            var reason = ClassifyMissing(item, () => downloader.HasAnyId(item, configuration), summary);

            reasons[reason.ToString()]++;
            if (missing.Count < MaxMissingListed)
            {
                missing.Add(new MissingItem { Name = item.Name, Year = item.ProductionYear, Reason = reason.ToString() });
            }
        }

        response.Reasons = reasons;
        response.Missing = missing.OrderBy(it => it.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
        response.LastRun = summary is null ? null : new LastRunInfo
        {
            EndedUtc = summary.EndedUtc,
            Cancelled = summary.Cancelled,
            Crashed = summary.Crashed,
            Added = summary.Added,
            Failed = summary.Failed,
        };

        return response;
    }

    /// <summary>
    /// Tells why an item has no theme, for the configuration page.
    /// </summary>
    /// <param name="item">Item without theme.</param>
    /// <param name="hasAnyId">Whether the item (or one of its seasons) has an ID; only asked when needed.</param>
    /// <param name="lastRun">Summary of the last run, if any.</param>
    /// <returns>The reason.</returns>
    public static MissingReason ClassifyMissing(BaseItem item, Func<bool> hasAnyId, RunSummary? lastRun)
    {
        ArgumentNullException.ThrowIfNull(item);
        ArgumentNullException.ThrowIfNull(hasAnyId);

        if (!AnimeThemesDownloader.HasOwnThemeFolder(item))
        {
            return MissingReason.SharedFolder;
        }

        return !hasAnyId()
            ? MissingReason.NoId
            : AfterNoId(lastRun?.Reasons.GetValueOrDefault(item.Id, MissingReason.NotAnalysed) ?? MissingReason.NotAnalysed);
    }

    // Theme songs and theme videos alike: an item with only a plugin video still comes from the plugin.
    internal static bool IsFromPlugin(IEnumerable<BaseItem> songs, IEnumerable<BaseItem> videos)
        => songs.Concat(videos).Any(it => it.Path is not null && ThemeFileRules.IsPluginFile(it.Path));

    // The last run may have said "no ID" before one was added: that reason no longer holds.
    private static MissingReason AfterNoId(MissingReason reason)
        => reason == MissingReason.NoId ? MissingReason.NotAnalysed : reason;

    // Only the number is asked for: loading every item of a large film library took seconds.
    private int CountItems(BaseItem library)
        => _libraryManager.GetItemsResult(new InternalItemsQuery
        {
            IncludeItemTypes = [BaseItemKind.Series, BaseItemKind.Movie],
            IsVirtualItem = false,
            Recursive = true,
            ParentId = library.Id,
            Limit = 0,
            EnableTotalRecordCount = true,
        }).TotalRecordCount;
}
