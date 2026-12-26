using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.OpEdSync.Configuration;
using Jellyfin.Plugin.OpEdSync.Exceptions;
using Jellyfin.Plugin.OpEdSync.Models;
using Jellyfin.Plugin.OpEdSync.Reports;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging;
using MediaType = Jellyfin.Plugin.OpEdSync.Models.MediaType;
using Video = Jellyfin.Plugin.OpEdSync.Models.Video;

namespace Jellyfin.Plugin.OpEdSync;

/// <summary>
/// Class that is responsible for downloading themes.
/// </summary>
public class AnimeThemesDownloader
{
    private const string ThemeMusicDirectory = "theme-music";
    private const string ThemeVideoDirectory = "backdrops";

    // A theme is a few megabytes: past this, the connection is stuck and the next item should get its turn.
    private static readonly TimeSpan DownloadTimeout = TimeSpan.FromMinutes(10);

    // The heaviest themes (1080p) weigh tens of megabytes: past this, the link is not a theme.
    internal const long MaxDownloadBytes = 300L * 1024 * 1024;

    // Providers in order of preference: Jellyfin provider key -> AnimeThemes site name.
    private static readonly (string ProviderKey, string Site)[] SupportedProviders =
    [
        ("AniDB", Sites.ANIDB),
        ("MyAnimeList", Sites.MYANIMELIST),
        ("AniList", Sites.ANILIST),
    ];

    private readonly IHttpClientFactory _clientFactory;
    private readonly AnimeThemesApi _api;
    private readonly ILogger<AnimeThemesDownloader> _logger;
    private readonly IMediaEncoder _mediaEncoder;
    private readonly ILibraryManager _libraryManager;

    /// <summary>
    /// Initializes a new instance of the <see cref="AnimeThemesDownloader"/> class.
    /// </summary>
    /// <param name="mediaEncoder">Media Encoder to convert OGG files.</param>
    /// <param name="libraryManager">Library manager, used to find the seasons of a series.</param>
    /// <param name="clientFactory">Client factory.</param>
    /// <param name="logger">Logger.</param>
    public AnimeThemesDownloader(IMediaEncoder mediaEncoder, ILibraryManager libraryManager, IHttpClientFactory clientFactory, ILogger<AnimeThemesDownloader> logger)
    {
        _mediaEncoder = mediaEncoder;
        _libraryManager = libraryManager;
        _logger = logger;
        _clientFactory = clientFactory;
        _api = new AnimeThemesApi(clientFactory, logger);
    }

    /// <summary>
    /// Checks if this item should be processed.
    /// </summary>
    /// <param name="item">Item to check.</param>
    /// <param name="configuration">Plugin configuration.</param>
    /// <returns>Whether item should be processed.</returns>
    public bool ShouldUpdate(BaseItem item, PluginConfiguration configuration)
    {
        return IsSupportedKind(item)
               && (configuration.ForceSync || !IsSatisfied(item, configuration) || HasOutdatedVolume(item, configuration));
    }

