using System.Collections.Concurrent;
using System.Net;
using DiffusionNexus.Installer.SDK.Models.Configuration;
using DiffusionNexus.Installer.SDK.Models.Entities;
using DiffusionNexus.Installer.SDK.Services;
using DiffusionNexus.UI.Services;
using DiffusionNexus.UI.Services.ConfigurationChecker.Models;
using FluentAssertions;
using Moq;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using SdkLogLevel = DiffusionNexus.Installer.SDK.Models.Enums.LogLevel;

namespace DiffusionNexus.Tests.InstallerManager;

/// <summary>
/// The SDK downloader's own log is the only place it says how many connections a file used and why
/// one fell back to a single connection. <see cref="WorkloadInstallService"/> hands it to the app's log
/// through <see cref="SerilogInstallLog"/>, which several connections may call at once.
/// </summary>
public sealed class WorkloadInstallServiceDownloadLogTests : IDisposable
{
    private readonly DirectoryInfo _temp = Directory.CreateTempSubdirectory("dn-download-log-");
    private readonly ConcurrentQueue<LogEvent> _events = new();
    private readonly Logger _logger;

    public WorkloadInstallServiceDownloadLogTests()
    {
        _logger = new LoggerConfiguration()
            .MinimumLevel.Verbose()
            .WriteTo.Sink(new DelegatingSink(_events.Enqueue))
            .CreateLogger();
    }

    public void Dispose()
    {
        _logger.Dispose();
        try { _temp.Delete(recursive: true); } catch { /* best effort */ }
    }

    [Fact]
    public async Task WhenADownloadFailsThenTheSdksLinesReachTheLog()
    {
        await InstallAsync(_ => new HttpResponseMessage(HttpStatusCode.NotFound));

        _events.Should().Contain(e => e.Level == LogEventLevel.Information
            && e.RenderMessage().Contains("Downloading flux.safetensors"));
        _events.Should().Contain(e => e.Level == LogEventLevel.Debug
            && e.RenderMessage().Contains("HTTP GET https://example.invalid/flux.safetensors"));
        _events.Should().Contain(e => e.Level == LogEventLevel.Error
            && e.RenderMessage().Contains("Download failed for flux"),
            "the reason a file failed is what a user report must show");
    }

    [Fact]
    public async Task WhenADownloadCompletesThenItsSuccessLineReachesTheLogAsInformation()
    {
        await InstallAsync(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(Enumerable.Range(0, 64).Select(i => (byte)i).ToArray())
        });

        _events.Should().Contain(e => e.Level == LogEventLevel.Information
            && e.RenderMessage().Contains("Downloaded flux.safetensors"));
    }

    [Theory]
    [InlineData(SdkLogLevel.Trace, LogEventLevel.Verbose)]
    [InlineData(SdkLogLevel.Debug, LogEventLevel.Debug)]
    [InlineData(SdkLogLevel.Info, LogEventLevel.Information)]
    [InlineData(SdkLogLevel.Success, LogEventLevel.Information)]
    [InlineData(SdkLogLevel.Warning, LogEventLevel.Warning)]
    [InlineData(SdkLogLevel.Error, LogEventLevel.Error)]
    [InlineData(SdkLogLevel.Critical, LogEventLevel.Error)]
    public void EachSdkLevelIsWrittenAtTheMatchingSerilogLevel(SdkLogLevel sdkLevel, LogEventLevel expected)
    {
        new SerilogInstallLog(_logger).Report(new InstallLogEntry { Level = sdkLevel, Message = "line" });

        _events.Should().ContainSingle().Which.Level.Should().Be(expected);
    }

    [Fact]
    public async Task WhenSeveralConnectionsReportAtOnceThenEveryLineIsWritten()
    {
        var log = new SerilogInstallLog(_logger);

        await Task.WhenAll(Enumerable.Range(0, 8).Select(i => Task.Run(() =>
        {
            for (var n = 0; n < 50; n++)
                log.Report(new InstallLogEntry { Level = SdkLogLevel.Info, Message = $"connection {i} line {n}" });
        })));

        _events.Should().HaveCount(400);
    }

    private async Task InstallAsync(Func<HttpRequestMessage, HttpResponseMessage> respond)
    {
        var model = new ModelDownload
        {
            Name = "flux",
            Destination = "models/vae",
            Url = "https://example.invalid/flux.safetensors"
        };
        var root = Path.Combine(_temp.FullName, "ComfyUI");
        Directory.CreateDirectory(root);

        var service = new WorkloadInstallService(Mock.Of<IGitService>(), new HttpClient(new StubHandler(respond)))
        {
            DownloadLogger = _logger
        };

        await service.InstallSelectedAsync(
            new InstallationConfiguration { ModelDownloads = [model] },
            root,
            selectedNodes: [],
            selectedModels: [new ModelCheckResult { Id = model.Id, Name = model.Name, IsInstalled = false, SearchedPaths = [] }],
            selectedVramGb: 0,
            modelsRootOverride: Path.Combine(root, "models"));
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(respond(request));
    }

    /// <summary>Forwards every emitted event to a delegate, like the one in <c>CheckScoreAdapterTests</c>.</summary>
    private sealed class DelegatingSink(Action<LogEvent> write) : ILogEventSink
    {
        public void Emit(LogEvent logEvent) => write(logEvent);
    }
}
