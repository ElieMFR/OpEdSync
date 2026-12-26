using System;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.OpEdSync.Api;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Jellyfin.Plugin.OpEdSync.Tests;

// Fixes of 2026-12-26.
public class Fixes20261226Tests
{
    // 6: the raw type of a library ("tvshows", "boxsets") was shown under its name.
    [Theory]
    [InlineData("fr", "7 titres · Séries", "7 titres · Collections", "7 titres · Livres")]
    [InlineData("en", "7 items · Shows", "7 items · Collections", "7 items · Books")]
    public void TheTypeOfALibrary_IsSaidInTheLanguageOfThePage_OrNotAtAll(string language, string shows, string boxSets, string books)
    {
        var names = Enum.GetNames<CollectionType>().Concat(["", "somethingNew", "constructor"]).ToArray();
        var output = Audit20261222Tests.RunPageScript(
            "const names = " + JsonSerializer.Serialize(names) + ";\n" + """
            figures = { Libraries: names.map(function (name, i) { return { Id: 'l' + i, Name: 'L', Included: true, ItemCount: 7, CollectionType: name }; }) };
            await show();
            console.log(JSON.stringify(element('#opsLibraries').innerHTML.match(/<small>[^<]*<\/small>/g).map(function (s) { return s.slice(7, -8); })));
            """,
            language);

        var shown = JsonSerializer.Deserialize<string[]>(output)!;
        var byName = names.Zip(shown).ToDictionary(it => it.First, it => it.Second);
        var count = language == "fr" ? "7 titres" : "7 items";

        Assert.Equal(shows, byName["tvshows"]);
        Assert.Equal(boxSets, byName["boxsets"]);
        Assert.Equal(books, byName["books"]);

        // The types a library can have are all translated; the internal views of Jellyfin and anything new are left out.
        foreach (var name in new[] { "movies", "tvshows", "music", "musicvideos", "trailers", "homevideos", "boxsets", "books", "photos", "livetv", "playlists", "folders" })
        {
            Assert.StartsWith(count + " · ", byName[name], StringComparison.Ordinal);
            Assert.DoesNotContain(" · " + name, byName[name], StringComparison.Ordinal);
        }

        foreach (var name in new[] { "", "unknown", "tvshowseries", "moviegenre", "somethingNew", "constructor" })
        {
            Assert.Equal(count, byName[name]);
        }
    }

    // 7: a click or a tap left a frame; the keyboard keeps it, and so does the list the count leads to.
    [Fact]
    public void AClickLeavesNoFrame_ButTheListTheCountLeadsToIsStillMarked()
    {
        var page = Audit20261222Tests.ReadPage();
        foreach (var selector in new[] { "details > summary:focus", ".ops-seg input:focus", "input.ops-toggle:focus", ".ops-version:focus", ".ops-link-button:focus", ".ops-action:focus" })
        {
            Assert.Contains($"#OpEdSyncConfigPage {selector}:not(:focus-visible)", page, StringComparison.Ordinal);
        }

        Assert.Contains("#OpEdSyncConfigPage #opsMissingDetails > summary.ops-target:focus { outline: 2px solid #00a4dc;", page, StringComparison.Ordinal);

        var output = Audit20261222Tests.RunPageScript("""
            server = { a: true };
            await show();
            const summary = element('#opsMissingDetails').querySelector('summary');
            summary.focus = function () {};
            summary.scrollIntoView = function () {};
            await click('#opsMissing');
            const marked = !!summary.classes['ops-target'];
            summary.onblur();
            console.log(JSON.stringify([marked, !!summary.classes['ops-target']]));
            """);

        Assert.Equal("[true,false]", output.Trim());
    }

    // 8 and 9: the two buttons of the libraries on one line on a phone, and colours readable on the light themes.
    [Theory]
    [InlineData("#OpEdSyncConfigPage .ops-lib-tools > span { display: flex; flex-wrap: wrap; align-items: center; }")]
    [InlineData("#OpEdSyncConfigPage .ops-lib-count { flex: 1 0 100%; margin: 0 0 0.4em; }")]
    [InlineData("linear-gradient(transparent, var(--jf-palette-background-default, #101010) 35%)")]
    [InlineData("[data-theme=\"appletv\"] #OpEdSyncConfigPage .ops-bad { color: #b71c1c; }")]
    [InlineData("[data-theme=\"appletv\"] #OpEdSyncConfigPage .ops-warn { color: #8a4b00; }")]
    [InlineData("[data-theme=\"appletv\"] #OpEdSyncConfigPage .ops-good { color: #1b5e20; }")]
    public void TheStyles_Hold(string rule)
        => Assert.Contains(rule, Audit20261222Tests.ReadPage(), StringComparison.Ordinal);

    // 10: the check of AnimeThemes followed redirections by itself, unlike the other client.
    [Theory]
    [InlineData("AnimeThemes")]
    [InlineData(StatusService.CheckClientName)]
    public void NoClient_FollowsRedirectionsByItself(string name)
    {
        var services = new ServiceCollection();
        new PluginServiceRegistrator().RegisterServices(services, null!);
        using var provider = services.BuildServiceProvider();

        var handler = provider.GetRequiredService<IHttpMessageHandlerFactory>().CreateHandler(name);
        while (handler is DelegatingHandler delegating)
        {
            handler = delegating.InnerHandler!;
        }

        Assert.False(Assert.IsType<SocketsHttpHandler>(handler).AllowAutoRedirect);
    }
}