    /// <summary>
    /// Resolves a list of BaseItems to a list of BaseItems with their corresponding anime object.
    /// </summary>
    /// <param name="items">Chunk of items.</param>
    /// <param name="configuration">Plugin configuration to do some pre-filtering.</param>
    /// <param name="report">Report of the run, told why unresolved items stay without theme.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A filtered list of items to be processed with their corresponding anime.</returns>
    public async IAsyncEnumerable<ItemWithAnime> ResolveItems(BaseItem[] items, PluginConfiguration configuration, RunReport report, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(report);

        var withCandidates = items
            .Where(IsSupportedKind)
            .Select(it => (Item: it, Candidates: GetCandidates(it, configuration)))
            .ToList();

        foreach (var (item, _) in withCandidates.Where(it => it.Candidates.Count == 0))
        {
            report.SetReason(item.Id, MissingReason.NoId);
        }

        var pending = withCandidates
            .Where(it => it.Candidates.Count > 0)
            .ToDictionary(it => it.Item, it => it.Candidates);

        // Round N tries the N-th candidate of every item that is still unresolved.
        for (int round = 0; pending.Count > 0; round++)
        {
            var active = pending.Where(it => it.Value.Count > round).ToList();
            if (active.Count == 0)
            {
                break;
            }

            foreach (var siteGroup in active.GroupBy(it => it.Value[round].Site))
            {
                var itemsById = siteGroup
                    .GroupBy(it => it.Value[round].Id, it => it.Key)
                    .ToDictionary(it => it.Key, it => it.ToList());

                Dictionary<int, Anime[]> animeById;
                var refused = new HashSet<int>();
                try
                {
                    animeById = await _api.FindByExternalId(siteGroup.Key, itemsById.Keys, refused, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception e) when (e is HttpRequestException or JsonException || ThemeFileRules.IsTimeout(e, cancellationToken))
                {
                    // Don't let a failing lookup (or a maintenance page instead of JSON) abort the whole run; the next run will retry.
                    _logger.LogError(e, "Lookup on {Site} failed", siteGroup.Key);
                    // Not tried again with the next ID this run: an older season (or another site) would give the item
                    // the theme of something else. It stays as it is until the next run.
                    foreach (var item in itemsById.Values.SelectMany(it => it))
                    {
                        report.SetReason(item.Id, MissingReason.LookupFailed);
                        pending.Remove(item);
                    }

                    continue;
                }

                // An ID the API refused alone is not an unknown one: the next candidate (an older season, another site)
                // would give the item the theme of something else. Like a failed lookup, it stays as it is until the next run.
                foreach (var item in refused.SelectMany(id => itemsById.GetValueOrDefault(id) ?? []))
                {
                    report.SetReason(item.Id, MissingReason.LookupFailed);
                    pending.Remove(item);
                }

                foreach (var entry in animeById.Where(it => !refused.Contains(it.Key)))
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    // A season can be listed before any video is uploaded; treat it as not found so the
                    // previous season (or the series) is tried instead.
                    var animeWithVideos = entry.Value.Where(HasVideos).ToArray();
                    if (animeWithVideos.Length == 0)
                    {
                        if (entry.Value.Length > 0)
                        {
                            foreach (var item in itemsById[entry.Key])
                            {
                                report.SetReason(item.Id, MissingReason.NoVideo);
                            }
                        }

                        continue;
                    }

                    // The same ID may be shared by several items (e.g. the same show in two libraries).
                    foreach (var item in itemsById[entry.Key])
                    {
                        var year = pending[item][round].Year;
                        var matches = configuration.CheckYear
                            ? animeWithVideos.Where(it => YearMatches(it.Year, year)).ToArray()
                            : animeWithVideos;

                        if (matches.Length == 0)
                        {
                            // Metadata providers sometimes attach the ID of an unrelated anime; a release year
                            // that is way off is the cheapest tell.
                            _logger.LogInformation(
                                "[{Id}] Ignoring {Anime} for {Name}: year {AnimeYear} does not match {Year}",
                                item.Id,
                                animeWithVideos[0].Name,
                                item.Name,
                                animeWithVideos[0].Year,
                                year);
                            report.SetReason(item.Id, MissingReason.YearMismatch);
                            continue;
                        }

                        // A season whose themes are all filtered out (overlap, credits, OP/ED) would leave the
                        // item without a theme; try the previous season (or the series) instead.
                        var usable = ByYearProximity(matches.Where(it => HasUsableThemes(it, configuration)), year).ToArray();
                        if (usable.Length == 0)
                        {
                            _logger.LogInformation(
                                "[{Id}] Ignoring {Anime} for {Name}: no theme passes the current filters",
                                item.Id,
                                matches[0].Name,
                                item.Name);
                            report.SetReason(item.Id, MissingReason.Filtered);
                            continue;
                        }

                        pending.Remove(item);
                        report.ClearReason(item.Id);
                        yield return new ItemWithAnime(item, new ReadOnlyCollection<Anime>(usable));
                    }
                }
            }
        }

        // Whatever was not found anywhere: AnimeThemes does not know it (a more precise reason, if any, is kept).
        foreach (var item in pending.Keys)
        {
            report.SetReason(item.Id, MissingReason.NotOnAnimeThemes);
        }
    }

