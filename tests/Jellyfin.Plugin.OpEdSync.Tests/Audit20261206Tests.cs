using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Reflection.Emit;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.OpEdSync.Api;
using Jellyfin.Plugin.OpEdSync.Configuration;
using Jellyfin.Plugin.OpEdSync.Models;
using Jellyfin.Plugin.OpEdSync.Reports;
using Jellyfin.Plugin.OpEdSync.Web;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaEncoding;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.OpEdSync.Tests;

// Audit 2026-12-06 (jf-ameliorer), points 1 to 9 and 13. Node runs the page and injected scripts: the CI runner has it.
public class Audit20261206Tests
{
    // 1: without ffmpeg the theme was downloaded, then the conversion could not start, on every run.
    [Fact]
    public async Task WithoutFfmpeg_NothingIsDownloaded()
    {
        var requests = 0;
        var handler = new Handler(_ =>
        {
            requests++;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("audio") };
        });
        var downloader = new AnimeThemesDownloader(DispatchProxy.Create<IMediaEncoder, EncoderWithoutPath>(), Unused<ILibraryManager>(), new Factory(handler), NullLogger<AnimeThemesDownloader>.Instance);
        using var folder = new TempFolder();

        var result = await downloader.Download(MediaType.Audio, "https://api.animethemes.test/a.ogg", new Series { Path = folder.Path }, "theme-music/a__50.mp3", 0.5, CancellationToken.None);

