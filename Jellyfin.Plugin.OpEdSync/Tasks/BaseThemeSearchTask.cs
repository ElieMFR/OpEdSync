using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.OpEdSync.Api;
using Jellyfin.Plugin.OpEdSync.Reports;
using MediaBrowser.Controller.Entities;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.OpEdSync.Tasks;

/// <summary>
/// Base class for search tasks.
/// </summary>
public abstract class BaseThemeSearchTask
{
    private const int ChunkSize = 50;

    // Share of the progress bar given to the AnimeThemes lookups; the downloads get the rest.
    private const double LookupShare = 20;

    private readonly ILogger _logger;
    private readonly AnimeThemesDownloader _downloader;
    private readonly LibrarySelector _librarySelector;
    private readonly RunSummaryStore _summaryStore;
    private readonly StatsService _statsService;

    /// <summary>
    /// Initializes a new instance of the <see cref="BaseThemeSearchTask"/> class.
    /// </summary>
    /// <param name="librarySelector">Library selector.</param>
    /// <param name="downloader">Downloader.</param>
    /// <param name="summaryStore">Store for the summary of the run.</param>
    /// <param name="statsService">Statistics of the configuration page, refreshed after the run.</param>
    /// <param name="logger">Logger.</param>
    protected BaseThemeSearchTask(LibrarySelector librarySelector, AnimeThemesDownloader downloader, RunSummaryStore summaryStore, StatsService statsService, ILogger logger)
    {
        _statsService = statsService;
        _librarySelector = librarySelector;
        _downloader = downloader;
        _summaryStore = summaryStore;
        _logger = logger;
    }

    /// <summary>
    /// Processes all relevant items and calls a callback function.
    /// </summary>
    /// <param name="progress">Progress indicator.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A task that runs until the process is done.</returns>
    protected async Task FindAndProcessAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(progress);

        _logger.LogInformation("Starting theme search");
        var configuration = Plugin.Instance!.Configuration;
        var report = new RunReport();
        Exception? ended = null;

        try
        {
            var items = _librarySelector.GetItems(configuration);
            if (items.Count == 0)
            {
                _logger.LogInformation("No applicable items found -- aborting");
                return;
            }

            var candidates = SelectCandidates(items, it => _downloader.ShouldUpdate(it, configuration), report, _logger);
            report.Candidates = candidates.Count;

            // Look the anime up in chunks; report progress so the bar does not sit at 0 % meanwhile.
            var chunks = candidates.Chunk(ChunkSize).ToList();
            var itemsWithAnime = new System.Collections.Generic.List<Models.ItemWithAnime>();
            for (int i = 0; i < chunks.Count; i++)
            {
                await foreach (var resolved in _downloader.ResolveItems(chunks[i], configuration, report, cancellationToken).ConfigureAwait(false))
                {
                    itemsWithAnime.Add(resolved);
                }

                progress.Report((i + 1) / (double)chunks.Count * LookupShare);
            }

            report.Matched = itemsWithAnime.Count;

            int counter = 0;
            int count = Math.Max(itemsWithAnime.Count, 1);
            var options = new ParallelOptions
            {
                CancellationToken = cancellationToken,

                // 0 would make ParallelOptions throw on every run.
                MaxDegreeOfParallelism = ThemeFileRules.ClampParallelism(configuration.DegreeOfParallelism),
            };

            await Parallel.ForEachAsync(itemsWithAnime, options, async (item, ct) =>
            {
                await ProcessItemAsync(item.Item, () => _downloader.HandleAsync(item.Item, item.Anime.First(), configuration, report, ct), report, _logger, ct).ConfigureAwait(false);

                var done = Interlocked.Increment(ref counter);
                progress.Report(LookupShare + (done / (double)count * (100 - LookupShare)));
            }).ConfigureAwait(false);

            _logger.LogInformation(
                "Ending theme search: {Matched} matched, {Added} added, {Removed} removed, {Failed} failed",
                report.Matched,
                report.Added,
                report.Removed,
                report.Failed);
        }
        catch (Exception e)
        {
            ended = e;
            throw;
        }
        finally
        {
            var (cancelled, crashed) = EndOf(ended);
            _summaryStore.Save(report.ToSummary(cancelled, crashed));
            _statsService.Invalidate();
        }
    }

    /// <summary>
    /// Keeps the items to work on.
    /// </summary>
    /// <param name="items">Items of the selected libraries.</param>
    /// <param name="shouldUpdate">Tells whether an item has to be processed.</param>
    /// <param name="report">Report of the run.</param>
    /// <param name="logger">Logger.</param>
    /// <returns>The candidates.</returns>
    internal static List<BaseItem> SelectCandidates(IEnumerable<BaseItem> items, Func<BaseItem, bool> shouldUpdate, RunReport report, ILogger logger)
    {
        var candidates = new List<BaseItem>();
        foreach (var item in items)
        {
            try
            {
                if (shouldUpdate(item))
                {
                    candidates.Add(item);
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // A theme folder that cannot be read must not stop the whole run.
                logger.LogError(e, "[{Id}] Failed to check {Name}", item.Id, item.Name);
                report.CountFailed();
            }
        }

        return candidates;
    }

    /// <summary>
    /// Processes one item of a run.
    /// </summary>
    /// <param name="item">The item.</param>
    /// <param name="process">What to do with it.</param>
    /// <param name="report">Report of the run.</param>
    /// <param name="logger">Logger.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A task that ends with the item.</returns>
    internal static async ValueTask ProcessItemAsync(BaseItem item, Func<ValueTask> process, RunReport report, ILogger logger, CancellationToken cancellationToken)
    {
        try
        {
            await process().ConfigureAwait(false);
        }
        catch (Exception e) when (e is not OperationCanceledException || ThemeFileRules.IsTimeout(e, cancellationToken))
        {
            // One broken item must not stop the others.
            logger.LogError(e, "[{Id}] Failed to process {Name}", item.Id, item.Name);

            // A failed download of this item is already counted: not twice.
            if (!report.HasReason(item.Id, MissingReason.DownloadFailed))
            {
                report.CountFailed();
            }

            report.SetReason(item.Id, MissingReason.DownloadFailed);
        }
    }

    /// <summary>
    /// Tells how a run ended. A run that stopped on an error is not a cancelled one: the page says which.
    /// </summary>
    /// <param name="error">The exception that stopped the run, if any.</param>
    /// <returns>Whether it was cancelled, and whether it crashed.</returns>
    internal static (bool Cancelled, bool Crashed) EndOf(Exception? error)
        => error is null ? (false, false) : error is OperationCanceledException ? (true, false) : (false, true);
}