    /// <summary>
    /// Processes an item, downloading its theme if applicable.
    /// </summary>
    /// <param name="item">The DB item to process.</param>
    /// <param name="anime">The anime object belonging to the item.</param>
    /// <param name="configuration">Configuration of the plugin.</param>
    /// <param name="report">Report of the run.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Task that runts until item is done processing.</returns>
    public async ValueTask HandleAsync(BaseItem item, Anime anime, PluginConfiguration configuration, RunReport report, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(item);
        ArgumentNullException.ThrowIfNull(anime);
        ArgumentNullException.ThrowIfNull(report);

        _logger.LogInformation("[{Id}] Attempting to filter theme songs for: {Name} (AnimeThemes={AnimeId}, {AnimeName})", item.Id, item.Name, anime.Id, anime.Name);

        // Process videos
        bool videoChanged = await ProcessMediaType(MediaType.Video, anime, item, configuration.ForceSync, configuration, report, cancellationToken).ConfigureAwait(false);

        // Process audios
        bool audioChanged = await ProcessMediaType(MediaType.Audio, anime, item, configuration.ForceSync, configuration, report, cancellationToken).ConfigureAwait(false);

        // Files written by a run that stopped before the refresh are on disk but unknown to Jellyfin.
        bool unregistered = ThemeFileRules.NeedsRegistration(ListThemeFiles(item, MediaType.Video), item.GetThemeVideos().Count > 0)
                            || ThemeFileRules.NeedsRegistration(ListThemeFiles(item, MediaType.Audio), item.GetThemeSongs().Count > 0);

        if (videoChanged || audioChanged || unregistered)
        {
            _logger.LogInformation("[{Id}] Saving metadata", item.Id);
            await item.RefreshMetadata(cancellationToken).ConfigureAwait(false);
        }
        else
        {
            _logger.LogInformation("[{Id}] Finished without changes", item.Id);
        }
    }

    private async ValueTask<bool> ProcessMediaType(MediaType type, Anime anime, BaseItem item, bool forceSync, PluginConfiguration configuration, RunReport report, CancellationToken cancellationToken = default)
    {
        var settings = type == MediaType.Audio ? configuration.AudioSettings : configuration.VideoSettings;

        // "One per title" adds nothing to a type that had a theme before this run, the user's own or the plugin's: a
        // media is also processed again for the other type. Only forced sync, or a plugin file at another volume,
        // calls for a new file.
        if (!forceSync && settings.FetchType == FetchType.Single)
        {
            var files = ListThemeFiles(item, type);
            var known = type == MediaType.Audio ? item.GetThemeSongs() : item.GetThemeVideos();
            if ((files.Length > 0 || known.Count > 0) && !ThemeFileRules.HasOutdatedVolume(files, settings.Volume))
            {
                return false;
            }
        }

        var distinctThemes = GetUsableThemes(type, anime, settings).DistinctBy(it => it.Theme.Id);

        // Pick themes according to fetch type
        var requiredThemes = PickThemes(settings.FetchType, distinctThemes);

        // Turn them into downloadable links
        var links = ExtractLinks(type, requiredThemes, settings).ToArray();

        bool changesMade = false;
        foreach (var (url, relativePath) in links)
        {
            // Download if needed
            switch (await Download(type, url, item, relativePath, settings.Volume, cancellationToken).ConfigureAwait(false))
            {
                case DownloadResult.Downloaded:
                    report.CountAdded();
                    changesMade = true;
                    break;
                case DownloadResult.Failed:
                    report.CountFailed();
                    report.SetReason(item.Id, MissingReason.DownloadFailed);
                    break;
            }

            // The same theme at another volume (the volume setting changed) is now redundant.
            var target = Path.Combine(item.ContainingFolderPath, relativePath);
            if (File.Exists(target))
            {
                changesMade |= RemoveFiles(item, type, existing => ThemeFileRules.SupersededVariants(existing, target), report);
            }
        }

        bool allOnDisk = links.Length > 0 && links.All(it => File.Exists(Path.Combine(item.ContainingFolderPath, it.Filepath)));

        // Once the whole selection is on disk, the files it replaces go: another volume, then (forced sync) anything
        // the plugin wrote outside the selection. Never a file the plugin did not write.
        var obsolete = ThemeFileRules.ObsoleteFiles(
            ListThemeFiles(item, type),
            links.Select(it => Path.GetFileName(it.Filepath)).ToList(),
            allOnDisk,
            forceSync,
            settings.FetchType,
            settings.Volume);

        if (obsolete.Count > 0)
        {
            changesMade |= RemoveFiles(item, type, _ => obsolete, report);
        }

        if (forceSync && !ThemeFileRules.ReplacementsReady(settings.FetchType, links.Length, allOnDisk))
        {
            _logger.LogInformation("[{Id}] Keeping existing {Type} themes: no complete replacement available", item.Id, type);
        }

        return changesMade;
    }

