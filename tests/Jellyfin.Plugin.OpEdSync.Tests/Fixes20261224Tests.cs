using System;
using System.Text.Json;
using Jellyfin.Plugin.OpEdSync.Api;
using Xunit;

namespace Jellyfin.Plugin.OpEdSync.Tests;

// Fixes of 2026-12-24.
public class Fixes20261224Tests
{
    // A task the page can show and start.
    private const string IdleTask = "tasks = [{ Key: 'opedsync.search', Id: 't', State: 'Idle', Triggers: [] }];\n";

    // 1: AnimeThemes deprecated Anime.resources. The answer is the shape of resourcesV2, a plain list.
    [Fact]
    public void TheExternalLinks_AreReadFromResourcesV2()
    {
        var words = AnimeThemesGraphQl.LookupQuery.Split([' ', '{', '}', '(', ')', ',', ':']);
        Assert.Contains("resourcesV2", words);
        Assert.DoesNotContain("resources", words);

        using var document = JsonDocument.Parse(
            "{\"data\":{\"filterAnimeByExternalSite\":[{\"id\":2351,\"slug\":\"ranma\",\"year\":1989,\"title\":{\"romaji\":\"Ranma\"},"
            + "\"resourcesV2\":[{\"id\":19673,\"externalId\":4576,\"site\":\"ANIDB\"},{\"id\":19674,\"externalId\":193,\"site\":\"ANIDB\"},{\"id\":37511,\"externalId\":null,\"site\":\"HULU\"}],\"themes\":[]}]}}");
        var anime = Assert.Single(AnimeThemesGraphQl.Parse(document).Anime);

        Assert.Equal([4576, 193], System.Linq.Enumerable.Select(anime.Resources, it => it.ExternalId));
    }

    // 3: Enter in the library filter sent the whole form.
    [Fact]
    public void EnterInTheLibraryFilter_DoesNotSaveTheForm()
    {
        var output = Audit20261222Tests.RunPageScript("""
            await show();
            const stopped = ['Enter', 'a'].map(function (key) {
                let prevented = false;
                element('#opsLibFilter').handlers.keydown({ key: key, keyCode: key === 'Enter' ? 13 : 65, preventDefault: function () { prevented = true; } });
                return prevented;
            });
            console.log(JSON.stringify(stopped));
            """);

        Assert.Equal("[true,false]", output.Trim());
    }

    // 4: settings that did not load left an empty form and a Save button that only said "not saved".
    [Theory]
    [InlineData("fr", "Les réglages n'ont pas pu être chargés.")]
    [InlineData("en", "The settings could not be loaded.")]
    public void SettingsThatDoNotLoad_AreSaid_AndCannotBeSaved(string language, string message)
    {
        var output = Audit20261222Tests.RunPageScript(
            """
            function state() {
                return { off: element('#opsSave').disabled, said: element('#opsSettingsError').style.display === '' };
            }
            await show();
            settingsFail = true;
            await show();
            const failed = state();
            await save();
            const sent = saved !== null;
            settingsFail = false;
            await show();
            console.log(JSON.stringify([failed, sent, state()]));
            console.log(element('#opsSettingsError').textContent);
            """,
            language);

        var lines = output.Split('\n');
        Assert.Equal("[{\"off\":true,\"said\":true},false,{\"off\":false,\"said\":false}]", lines[0].Trim());
        Assert.Contains(message, lines[1], StringComparison.Ordinal);
    }

    // 5: figures that fail to reload left the old bar, list, button, counts and tags next to the dashes.
    [Fact]
    public void FiguresThatDoNotReload_LeaveNoneOfTheOldOnes_AndKeepTheTicks()
    {
        var output = Audit20261222Tests.RunPageScript("""
            server = { a: true };
            figures = { Total: 4, WithTheme: 3, FromPlugin: 2, Reasons: { NoId: 1 }, Missing: [{ Name: 'X', Reason: 'NoId' }], LastRun: { Added: 1, Failed: 2, EndedUtc: new Date().toISOString() } };
            await show();
            boxes()[0].checked = false;
            statsFails = true;
            await click('#opsActionRefresh');
            function text(id) { return element(id).textContent; }
            console.log(JSON.stringify([
                text('#opsCoverage'), element('#opsCoverageBar').style.width, text('#opsMissing'), element('#opsMissing').disabled,
                element('#opsMissingList').innerHTML, element('#opsMissingDetails').style.display, element('#opsReasons').innerHTML,
                text('#opsReasonsTitle'), text('#opsCoverageSub'), text('#opsLastAdded'), text('#opsLastRunSub'),
                element('#opsAdvancedSummary').innerHTML.indexOf('échecs') !== -1,
                element('#opsLibraries').innerHTML.indexOf('7 titres') !== -1,
                boxes().map(function (b) { return b.checked; })
            ]));
            """);

        Assert.Equal("[\"—\",\"0%\",\"—\",true,\"\",\"none\",\"\",\"\",\"\",\"—\",\"\",false,false,[false]]", output.Trim());
    }

