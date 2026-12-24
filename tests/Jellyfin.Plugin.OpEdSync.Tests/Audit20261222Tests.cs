using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.OpEdSync.Configuration;
using Jellyfin.Plugin.OpEdSync.Reports;
using Jellyfin.Plugin.OpEdSync.Tasks;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaEncoding;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using FetchType = Jellyfin.Plugin.OpEdSync.Configuration.FetchType;

namespace Jellyfin.Plugin.OpEdSync.Tests;

// Audit 2026-12-22.
public class Audit20261222Tests
{
    // 1: one media whose theme folder cannot be read stopped the whole run.
    [Theory]
    [InlineData(typeof(UnauthorizedAccessException))]
    [InlineData(typeof(IOException))]
    public void AnUnreadableMedia_IsCountedAsFailed_AndTheOthersAreStillSelected(Type error)
    {
        var configuration = new PluginConfiguration();
        configuration.AudioSettings.FetchType = FetchType.Single;
        var downloader = Downloader();
        var unreadable = new ProbedSeries((Exception)Activator.CreateInstance(error)!);
        var forced = new PluginConfiguration { ForceSync = true };
        var healthy = new Series { Id = Guid.NewGuid() };
        var report = new RunReport();

        var candidates = BaseThemeSearchTask.SelectCandidates(
            [unreadable, healthy],
            it => downloader.ShouldUpdate(it, ReferenceEquals(it, healthy) ? forced : configuration),
            report,
            NullLogger.Instance);

        Assert.Equal([healthy], candidates);
        Assert.Equal(1, report.Failed);
    }

    // 3: a media that failed outside a download was not counted: the page said "no failures".
    [Fact]
    public async Task AnExceptionOnAMedia_IsCountedAsAFailure()
    {
        var report = new RunReport();

        await BaseThemeSearchTask.ProcessItemAsync(new Series { Id = Guid.NewGuid() }, () => throw new InvalidOperationException(), report, NullLogger.Instance, CancellationToken.None);

        Assert.Equal(1, report.Failed);
    }

    // 3: a failed download is already counted by the downloader; a later exception on the same media adds nothing.
    [Fact]
    public async Task AnExceptionAfterAFailedDownload_IsNotCountedTwice()
    {
        var report = new RunReport();
        var series = new Series { Id = Guid.NewGuid() };

        await BaseThemeSearchTask.ProcessItemAsync(
            series,
            () =>
            {
                report.CountFailed();
                report.SetReason(series.Id, MissingReason.DownloadFailed);
                throw new InvalidOperationException();
            },
            report,
            NullLogger.Instance,
            CancellationToken.None);

        Assert.Equal(1, report.Failed);
    }

    // 2: a box nobody had touched kept its old state over the one of the server, and unsaved ticks survived leaving the page.
    // Runs the script of the page with node, on a minimal DOM.
    [Fact]
    public void Libraries_KeepOnlyTheTicksTheUserChanged_AndStartFromTheServerWhenThePageShows()
    {
        var output = RunPageScript("""
            server = { a: true, b: false };
            await show();
            server = { a: false, b: false };
            boxes()[1].checked = true;
            await click('#opsActionRefresh');
            const refreshed = boxes().map(function (b) { return b.checked; });
            await show();
            console.log(JSON.stringify({ refreshed: refreshed, shown: boxes().map(function (b) { return b.checked; }) }));
            """);

        Assert.Equal("{\"refreshed\":[false,true],\"shown\":[false,false]}", output.Trim());
    }

    // 3: a check that failed left "Checking…" on the page for good.
    [Theory]
    [InlineData("fr", "La vérification a échoué.")]
    [InlineData("en", "The check failed.")]
    public void CheckingAnimeThemes_SaysWhenItFails(string language, string message)
    {
        var output = RunPageScript(
            """
            server = {};
            await show();
            statusFails = true;
            await click('#opsActionCheck');
            console.log(element('#opsState').innerHTML);
            """,
            language);

        Assert.Contains(message, output, StringComparison.Ordinal);
        Assert.DoesNotContain("…", output, StringComparison.Ordinal);
    }

