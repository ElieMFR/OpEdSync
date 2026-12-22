using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.OpEdSync.Configuration;
using Jellyfin.Plugin.OpEdSync.Models;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.OpEdSync.Tests;

// Audit 2026-12-15.
public class Audit20261215Tests
{
    // One anime can carry several IDs of the same site (AnimeThemes: "ranma" has AniDB 4576 and 193).
    // It was filed under the first one only, so a series carrying the second was reported as absent.
    [Fact]
    public async Task AnAnimeWithTwoIdsOfTheSameSite_IsFoundByEachOfThem()
    {
        const string Body = "{\"data\":{\"filterAnimeByExternalSite\":[{\"id\":1,\"slug\":\"ranma\",\"year\":1989,\"title\":{\"romaji\":\"Ranma\"},"
            + "\"resources\":{\"pageInfo\":{\"hasNextPage\":false},\"nodes\":[{\"id\":1,\"externalId\":4576,\"site\":\"ANIDB\"},{\"id\":2,\"externalId\":193,\"site\":\"ANIDB\"}]},\"themes\":[]}]}}";
        var api = new AnimeThemesApi(new Factory(Body), NullLogger<AnimeThemesDownloader>.Instance);

        var second = await api.FindByExternalId(Sites.ANIDB, [193], null, CancellationToken.None);
        var both = await api.FindByExternalId(Sites.ANIDB, [193, 4576], null, CancellationToken.None);

        Assert.Single(second[193]);
        Assert.Single(both[193]);
        Assert.Single(both[4576]);
    }

    // An invalid exclusion pattern (older settings) excluded nothing, the opposite of an invalid inclusion pattern.
    [Fact]
    public void AnInvalidExclusionPattern_SelectsNothing()
    {
        var selector = new LibrarySelector((ILibraryManager)null!, NullLogger<LibrarySelector>.Instance);
        var library = new Series { Name = "Anime" };

        Assert.False(selector.IsIncluded(library, new PluginConfiguration { UseLibraryList = false, IncludeLibraries = string.Empty, ExcludeLibraries = "(" }));
        Assert.False(selector.IsIncluded(library, new PluginConfiguration { UseLibraryList = false, IncludeLibraries = string.Empty, ExcludeLibraries = "^Ani" }));
        Assert.True(selector.IsIncluded(library, new PluginConfiguration { UseLibraryList = false, IncludeLibraries = string.Empty, ExcludeLibraries = "^Films" }));
    }

    // The settings page: unsaved ticks survive a refresh, the run buttons say when they cannot act, and the page is readable by assistive tools.
    [Fact]
    public void ConfigurationPage_KeepsUnsavedTicks_DisablesRunWhileRunning_AndLabelsItsFields()
    {
        using var stream = typeof(Plugin).Assembly.GetManifestResourceStream("Jellyfin.Plugin.OpEdSync.Configuration.configPage.html")!;
        var html = new StreamReader(stream).ReadToEnd();

        Assert.Contains("ticked.hasOwnProperty(library.Id)", html, StringComparison.Ordinal);
        Assert.Contains("$('#opsRun').disabled = running;", html, StringComparison.Ordinal);
        Assert.Contains("Dashboard.alert({ message: t.runMissing });", html, StringComparison.Ordinal);
        Assert.Contains("setAttribute('aria-label', t.filter)", html, StringComparison.Ordinal);
        Assert.Contains("<output id=\"opsAudioVolumeOut\" for=\"opsAudioVolume\">", html, StringComparison.Ordinal);
        Assert.Equal(5, html.Split("class=\"ops-section-title\" role=\"heading\" aria-level=\"3\"").Length - 1);
        Assert.Equal(3, html.Split("class=\"ops-section-title\" role=\"heading\" aria-level=\"4\"").Length - 1);
        Assert.DoesNotContain("Dashboard.alert(t.", html, StringComparison.Ordinal);
        Assert.Equal(2, html.Split("\"runMissing\":").Length - 1);
    }

    // Two anime can answer one ID (AnimeThemes: AniDB 127 is Magic Knight Rayearth 1994 and II 1995): the first of the
    // list was used whatever the year of the item.
    [Fact]
    public void AnimeSharingAnId_AreOrderedByTheYearOfTheItem()
    {
        var first = new Anime(1, "Rayearth", "magic_knight_rayearth", 1994, [], []);
        var second = new Anime(2, "Rayearth II", "magic_knight_rayearth_ii", 1995, [], []);

        Assert.Equal([2, 1], AnimeThemesDownloader.ByYearProximity([first, second], 1995).Select(it => it.Id));
        Assert.Equal([1, 2], AnimeThemesDownloader.ByYearProximity([first, second], 1994).Select(it => it.Id));
        Assert.Equal([1, 2], AnimeThemesDownloader.ByYearProximity([first, second], null).Select(it => it.Id));
    }

    private sealed class Factory(string body) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name)
            => new(new Answer(body), false) { BaseAddress = new Uri("https://api.animethemes.test") };
    }

    private sealed class Answer(string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
    }
}