    private IEnumerable<FlattenedTheme> PickThemes(FetchType fetchType, IEnumerable<FlattenedTheme> themes)
    {
        switch (fetchType)
        {
            case FetchType.None:
                return [];
            case FetchType.Single:
                return themes.Take(1);
            case FetchType.All:
                return themes;
            default:
                throw new ArgumentOutOfRangeException($"Unknown fetch type: {fetchType}");
        }
    }

    private IEnumerable<(string Url, string Filepath)> ExtractLinks(MediaType type, IEnumerable<FlattenedTheme> themes, MediaTypeConfiguration settings)
    {
        bool isAudio = type == MediaType.Audio;

        foreach (var theme in themes)
        {
            var link = isAudio ? theme.Audio.Link : theme.Video.Link;

            // The name comes from the API: never let it point outside the theme folder.
            var baseName = ThemeFileRules.SafeBaseName(isAudio ? theme.Audio.Filename : theme.Video.Filename);
            if (baseName is null)
            {
                _logger.LogWarning("Ignoring {Link}: unusable file name", link);
                continue;
            }

            var path = isAudio
                ? Path.Combine(ThemeMusicDirectory, ThemeFileRules.BuildFileName(baseName, settings.Volume, "mp3"))
                : Path.Combine(ThemeVideoDirectory, ThemeFileRules.BuildFileName(baseName, settings.Volume, "webm"));

            yield return (link, path);
        }
    }

    private static string GetThemeDirectory(BaseItem item, MediaType type)
        => Path.Combine(item.ContainingFolderPath, type == MediaType.Audio ? ThemeMusicDirectory : ThemeVideoDirectory);

    private static string[] ListThemeFiles(BaseItem item, MediaType type)
    {
        var directory = GetThemeDirectory(item, type);
        return Directory.Exists(directory)
            ? Directory.GetFiles(directory, type == MediaType.Audio ? "*.mp3" : "*.webm")
            : [];
    }

    internal bool RemoveFiles(BaseItem item, MediaType type, Func<string[], IEnumerable<string>> select, RunReport report)
    {
        int removed = 0;
        foreach (var filepath in select(ListThemeFiles(item, type)).ToList())
        {
            _logger.LogInformation("[{Id}] Removing obsolete theme: {Theme}", item.Id, filepath);
            try
            {
                File.Delete(filepath);
                removed++;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // A file in use (being played, scanned) must not turn a successful download into a failure: next run retries.
                _logger.LogWarning(e, "[{Id}] Could not remove {Theme}, left for the next run", item.Id, filepath);
            }
        }

        report.CountRemoved(removed);
        return removed > 0;
    }