    // 4, 6, 7, 8: texts of the page, in both languages.
    [Theory]
    [InlineData("0 % : muette. Si « Génériques » est cochée, elle remplace quand même la musique.")]
    [InlineData("0 %: silent. If “Theme videos” is ticked, it still replaces the music.")]
    [InlineData("\"profileHint\": \"Pour entendre les thèmes, activez-les sur chaque appareil, TV comprise\u00a0: Affichage → Thèmes musicaux.\"")]
    [InlineData("\"profileHint\": \"To hear the themes, turn them on on each device, TV included: Display → Theme songs.\"")]
    [InlineData("\"overlap\": \"Son de l'épisode dans le générique\"")]
    [InlineData("\"overlapTransitions\": \"Une courte transition au plus\"")]
    [InlineData("\"overlapStrict\": \"Aucun mélange\"")]
    [InlineData("\"overlapAll\": \"Tout (l'épisode peut passer par-dessus)\"")]
    [InlineData("\"overlap\": \"Episode sound in the theme\"")]
    [InlineData("\"overlapTransitions\": \"A short transition at most\"")]
    [InlineData("\"overlapStrict\": \"No mixing\"")]
    [InlineData("\"overlapAll\": \"Everything (the episode may play over it)\"")]
    [InlineData("Les doublages et les transitions passent après : un ending peut donc être choisi.")]
    [InlineData("Dubbed versions and transitions come after, so an ending can be chosen.")]
    [InlineData("\"Filtered\": \"Exclus par vos réglages (openings/endings, mélange, crédits)\"")]
    [InlineData("\"Filtered\": \"Excluded by your settings (openings/endings, mixing, credits)\"")]
    [InlineData("Si Musique ou Vidéo est réglée sur « Aucun », ses fichiers ajoutés par le plugin sont supprimés.")]
    [InlineData("If Music or Video is set to “None”, the plugin's files for it are deleted.")]
    public void ConfigurationPage_SaysIt(string text)
        => Assert.Contains(text, ReadPage(), StringComparison.Ordinal);

    // 7: what the help text says about the two choices.
    [Theory]
    [InlineData(ThemeChoice.Latest, MediaKind.Audio, "ED1")]
    [InlineData(ThemeChoice.Latest, MediaKind.Video, "OP1")]
    [InlineData(ThemeChoice.First, MediaKind.Audio, "OP1")]
    public void TheHelpOfTheChoice_MatchesTheSelection(ThemeChoice choice, MediaKind kind, string expected)
    {
        // The ending has no transition nor spoiler, but credits and a poor source; the opening has a transition.
        var anime = new Models.Anime(
            1,
            "a",
            "a",
            2020,
            [],
            [
                Theme(1, "OP1", Models.ThemeType.OP, Models.OverlapType.Transition, Models.VideoSource.BD, true),
                Theme(2, "ED1", Models.ThemeType.ED, Models.OverlapType.None, Models.VideoSource.LD, false),
            ]);
        var settings = new MediaTypeConfiguration { Choice = choice, IgnoreOverlapping = false, IgnoreThemesWithCredits = false };

        var first = ThemeSelection.Order(anime, kind == MediaKind.Audio ? Models.MediaType.Audio : Models.MediaType.Video, settings)[0];

        Assert.Equal(expected, first.Theme.Slug);
    }

    // 13: the server was asked for the themes of a kind the settings do not download.
    [Theory]
    [InlineData(FetchType.None, FetchType.None, 0)]
    [InlineData(FetchType.None, FetchType.Single, 1)]
    [InlineData(FetchType.Single, FetchType.None, 1)]
    public void ThemesOfAKindThatIsNotDownloaded_AreNotAsked(FetchType audio, FetchType video, int expected)
    {
        var configuration = new PluginConfiguration();
        configuration.AudioSettings.FetchType = audio;
        configuration.VideoSettings.FetchType = video;
        var series = new ProbedSeries(new NotSupportedException());

        Record.Exception(() => Downloader().ShouldUpdate(series, configuration));

        Assert.Equal(expected, series.Asked);
    }

    // 11: the same action was offered twice; the button of the header stays.
    [Fact]
    public void ConfigurationPage_HasOneButtonToStartARun()
    {
        var html = ReadPage();

        Assert.DoesNotContain("opsActionRun", html, StringComparison.Ordinal);
        Assert.DoesNotContain("actRun", html, StringComparison.Ordinal);
        Assert.Contains("$('#opsRun').addEventListener('click', startTask);", html, StringComparison.Ordinal);
        Assert.Contains(".ops-actions { display: grid; grid-template-columns: repeat(3, minmax(0, 1fr));", html, StringComparison.Ordinal);
    }