    [Fact]
    public void FiguresThatNeverLoaded_LeaveNoPlaceholderInTheLibraries()
    {
        var output = Audit20261222Tests.RunPageScript("""
            server = { a: true };
            await show();
            statsFails = true;
            await show();
            console.log(JSON.stringify([element('#opsLibraries').innerHTML, boxes().length, element('#opsLibCount').textContent]));
            """);

        Assert.Equal("[\"<p class=\\\"ops-muted\\\">—</p>\",0,\"\"]", output.Trim());
    }

    // 6: a run started with changes that were not saved used the former settings.
    [Theory]
    [InlineData("", 1, 0)]
    [InlineData("pick('opsThemeTypes', 'op');", 0, 1)]
    [InlineData("element('#opsVideoCredits').checked = true;", 0, 1)]
    [InlineData("boxes()[0].checked = false;", 0, 1)]
    [InlineData("boxes()[0].checked = false; await click('#opsActionRefresh'); await click('#opsActionRefresh');", 0, 1)]
    [InlineData("pick('opsThemeTypes', 'op'); boxes()[0].checked = false; await save();", 1, 0)]
    [InlineData("boxes()[0].checked = false; statsFails = true; await save();", 1, 0)]
    public void ARun_IsNotStartedOverChangesThatAreNotSaved(string change, int runs, int warnings)
    {
        var output = Audit20261222Tests.RunPageScript(
            IdleTask + "server = { a: true };\nawait show();\n" + change + """

            await click('#opsRun');
            console.log(JSON.stringify([started.length, alerts.filter(function (a) { return a.indexOf('Sauvegardez d\'abord') === 0; }).length, boxes().length ? boxes()[0].checked : null]));
            """);

        Assert.StartsWith($"[{runs},{warnings},", output.Trim(), StringComparison.Ordinal);
    }

    // 7: with two triggers, the frequency was the one of the last trigger listed, not of the next one.
    [Theory]
    [InlineData("[hourly, weekly]")]
    [InlineData("[weekly, hourly]")]
    public void TheFrequency_IsTheOneOfTheNextRun(string triggers)
    {
        var output = Audit20261222Tests.RunPageScript(
            """
            const days = ['Sunday', 'Monday', 'Tuesday', 'Wednesday', 'Thursday', 'Friday', 'Saturday'];
            const hourly = { Type: 'IntervalTrigger', IntervalTicks: 36000000000 };
            const weekly = { Type: 'WeeklyTrigger', DayOfWeek: days[(new Date().getDay() + 3) % 7], TimeOfDayTicks: 0 };

            """ + "tasks = [{ Key: 'opedsync.search', Id: 't', State: 'Idle', Triggers: " + triggers + " }];\n" + """
            await show();
            console.log(element('#opsNextRunSub').textContent);
            """);

        Assert.Contains("toutes les 1 h", output, StringComparison.Ordinal);
    }

    // 8: figures computed while something dropped them were cached all the same, for five minutes.
    [Fact]
    public void FiguresDroppedWhileBeingComputed_AreNotKept()
    {
        var service = new StatsService(null!, null!, null!, null!);
        var stale = new StatsResponse { ComputedUtc = DateTime.UtcNow };
        var fresh = new StatsResponse { ComputedUtc = DateTime.UtcNow };

        var first = service.GetOrCompute(false, () =>
        {
            service.Invalidate();
            return stale;
        });

        Assert.Same(stale, first);
        Assert.Same(fresh, service.GetOrCompute(false, () => fresh));
        Assert.Same(fresh, service.GetOrCompute(false, () => stale));
    }
}