    internal async ValueTask<DownloadResult> Download(MediaType type, string url, BaseItem item, string relativePath, double volume = 1.0, CancellationToken cancellationToken = default)
    {
        var path = Path.Combine(item.ContainingFolderPath, relativePath);
        if (File.Exists(path))
        {
            // Nothing to do
            return DownloadResult.AlreadyThere;
        }

        // Without ffmpeg the conversion cannot start: do not download the theme again and again for nothing.
        if (string.IsNullOrWhiteSpace(_mediaEncoder.EncoderPath))
        {
            _logger.LogWarning("[{Id}] ffmpeg not found, theme not downloaded: {Url}", item.Id, url);
            return DownloadResult.Failed;
        }

        // Renamed or removed since the library was read: creating the theme folder would bring the old one back.
        if (!Directory.Exists(item.ContainingFolderPath))
        {
            _logger.LogWarning("[{Id}] Folder not found, theme not downloaded: {Path}", item.Id, item.ContainingFolderPath);
            return DownloadResult.Failed;
        }

        var tempFile = Path.GetTempFileName();

        // ffmpeg writes to a temporary name first, so an interrupted run never leaves a truncated theme behind
        // (which the next run would treat as "already downloaded").
        var partialPath = path + ".part";

        // Bounds the whole download and conversion; HttpClient's own timeout stops once the headers arrive.
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(DownloadTimeout);
        var token = timeout.Token;
        try
        {
            // Make sure directory exists
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);

            _logger.LogInformation("[{Id}] Downloading {Url} to {Path}", item.Id, url, path);
            // A client per download, like the lookups, so a changed address applies without a restart.
            using var client = _clientFactory.CreateClient("AnimeThemes");

            // The link comes from the API: it must stay on AnimeThemes (or the configured address), and so must its redirections.
            if (!IsTrustedLink(url, client.BaseAddress))
            {
                throw new InvalidDataException("Link refused, it does not point at AnimeThemes: " + url);
            }

            using var response = await GetFollowingTrustedRedirects(client, url, token).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();

            var downloadStream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
            await using (downloadStream.ConfigureAwait(false))
            {
                var fileStream = File.Create(tempFile);
                await using (fileStream.ConfigureAwait(false))
                {
                    await CopyLimitedAsync(downloadStream, fileStream, MaxDownloadBytes, token).ConfigureAwait(false);
                }
            }

            // Convert OGG
            using var process = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    CreateNoWindow = true,
                    UseShellExecute = false,

                    // Must consume both or ffmpeg may hang due to deadlocks.
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    FileName = _mediaEncoder.EncoderPath,
                    WindowStyle = ProcessWindowStyle.Hidden,
                    ErrorDialog = false
                },
                EnableRaisingEvents = true
            };

            var arguments = process.StartInfo.ArgumentList;
            foreach (var argument in BuildFfmpegArguments(type, tempFile, volume, partialPath))
            {
                arguments.Add(argument);
            }

            process.Start();

            try
            {
                var errorTask = process.StandardError.ReadToEndAsync(token);
                var outputTask = process.StandardOutput.ReadToEndAsync(token);
                await process.WaitForExitAsync(token).ConfigureAwait(false);
                var error = await errorTask.ConfigureAwait(false);
                await outputTask.ConfigureAwait(false);

                if (process.ExitCode != 0)
                {
                    var commandInfo = $"Command line: {process.StartInfo.FileName} {string.Join(" ", arguments)}";
                    throw new ConversionException(process.ExitCode, commandInfo + "\n" + error);
                }
            }
            catch (OperationCanceledException)
            {
                if (!process.HasExited)
                {
                    process.Kill(true);

                    // Kill returns before ffmpeg lets go of its files; deleting them right away fails on Windows.
                    using var exited = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                    try
                    {
                        await process.WaitForExitAsync(exited.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        _logger.LogWarning("[{Id}] ffmpeg did not exit after being stopped", item.Id);
                    }
                }

                throw;
            }

            File.Move(partialPath, path, true);
            _logger.LogInformation("[{Id}] Successfully downloaded theme song!", item.Id);
        }
        catch (OperationCanceledException e) when (!ThemeFileRules.IsTimeout(e, cancellationToken))
        {
            throw;
        }
        catch (Exception e)
        {
            _logger.LogError(e, "[{Id}] Download failed for {Name}: {Url}", item.Id, item.Name, url);
            return DownloadResult.Failed;
        }
        finally
        {
            TryDelete(tempFile);
            TryDelete(partialPath);
        }

        return DownloadResult.Downloaded;
    }

    /// <summary>
    /// Builds the ffmpeg arguments that convert a downloaded file into a theme. The two whitelists come before
    /// <c>-i</c>: <c>-protocol_whitelist file</c> refuses any network address a crafted file could point at, and
    /// <c>-format_whitelist</c> reads only the containers of a theme, never a playlist that would open other local files.
    /// </summary>
    /// <param name="type">Kind of theme.</param>
    /// <param name="inputFile">Downloaded file, a local path.</param>
    /// <param name="volume">Volume between 0 and 1.</param>
    /// <param name="outputFile">File to write.</param>
    /// <returns>The arguments, in order.</returns>
    internal static List<string> BuildFfmpegArguments(MediaType type, string inputFile, double volume, string outputFile)
    {
        var arguments = new List<string> { "-y", "-nostdin", "-loglevel", "error", "-protocol_whitelist", "file", "-format_whitelist", "ogg,matroska,webm", "-i", inputFile };

        if (type == MediaType.Video)
        {
            // Copy video stream
            arguments.Add("-c:v");
            arguments.Add("copy");
        }

        if (volume < 0.01 && type == MediaType.Video)
        {
            // Mute videos when volume is low enough
            arguments.Add("-an");
        }
        else
        {
            arguments.Add("-filter:a");
            arguments.Add(string.Create(CultureInfo.InvariantCulture, $"volume={volume:0.00}"));
        }

        // The container can't be guessed from the ".part" extension.
        arguments.Add("-f");
        arguments.Add(type == MediaType.Audio ? "mp3" : "webm");
        arguments.Add(outputFile);
        return arguments;
    }

    /// <summary>
    /// Tells whether a download link may be followed: https on animethemes.moe or one of its subdomains, or, for a
    /// test bench, the address the plugin is configured with.
    /// </summary>
    /// <param name="link">The link given by the API.</param>
    /// <param name="baseAddress">The configured address of AnimeThemes.</param>
    /// <returns>Whether the link is trusted.</returns>
    internal static bool IsTrustedLink(string? link, Uri? baseAddress)
    {
        if (!Uri.TryCreate(link, UriKind.Absolute, out var uri))
        {
            return false;
        }

        if (uri.Scheme == Uri.UriSchemeHttps && (uri.Host == "animethemes.moe" || uri.Host.EndsWith(".animethemes.moe", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        return baseAddress is not null
               && uri.Scheme == baseAddress.Scheme
               && string.Equals(uri.Host, baseAddress.Host, StringComparison.OrdinalIgnoreCase)
               && uri.Port == baseAddress.Port;
    }

    /// <summary>
    /// Gets a link, following its redirections by hand so that each hop is checked before it is requested. The client
    /// must not follow them itself (see <see cref="PluginServiceRegistrator"/>).
    /// </summary>
    /// <param name="client">Client.</param>
    /// <param name="url">First link, already trusted.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The final response, headers read; the caller disposes it.</returns>
    /// <exception cref="InvalidDataException">A redirection leaves AnimeThemes or there are too many.</exception>
    internal static async Task<HttpResponseMessage> GetFollowingTrustedRedirects(HttpClient client, string url, CancellationToken cancellationToken)
    {
        const int MaxRedirects = 5;
        var current = new Uri(url, UriKind.Absolute);
        for (int hop = 0; ; hop++)
        {
            var response = await client.GetAsync(current, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            var status = (int)response.StatusCode;
            if ((status != 301 && status != 302 && status != 303 && status != 307 && status != 308) || response.Headers.Location is not { } location)
            {
                return response;
            }

            response.Dispose();
            var next = location.IsAbsoluteUri ? location : new Uri(current, location);
            if (!IsTrustedLink(next.AbsoluteUri, client.BaseAddress))
            {
                throw new InvalidDataException("Redirection refused, it leaves AnimeThemes: " + next);
            }

            if (hop >= MaxRedirects)
            {
                throw new InvalidDataException("Too many redirections: " + url);
            }

            current = next;
        }
    }

    /// <summary>
    /// Copies a stream, refusing to go past a size.
    /// </summary>
    /// <param name="source">Source.</param>
    /// <param name="target">Target.</param>
    /// <param name="maxBytes">Largest size accepted.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A task that ends with the copy.</returns>
    internal static async Task CopyLimitedAsync(Stream source, Stream target, long maxBytes, CancellationToken cancellationToken)
    {
        var buffer = new byte[81920];
        long total = 0;
        int read;
        while ((read = await source.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
        {
            total += read;
            if (total > maxBytes)
            {
                throw new InvalidDataException("The download is larger than " + maxBytes + " bytes, refused");
            }

            await target.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
        }
    }

    // A leftover temporary file must not turn a cancellation (or a success) into a failure.
    private void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(e, "Could not delete temporary file {Path}", path);
        }
    }

    private static bool IsSatisfied(BaseItem item, PluginConfiguration configuration)
    {
        var audioSatisfied = configuration.AudioSettings.FetchType == FetchType.None || item.GetThemeSongs().Count > 0;
        var videoSatisfied = configuration.VideoSettings.FetchType == FetchType.None || item.GetThemeVideos().Count > 0;

        return audioSatisfied && videoSatisfied;
    }

    /// <summary>
    /// Tells whether an item has at least one candidate ID (on the item or, for a series, on a season).
    /// </summary>
    /// <param name="item">Item.</param>
    /// <param name="configuration">Configuration.</param>
    /// <returns>Whether a lookup is possible.</returns>
    internal bool HasAnyId(BaseItem item, PluginConfiguration configuration) => GetCandidates(item, configuration).Count > 0;

    private static bool HasOutdatedVolume(BaseItem item, PluginConfiguration configuration)
    {
        return (configuration.AudioSettings.FetchType != FetchType.None && ThemeFileRules.HasOutdatedVolume(ListThemeFiles(item, MediaType.Audio), configuration.AudioSettings.Volume))
               || (configuration.VideoSettings.FetchType != FetchType.None && ThemeFileRules.HasOutdatedVolume(ListThemeFiles(item, MediaType.Video), configuration.VideoSettings.Volume));
    }

    private static bool HasVideos(Anime anime)
    {
        return anime.Themes.Any(theme => theme.Entries.Any(entry => entry.Videos.Count > 0));
    }

    private bool HasUsableThemes(Anime anime, PluginConfiguration configuration)
    {
        var active = new[] { (Type: MediaType.Audio, Settings: configuration.AudioSettings), (Type: MediaType.Video, Settings: configuration.VideoSettings) }
            .Where(it => it.Settings.FetchType != FetchType.None)
            .ToList();

        // Nothing is downloaded anyway; don't let that block the lookup.
        if (active.Count == 0)
        {
            return true;
        }

        return active.Any(it => GetUsableThemes(it.Type, anime, it.Settings).Any());
    }

    private IEnumerable<FlattenedTheme> GetUsableThemes(MediaType type, Anime anime, MediaTypeConfiguration settings)
    {
        // Some videos have no extracted audio track on AnimeThemes; they can't provide a theme song.
        return ThemeSelection.Order(anime, type, settings);
    }

    /// <summary>
    /// Tells whether Jellyfin would attach theme folders to the item. It does not for a movie sharing its folder with
    /// other movies (checked on Jellyfin 12.4): themes downloaded there would be ignored and their files shared by all.
    /// </summary>
    /// <param name="item">Item.</param>
    /// <returns>Whether the item has a theme folder of its own.</returns>
    public static bool HasOwnThemeFolder(BaseItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        return !(item.GetBaseItemKind() == BaseItemKind.Movie && item.IsInMixedFolder);
    }

    private static bool IsSupportedKind(BaseItem item)
    {
        var kind = item.GetBaseItemKind();
        return (kind == BaseItemKind.Series || kind == BaseItemKind.Movie) && HasOwnThemeFolder(item);
    }

    private static bool TryGetProviderId(BaseItem item, string providerKey, out int id)
    {
        id = -1;
        return item.TryGetProviderId(providerKey, out var idAsString)
               && int.TryParse(idAsString, NumberStyles.Integer, CultureInfo.InvariantCulture, out id);
    }

    /// <summary>
    /// Orders the anime that share one ID by how close their year is to the item's: the first one is the one used.
    /// Without a year on either side the order of AnimeThemes is kept.
    /// </summary>
    /// <param name="anime">The anime that answer one ID.</param>
    /// <param name="itemYear">The year of the item.</param>
    /// <returns>The same anime, the closest year first.</returns>
    internal static IEnumerable<Anime> ByYearProximity(IEnumerable<Anime> anime, int? itemYear)
        => anime.OrderBy(it => itemYear is null || it.Year is null ? 0 : Math.Abs(it.Year.Value - itemYear.Value));

    private static bool YearMatches(int? animeYear, int? itemYear)
    {
        // Unknown on either side: nothing to compare, keep the match.
        return animeYear is null || itemYear is null || Math.Abs(animeYear.Value - itemYear.Value) <= 1;
    }

    private static IEnumerable<(string Site, int Id, int? Year)> GetSiteIds(BaseItem item)
    {
        var year = item.ProductionYear ?? item.PremiereDate?.Year;
        foreach (var (providerKey, site) in SupportedProviders)
        {
            if (TryGetProviderId(item, providerKey, out var id))
            {
                yield return (site, id, year);
            }
        }
    }

    /// <summary>
    /// Gets the lookups to try for an item, most preferred first.
    /// </summary>
    private List<(string Site, int Id, int? Year)> GetCandidates(BaseItem item, PluginConfiguration configuration)
    {
        var seasonIds = new List<(string Site, int Id, int? Year)>();

        if (item.GetBaseItemKind() == BaseItemKind.Series && configuration.ThemeSource == ThemeSource.LatestSeason)
        {
            var seasons = _libraryManager.GetItemList(new InternalItemsQuery
            {
                ParentId = item.Id,
                IncludeItemTypes = [BaseItemKind.Season],
                IsVirtualItem = false,
            });

            // Newest season first. Specials (index 0) are not real seasons.
            foreach (var season in seasons.Where(it => it.IndexNumber > 0).OrderByDescending(it => it.IndexNumber))
            {
                seasonIds.AddRange(GetSiteIds(season));
            }
        }

        return BuildCandidates(seasonIds, GetSiteIds(item).ToList());
    }

    /// <summary>
    /// Orders the lookups of a series: its seasons from the newest, then the series itself.
    /// A season whose id belongs to it alone (not shared with another season, not the id of the series) is an exact
    /// match made by the metadata provider, so its year is not compared: the dates of the seasons come from TVDB and
    /// are sometimes wrong. The other ids keep their year, which is what rejects a wrong id.
    /// </summary>
    /// <param name="seasonIds">The ids of the seasons, newest first.</param>
    /// <param name="seriesIds">The ids of the series.</param>
    /// <returns>The lookups to try, most preferred first.</returns>
    internal static List<(string Site, int Id, int? Year)> BuildCandidates(
        IReadOnlyList<(string Site, int Id, int? Year)> seasonIds,
        IReadOnlyList<(string Site, int Id, int? Year)> seriesIds)
    {
        ArgumentNullException.ThrowIfNull(seasonIds);
        ArgumentNullException.ThrowIfNull(seriesIds);

        var ofSeries = seriesIds.Select(it => (it.Site, it.Id)).ToHashSet();
        var perId = seasonIds.GroupBy(it => (it.Site, it.Id)).ToDictionary(it => it.Key, it => it.Count());

        var candidates = seasonIds
            .Select(it => perId[(it.Site, it.Id)] == 1 && !ofSeries.Contains((it.Site, it.Id)) ? (it.Site, it.Id, Year: (int?)null) : it)
            .Concat(seriesIds)
            .Distinct()
            .ToList();
        return candidates;
    }
}
