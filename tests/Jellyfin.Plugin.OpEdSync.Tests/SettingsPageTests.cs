using System;
using System.Text.Json;
using System.Text.Json.Serialization;
using Jellyfin.Plugin.OpEdSync.Configuration;
using Xunit;
using FetchType = Jellyfin.Plugin.OpEdSync.Configuration.FetchType;

namespace Jellyfin.Plugin.OpEdSync.Tests;

// The settings page: folded sections that say their values, radio buttons and switches. Runs the script of the page with node.
public class SettingsPageTests
{
    // Jellyfin sends the enums by name.
    private static readonly JsonSerializerOptions JsonOptions = new() { Converters = { new JsonStringEnumConverter() } };

    [Theory]
    [InlineData(FetchType.Single, FetchType.None, ThemeSource.LatestSeason, ThemeChoice.Latest, "both", "transitions", "all", 0.5, 1)]
    [InlineData(FetchType.All, FetchType.Single, ThemeSource.Series, ThemeChoice.First, "op", "strict", "transitions", 0.35, 2)]
    [InlineData(FetchType.None, FetchType.All, ThemeSource.Series, ThemeChoice.Latest, "ed", "all", "strict", 0, 4)]
    public void SettingsSavedWithoutAChange_StayIdentical(FetchType audio, FetchType video, ThemeSource source, ThemeChoice choice, string types, string audioOverlap, string videoOverlap, double volume, int parallelism)
    {
        var configuration = new PluginConfiguration
        {
            UseLibraryList = true,
            LibraryIds = ["a"],
            ThemeSource = source,
            DegreeOfParallelism = parallelism,
            CheckYear = parallelism != 2,
            ForceSync = parallelism == 4,
        };
        foreach (var (settings, fetch, overlap) in new[] { (configuration.AudioSettings, audio, audioOverlap), (configuration.VideoSettings, video, videoOverlap) })
        {
            settings.FetchType = fetch;
            settings.Choice = choice;
            settings.IgnoreOPs = types == "ed";
            settings.IgnoreEDs = types == "op";
            settings.IgnoreOverlapping = overlap != "all";
            settings.AllowTransitions = overlap != "strict";
            settings.Volume = volume;
        }

        configuration.VideoSettings.IgnoreThemesWithCredits = parallelism == 2;

        var output = Audit20261222Tests.RunPageScript(
            "settings = " + JsonSerializer.Serialize(configuration, JsonOptions) + ";\n" + """
            server = { a: true, b: false };
            await show();
            await save();
            console.log(JSON.stringify(saved) === JSON.stringify(settings) ? 'same' : JSON.stringify(saved));
            """);

        Assert.Equal("same", output.Trim());
    }

    [Fact]
    public void FoldedSections_SayTheChosenValues_AndFollowTheForm()
    {
        var output = Audit20261222Tests.RunPageScript("""
            settings = {
                ThemeSource: 'LatestSeason', CheckYear: true, DegreeOfParallelism: 1, ForceSync: false,
                AudioSettings: { FetchType: 'Single', IgnoreOverlapping: true, AllowTransitions: true, Choice: 'Latest', Volume: 0.5 },
                VideoSettings: { FetchType: 'None', IgnoreOverlapping: true, AllowTransitions: true, Volume: 0 }
            };
            server = { a: true, b: true, c: true, d: true, e: false };
            await show();
            function text(id) { return element(id).innerHTML.replace(/<\/span>/g, '|').replace(/<[^>]*>/g, ''); }
            const before = ['#opsLibSummary', '#opsCommonSummary', '#opsMusicSummary', '#opsVideoSummary'].map(text);
            pick('opsThemeTypes', 'op');
            pick('opsVideoFetch', 'All');
            console.log(JSON.stringify(before.concat([text('#opsCommonSummary'), text('#opsVideoSummary')])));
            """);

        Assert.Equal(
            ["a|b|c|+1|", "Dernière saison|OP + ED|Le plus récent|", "Un par titre|50 %|", "Désactivée|", "Dernière saison|Openings|Le plus récent|", "Tous les génériques|Muette|"],
            JsonSerializer.Deserialize<string[]>(output)!);
    }

    [Theory]
    [InlineData("fr", "À faire\u00a0: aucune cochée")]
    [InlineData("en", "To do: none ticked")]
    public void TheLibraries_OpenByThemselves_WhileNoneIsTicked(string language, string todo)
    {
        var output = Audit20261222Tests.RunPageScript(
            """
            function state() {
                return { open: !!element('#opsLibDetails').open, todo: !!element('#opsLibDetails').classes['ops-todo'], message: element('#opsLibTodo').style.display !== 'none' };
            }
            server = { a: false };
            await show();
            const none = state();
            const summary = element('#opsLibSummary').innerHTML;
            boxes()[0].checked = true;
            boxes()[0].change();
            const ticked = state();
            server = { a: true };
            await show();
            console.log(JSON.stringify([none, ticked, state()]));
            console.log(summary);
            """,
            language);

        var lines = output.Split('\n');
        Assert.Equal(
            "[{\"open\":true,\"todo\":true,\"message\":true},{\"open\":true,\"todo\":false,\"message\":false},{\"open\":false,\"todo\":false,\"message\":false}]",
            lines[0].Trim());
        Assert.Contains(todo, lines[1], StringComparison.Ordinal);
    }

    // The count of items without theme opens their list, which sits in a folded section.
    [Fact]
    public void TheCountWithoutTheme_OpensTheList()
    {
        var output = Audit20261222Tests.RunPageScript("""
            server = { a: true };
            await show();
            await click('#opsMissing');
            console.log(JSON.stringify([!!element('#opsAdvancedDetails').open, !!element('#opsMissingDetails').open]));
            """);

        Assert.Equal("[true,true]", output.Trim());
    }

    // Scrolled to the top of the window, the list would sit behind Jellyfin's top bar.
    [Fact]
    public void TheList_KeepsClearOfTheTopBar()
        => Assert.Contains("#opsMissingDetails > summary { scroll-margin-top: 6em; }", Audit20261222Tests.ReadPage(), StringComparison.Ordinal);

    // Every radio group of the form is read back when saving: a group nobody reads would be silently lost.
    [Fact]
    public void EveryChoiceAndSwitch_IsReadWhenSaving()
    {
        var html = Audit20261222Tests.ReadPage();
        foreach (var group in new[] { "opsThemeSource", "opsThemeTypes", "opsThemeChoice", "opsAudioFetch", "opsAudioOverlap", "opsVideoFetch", "opsVideoOverlap", "opsParallelism" })
        {
            Assert.Contains($"<input type=\"radio\" name=\"{group}\"", html, StringComparison.Ordinal);
            Assert.Contains($"chosen('{group}')", html, StringComparison.Ordinal);
        }

        foreach (var box in new[] { "opsVideoCredits", "opsCheckYear", "opsForceSync" })
        {
            Assert.Contains($"id=\"{box}\"", html, StringComparison.Ordinal);
            Assert.Contains($"$('#{box}').checked", html, StringComparison.Ordinal);
        }
    }
}
