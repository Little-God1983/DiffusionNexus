using System.Net;
using DiffusionNexus.Installer.SDK.Models.Configuration;
using DiffusionNexus.Installer.SDK.Models.Entities;
using DiffusionNexus.Installer.SDK.Services;
using DiffusionNexus.UI.Services;
using DiffusionNexus.UI.Services.ConfigurationChecker.Models;
using FluentAssertions;
using Moq;

namespace DiffusionNexus.Tests.InstallerManager;

/// <summary>
/// The view models await <see cref="WorkloadInstallService.InstallSelectedAsync"/> on the UI thread, and the
/// SDK's read and write loops do not leave the caller's context. Since SDK 2.5.0 a large file runs up to eight
/// such loops at once, so the download itself must run on the thread pool, not on the window's thread.
/// </summary>
public sealed class WorkloadInstallServiceDownloadThreadTests : IDisposable
{
    private readonly DirectoryInfo _temp = Directory.CreateTempSubdirectory("dn-download-thread-");

    public void Dispose() { try { _temp.Delete(recursive: true); } catch { /* best effort */ } }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WhenModelsDownloadThenNoRequestIsSentOnTheCallersThread(bool throughDownloadLinks)
    {
        var window = new SynchronizationContext();
        var onCaller = new List<bool>();
        var handler = new StubHandler(_ =>
        {
            lock (onCaller) onCaller.Add(ReferenceEquals(SynchronizationContext.Current, window));
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var model = new ModelDownload { Name = "flux", Destination = "models/vae" };
        if (throughDownloadLinks)
        {
            model.DownloadLinks =
            [
                new ModelDownloadLink { Url = "https://example.invalid/flux-a.safetensors" },
                new ModelDownloadLink { Url = "https://example.invalid/flux-b.safetensors" }
            ];
        }
        else
        {
            model.Url = "https://example.invalid/flux.safetensors";
        }

        var service = new WorkloadInstallService(Mock.Of<IGitService>(), new HttpClient(handler));
        var root = Path.Combine(_temp.FullName, "ComfyUI");
        Directory.CreateDirectory(root);

        var before = SynchronizationContext.Current;
        Task<string> install;
        SynchronizationContext.SetSynchronizationContext(window);
        try
        {
            install = service.InstallSelectedAsync(
                new InstallationConfiguration { ModelDownloads = [model] },
                root,
                selectedNodes: [],
                selectedModels: [new ModelCheckResult { Id = model.Id, Name = model.Name, IsInstalled = false, SearchedPaths = [] }],
                selectedVramGb: 0,
                modelsRootOverride: Path.Combine(root, "models"));
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(before);
        }

        await install;
        onCaller.Should().NotBeEmpty().And.NotContain(true,
            "a busy window would pause every connection of the download");
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(respond(request));
    }
}
