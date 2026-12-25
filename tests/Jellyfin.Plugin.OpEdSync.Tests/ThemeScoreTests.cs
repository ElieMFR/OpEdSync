using System;
using System.Collections.ObjectModel;
using System.Linq;
using Jellyfin.Plugin.OpEdSync.Configuration;
using Jellyfin.Plugin.OpEdSync.Models;
using Xunit;

namespace Jellyfin.Plugin.OpEdSync.Tests;

// 2026-12-25: a mutation run showed that the points of the score could be changed, even turned into bonuses, without
// any test failing. These tests pin each value and each key of the order.
public class ThemeScoreTests
{
    [Theory]
    [InlineData(VideoSource.BD, OverlapType.None, true, false, false, 0)]
    [InlineData(VideoSource.BD, OverlapType.Over, true, false, false, 20)]
    [InlineData(VideoSource.BD, OverlapType.Transition, true, false, false, 15)]
    [InlineData(VideoSource.LD, OverlapType.None, true, false, false, 10)]
    [InlineData(VideoSource.VHS, OverlapType.None, true, false, false, 10)]
    [InlineData(VideoSource.WEB, OverlapType.None, true, false, false, 5)]
    [InlineData(VideoSource.RAW, OverlapType.None, true, false, false, 5)]
    [InlineData(VideoSource.BD, OverlapType.None, false, false, false, 10)]
    [InlineData(VideoSource.BD, OverlapType.None, true, true, false, 10)]
    [InlineData(VideoSource.BD, OverlapType.None, true, false, true, 50)]
    [InlineData(VideoSource.WEB, OverlapType.Over, false, true, true, 95)]
    public void Rate_AddsThePointsOfEachDefect(VideoSource source, OverlapType overlap, bool creditless, bool nsfw, bool spoiler, double expected)
    {
        Assert.Equal(expected, ThemeSelection.Rate(Row(source, overlap, creditless, nsfw, spoiler)));
    }

    [Theory]
    [InlineData(OverlapType.None, 0)]
    [InlineData(OverlapType.Over, 20)]
    [InlineData(OverlapType.Transition, 15)]
    public void ListeningPenalty_OnlyCountsTheOverlap(OverlapType overlap, double expected)
    {
        Assert.Equal(expected, ThemeSelection.ListeningPenalty(Row(VideoSource.WEB, overlap, false, true, true)));
    }

    // Same quality for the ear and same number: the video quality decides, then the order of AnimeThemes.
    [Fact]
    public void Latest_BreaksATie_ByVideoQuality_ThenByTheOrderOfAnimeThemes()
    {
        var anime = Make(Theme(1, false), Theme(2, true), Theme(3, true));

        var rows = ThemeSelection.Order(anime, MediaType.Audio, new MediaTypeConfiguration { Choice = ThemeChoice.Latest });

        Assert.Equal([2, 3, 1], rows.Select(it => it.Theme.Id));
    }

    [Fact]
    public void Number_UsesTheSequence_WhenTheSlugIsMissing()
    {
        Assert.Equal(4, ThemeSelection.Number(new AnimeTheme(1, ThemeType.OP, 4, null, null!, [])));
    }

    [Theory]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData("folder/")]
    [InlineData("a\0b")]
    public void SafeBaseName_RefusesWhatIsNoFileName(string name)
    {
        Assert.Null(ThemeFileRules.SafeBaseName(name));
    }

    [Fact]
    public void MissingArguments_AreRefusedByName()
    {
        var anime = Make();
        var settings = new MediaTypeConfiguration();

        Assert.Throws<ArgumentNullException>("anime", () => ThemeSelection.Order(null!, MediaType.Audio, settings));
        Assert.Throws<ArgumentNullException>("settings", () => ThemeSelection.Order(anime, MediaType.Audio, null!));
        Assert.Throws<ArgumentNullException>("theme", () => ThemeSelection.Number(null!));
        Assert.Throws<ArgumentNullException>("theme", () => ThemeSelection.Rate(null!));
        Assert.Throws<ArgumentNullException>("theme", () => ThemeSelection.ListeningPenalty(null!));
    }

    private static Anime Make(params AnimeTheme[] themes) => new(1, "A", "a", 2020, [], new Collection<AnimeTheme>(themes));

    private static AnimeTheme Theme(int id, bool creditless)
    {
        var row = Row(VideoSource.BD, OverlapType.None, creditless, false, false);
        return new AnimeTheme(id, ThemeType.OP, null, null, "OP1", [row.Entry]);
    }

    private static FlattenedTheme Row(VideoSource source, OverlapType overlap, bool creditless, bool nsfw, bool spoiler)
    {
        var audio = new Audio("f", "https://a/1");
        var video = new Video(1, "f", source, overlap, "https://v/1", creditless, audio);
        var entry = new AnimeThemeEntry(1, 1, nsfw, spoiler, [video]);
        return new FlattenedTheme(new AnimeTheme(1, ThemeType.OP, null, null, "OP1", [entry]), entry, video, audio);
    }
}