        Assert.Equal(DownloadResult.Failed, result);
        Assert.Equal(0, requests);
    }

    // 2: deleting a file that is in use threw out of RemoveFiles, and a download that had worked was reported as failed.
    // The lock only holds on Windows; elsewhere the delete succeeds and the test checks that nothing is thrown.
    [Fact]
    public void AFileInUse_DoesNotMakeRemoveFilesThrow()
    {
        using var folder = new TempFolder();
        var directory = System.IO.Path.Combine(folder.Path, "theme-music");
        Directory.CreateDirectory(directory);
        var locked = System.IO.Path.Combine(directory, "Show-OP1__50.mp3");
        var free = System.IO.Path.Combine(directory, "Show-OP2__50.mp3");
        File.WriteAllText(locked, "x");
        File.WriteAllText(free, "x");
        var downloader = new AnimeThemesDownloader(Unused<IMediaEncoder>(), Unused<ILibraryManager>(), Unused<IHttpClientFactory>(), NullLogger<AnimeThemesDownloader>.Instance);
        var report = new RunReport();

        using (new FileStream(locked, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            downloader.RemoveFiles(new Series { Path = folder.Path }, MediaType.Audio, existing => existing, report);
        }

        Assert.False(File.Exists(free));
    }

    // 3: after an ID was added, the last run's "no ID" still showed.
    [Fact]
    public void AnItemThatNowHasAnId_IsNotShownAsWithoutId()
    {
        var series = new Series { Id = Guid.NewGuid() };
        var lastRun = new RunSummary { Reasons = { [series.Id] = MissingReason.NoId } };

        Assert.Equal(MissingReason.NotAnalysed, StatsService.ClassifyMissing(series, () => true, lastRun));
        Assert.Equal(MissingReason.NoId, StatsService.ClassifyMissing(series, () => false, lastRun));
    }

    // 4: only theme songs were looked at; an item with a plugin video counted as not coming from the plugin.
    [Fact]
    public void APluginVideo_CountsAsFromThePlugin()
    {
        var video = new MediaBrowser.Controller.Entities.Video { Path = "/a/backdrops/Show-OP1__50.webm" };
        var foreign = new MediaBrowser.Controller.Entities.Audio.Audio { Path = "/a/theme-music/theme.mp3" };

        Assert.True(StatsService.IsFromPlugin([], [video]));
        Assert.False(StatsService.IsFromPlugin([foreign], []));
    }

    // 5: a quote in a library name ended the data-name attribute.
    [Fact]
    public void EscapeHtml_EscapesQuotes()
    {
        var html = ReadResource("Jellyfin.Plugin.OpEdSync.Configuration.configPage.html");
        var start = html.IndexOf("function escapeHtml", StringComparison.Ordinal);
        var end = html.IndexOf("function duration", start, StringComparison.Ordinal);
        // innerHTML as a browser gives it: text nodes escape & < > only.
        var script = """
            var document = { createElement: function () {
                var div = { set textContent(v) { div._t = v; }, get innerHTML() { return div._t.replace(/&/g, '&amp;').replace(/</g, '&lt;').replace(/>/g, '&gt;'); } };
                return div;
            } };
            """ + html[start..end] + """
            console.log(escapeHtml('films "hd" & it' + String.fromCharCode(39) + 's'));
            """;
        var output = RunNode(script);

        Assert.DoesNotContain("\"", output, StringComparison.Ordinal);
        Assert.Contains("films &quot;hd&quot; &amp; it&#39;s", output, StringComparison.Ordinal);
    }

    // 6: an invalid inclusion pattern (older settings) selected every library.
    [Fact]
    public void AnInvalidInclusionPattern_SelectsNothing()
    {
        var selector = new LibrarySelector(Unused<ILibraryManager>(), NullLogger<LibrarySelector>.Instance);
        var library = new Series { Name = "Anime" };

        Assert.False(selector.IsIncluded(library, new PluginConfiguration { UseLibraryList = false, IncludeLibraries = "(" }));
        Assert.True(selector.IsIncluded(library, new PluginConfiguration { UseLibraryList = false, IncludeLibraries = string.Empty }));
        Assert.True(selector.IsIncluded(library, new PluginConfiguration { UseLibraryList = false, IncludeLibraries = "^Ani" }));
    }

    // 7: the injection into index.html had no test.
    [Fact]
    public void Transform_InsertsTheScriptOnceBeforeTheEndOfBody()
    {
        var once = IndexHtmlTransformation.Transform(new FileTransformationPayload { Contents = "<html><body><p>x</p></body></html>" });
        var twice = IndexHtmlTransformation.Transform(new FileTransformationPayload { Contents = once });

        Assert.Contains("<script data-opedsync=\"exoplayer-fix\">", once, StringComparison.Ordinal);
        Assert.True(once.IndexOf("</script></body>", StringComparison.Ordinal) > 0);
        Assert.Equal(once, twice);
    }

    [Theory]
    [InlineData("")]
    [InlineData("<html>no end of body</html>")]
    public void Transform_LeavesAPageWithoutBodyAlone(string contents)
        => Assert.Equal(contents, IndexHtmlTransformation.Transform(new FileTransformationPayload { Contents = contents }));

    // 7: the injected script only does something when window.ExoPlayer appears, and only patches play once.
    [Fact]
    public void TheScript_PatchesExoPlayerOnce_AndStillCallsPlay()
    {
        var output = RunExoPlayerScript(out _);

        Assert.Equal("1", output["plays"]);
        Assert.Equal("true", output["patched"]);
    }

    // 8: viewshow went to document, where jellyfin-web's own listener fails; it goes to body and bubbles up.
    [Fact]
    public void TheViewShowEvent_IsSentToBody_NotToDocument()
    {
        var output = RunExoPlayerScript(out _);

        Assert.Equal("body", output["target"]);
        Assert.Equal("true", output["bubbles"]);
    }

    // 9: a registration that failed said "restart Jellyfin", which cannot help.
    [Fact]
    public async Task AFailedRegistration_IsReported_NotLeftAsAMissingRestart()
    {
        var assemblyName = new AssemblyName("Jellyfin.Plugin.FileTransformation");
        var assembly = AssemblyBuilder.DefineDynamicAssembly(assemblyName, AssemblyBuilderAccess.Run);
        var type = assembly.DefineDynamicModule("m").DefineType("Jellyfin.Plugin.FileTransformation.PluginInterface", TypeAttributes.Public | TypeAttributes.Class);
        var method = type.DefineMethod("RegisterTransformation", MethodAttributes.Public | MethodAttributes.Static, typeof(void), [typeof(object)]);
        method.GetILGenerator().Emit(OpCodes.Ret);
        type.CreateType();

        var logger = new MessageLogger();
        IHostedService registration = new ExoPlayerFixRegistration(logger);
        await registration.StartAsync(CancellationToken.None);

        // object has no string indexer: building the payload throws, which is a failure and not a missing plugin.
        Assert.False(ExoPlayerFixRegistration.IsActive);
        Assert.True(ExoPlayerFixRegistration.HasFailed);
        Assert.DoesNotContain(logger.Messages, message => message.Contains("not found", StringComparison.Ordinal));
    }

    private sealed class MessageLogger : ILogger<ExoPlayerFixRegistration>
    {
        public List<string> Messages { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Messages.Add(formatter(state, exception));
    }

    // 13: a user file such as Opening__2.mp3 looked like a plugin file and could be deleted.
    [Theory]
    [InlineData("Opening__2.mp3")]
    [InlineData("Ending__50.webm")]
    [InlineData("my-opening__10.mp3")]
    public void AUserFileWithAVolumeSuffix_IsNotAPluginFile(string name)
    {
        Assert.False(ThemeFileRules.IsPluginFile(name));
        Assert.Empty(ThemeFileRules.FilesToRemove([name], []));
    }

    [Theory]
    [InlineData("Bleach-OP1__50.mp3")]
    [InlineData("Bleach2022-ED12__0.mp3")]
    [InlineData("Show-OP1v2__100.webm")]
    [InlineData("Show-OP1-NCBD1080__50.webm")]
    [InlineData("Show-OP__50.mp3")]
    public void AnimeThemesNames_AreStillPluginFiles(string name)
        => Assert.True(ThemeFileRules.IsPluginFile(name));

    private static Dictionary<string, string> RunExoPlayerScript(out string raw)
    {
        var source = ReadResource("Jellyfin.Plugin.OpEdSync.Web.exoPlayerFix.js");
        var harness = """
            var plays = 0;
            var log = {};
            function target(name) { return { dispatchEvent: function (e) { log.target = name; log.bubbles = String(e.bubbles); return true; } }; }
            var document = target('document');
            document.body = target('body');
            var window = {};
            (function () {
            """ + source + """
            })();
            window.ExoPlayer = { play: function () { plays++; }, playbackManager: {} };
            window.ExoPlayer.play({});
            console.log(JSON.stringify({ plays: String(plays), patched: String(window.ExoPlayer.opEdSyncPatched), target: log.target, bubbles: log.bubbles }));
            """;
        raw = RunNode(harness);
        return System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(raw.Trim())!;
    }

    private static string RunNode(string script)
    {
        using var folder = new TempFolder();
        var file = System.IO.Path.Combine(folder.Path, "probe.js");
        File.WriteAllText(file, script);
        var start = new ProcessStartInfo("node", ["--no-warnings", file]) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEnd();
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, "node failed: " + error);
        return output;
    }

    private static string ReadResource(string name)
    {
        using var stream = typeof(Plugin).Assembly.GetManifestResourceStream(name)!;
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    private static T Unused<T>()
        where T : class
        => DispatchProxy.Create<T, SharedFolderTests.UnusedProxy>();

    public class EncoderWithoutPath : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
            => targetMethod?.Name == "get_EncoderPath" ? string.Empty : throw new NotSupportedException(targetMethod?.Name);
    }

    private sealed class TempFolder : IDisposable
    {
        public TempFolder()
        {
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "opedsync-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path);
        }

        public string Path { get; }

        public void Dispose()
        {
            try
            {
                Directory.Delete(Path, true);
            }
            catch (IOException)
            {
            }
        }
    }

    private sealed class Factory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, false) { BaseAddress = new Uri("https://api.animethemes.test") };
    }

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(answer(request));
    }
}