    // 12: values nobody reads and a style rule no element carries.
    [Fact]
    public void WhatNobodyReads_IsGone()
    {
        var summary = JsonSerializer.Serialize(new RunReport().ToSummary(false));
        foreach (var name in new[] { "Candidates", "Matched", "Removed" })
        {
            Assert.DoesNotContain("\"" + name + "\"", summary, StringComparison.Ordinal);
        }

        Assert.Null(typeof(Api.LastRunInfo).GetProperty("StartedUtc"));
        Assert.Null(typeof(Api.MissingItem).GetProperty("Id"));
        Assert.DoesNotContain(".ops-head {", ReadPage(), StringComparison.Ordinal);
    }

    // 12: a last-run.json written by an earlier version still reads.
    [Fact]
    public void AnOlderRunSummary_IsStillRead()
    {
        var options = (JsonSerializerOptions)typeof(RunSummaryStore)
            .GetField("JsonOptions", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!
            .GetValue(null)!;
        const string Older = """
            {
              "StartedUtc": "2026-12-15T10:00:00Z", "EndedUtc": "2026-12-15T10:05:00Z", "Cancelled": false, "Crashed": true,
              "Candidates": 12, "Matched": 9, "Added": 7, "Removed": 2, "Failed": 1,
              "Reasons": { "00000000-0000-0000-0000-000000000001": "Filtered" }
            }
            """;

        var summary = JsonSerializer.Deserialize<RunSummary>(Older, options)!;

        Assert.True(summary.Crashed);
        Assert.Equal(7, summary.Added);
        Assert.Equal(1, summary.Failed);
        Assert.Equal(MissingReason.Filtered, Assert.Single(summary.Reasons).Value);
    }

    public enum MediaKind
    {
        Audio,
        Video,
    }

    private static Models.AnimeTheme Theme(int id, string slug, Models.ThemeType type, Models.OverlapType overlap, Models.VideoSource source, bool creditless)
        => new(id, type, 1, null, slug, [new Models.AnimeThemeEntry(id, 1, false, false, [new Models.Video(id, slug, source, overlap, "https://v/" + id, creditless, new Models.Audio(slug, "https://a/" + id))])]);

    private static AnimeThemesDownloader Downloader()
        => new(Unused<IMediaEncoder>(), Unused<ILibraryManager>(), Unused<System.Net.Http.IHttpClientFactory>(), NullLogger<AnimeThemesDownloader>.Instance);

    private static T Unused<T>()
        where T : class
        => System.Reflection.DispatchProxy.Create<T, SharedFolderTests.UnusedProxy>();

    internal static string ReadPage()
    {
        using var stream = typeof(Plugin).Assembly.GetManifestResourceStream("Jellyfin.Plugin.OpEdSync.Configuration.configPage.html")!;
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    // Runs the whole script of the page on a minimal DOM, then the scenario.
    internal static string RunPageScript(string scenario, string language = "fr")
    {
        var html = ReadPage();
        var start = html.IndexOf("<script type=\"text/javascript\">", StringComparison.Ordinal) + "<script type=\"text/javascript\">".Length;
        var source = html[start..html.IndexOf("</script>", start, StringComparison.Ordinal)];
        var harness = "const language = " + JsonSerializer.Serialize(language) + ";\nconst markup = " + JsonSerializer.Serialize(html) + ";\n" + """
            const elements = {};
            // The radio buttons of the page, by group name.
            const radios = {};
            (markup.match(/<input type="radio"[^>]*>/g) || []).forEach(function (tag) {
                const name = /name="([^"]*)"/.exec(tag)[1];
                (radios[name] = radios[name] || []).push({ value: /value="([^"]*)"/.exec(tag)[1], checked: false });
            });
            let settings = { AudioSettings: {}, VideoSettings: {} };
            let saved = null;
            let server = {};
            let statusFails = false;
            let statsFails = false;
            let settingsFail = false;
            let figures = {};
            let tasks = [];
            const alerts = [];
            const started = [];
            globalThis.setInterval = function () { return 1; };
            globalThis.clearInterval = function () {};
            function make() {
                let html = '';
                const classes = {};
                const node = {
                    style: {}, value: '', checked: false, disabled: false, textContent: '', boxes: [], handlers: {}, classes: classes,
                    classList: { toggle: function (name, on) { classes[name] = on; }, contains: function (name) { return !!classes[name]; } },
                    addEventListener: function (name, handler) { node.handlers[name] = handler; },
                    setAttribute: function () {},
                    querySelector: function (selector) { return element(selector); },
                    querySelectorAll: function (selector) {
                        const group = /^input\[name="(\w+)"\]$/.exec(selector);
                        if (group) { return radios[group[1]] || []; }
                        return selector === '#opsLibraries input[type=checkbox]' ? element('#opsLibraries').boxes : [];
                    },
                    get innerHTML() { return html; },
                    set innerHTML(value) {
                        html = value;
                        node.boxes = (value.match(/<input type="checkbox"[^>]*>/g) || []).map(function (tag) {
                            const on = / checked/.test(tag);
                            const box = {
                                checked: on, defaultChecked: on,
                                getAttribute: function (name) { return new RegExp(name + '="([^"]*)"').exec(tag)[1]; },
                                addEventListener: function (name, handler) { box[name] = handler; }
                            };
                            return box;
                        });
                    }
                };
                return node;
            }
            function element(selector) { return elements[selector] || (elements[selector] = make()); }
            const page = make();
            globalThis.document = {
                documentElement: { getAttribute: function () { return language; } },
                querySelector: function () { return page; },
                createElement: function () { return { set textContent(v) { this.t = v; }, get innerHTML() { return this.t; } }; }
            };
            globalThis.localStorage = { getItem: function () { return null; }, setItem: function () {} };
            globalThis.Dashboard = { showLoadingMsg: function () {}, hideLoadingMsg: function () {}, alert: function (options) { alerts.push(options.message); }, processPluginConfigurationUpdateResult: function () {} };
            console.error = function () {};
            globalThis.ApiClient = {
                getUrl: function (path) { return path; },
                getJSON: function (url) {
                    if (url === 'OpEdSync/Status') { return statusFails ? Promise.reject(new Error('down')) : Promise.resolve({}); }
                    if (statsFails) { return Promise.reject(new Error('down')); }
                    return Promise.resolve(Object.assign({ Libraries: Object.keys(server).map(function (id) { return { Id: id, Name: id, Included: server[id], ItemCount: 7 }; }) }, figures));
                },
                getPluginConfiguration: function () { return settingsFail ? Promise.reject(new Error('down')) : Promise.resolve(JSON.parse(JSON.stringify(settings))); },
                updatePluginConfiguration: function (id, value) { saved = value; return Promise.resolve({}); },
                getScheduledTasks: function () { return Promise.resolve(tasks); },
                startScheduledTask: function (id) { started.push(id); return Promise.resolve({}); }
            };
            function settle() { return new Promise(function (resolve) { setTimeout(resolve, 0); }); }
            async function show() { page.handlers.pageshow(); await settle(); }
            async function click(selector) { element(selector).handlers.click(); await settle(); }
            function boxes() { return element('#opsLibraries').boxes; }
            async function save() { element('#OpEdSyncConfigForm').handlers.submit({ preventDefault: function () {} }); await settle(); }
            function pick(name, value) { radios[name].forEach(function (r) { r.checked = r.value === value; }); element('#OpEdSyncConfigForm').handlers.change(); }
            """ + source + "\n(async function () {\n" + scenario + "\n})();\n";
        return RunNode(harness);
    }

    private static string RunNode(string script)
    {
        var folder = Directory.CreateTempSubdirectory("opedsync-");
        var file = Path.Combine(folder.FullName, "probe.js");
        File.WriteAllText(file, script);
        var start = new ProcessStartInfo("node", ["--no-warnings", file]) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        start.StandardOutputEncoding = System.Text.Encoding.UTF8;
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEnd();
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        folder.Delete(true);
        Assert.True(process.ExitCode == 0, "node failed: " + error);
        return output;
    }

    // A series whose themes cannot be read, or that counts how many times they are asked for.
    private sealed class ProbedSeries(Exception error) : Series
    {
        public int Asked { get; private set; }

        // The kind is read from the class name: this one stays a series.
        public override string GetClientTypeName() => nameof(Series);

        protected override Guid[] GetExtraOwnerIds()
        {
            Asked++;
            throw error;
        }
    }
}
