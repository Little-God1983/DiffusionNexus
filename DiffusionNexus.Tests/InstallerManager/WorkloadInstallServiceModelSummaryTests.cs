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
/// The install summary says "model(s)": a model with several download links counts once, whatever
/// number of files it has. It used to add each file to the model counts.
/// </summary>
public sealed class WorkloadInstallServiceModelSummaryTests : IDisposable
{
    private readonly DirectoryInfo _temp = Directory.CreateTempSubdirectory("dn-model-summary-");

    public void Dispose() { try { _temp.Delete(recursive: true); } catch { /* best effort */ } }

    [Fact]
    public async Task WhenBothFilesOfAModelArriveThenTheSummaryCountsOneModelDownloaded()
    {
        var summary = await InstallTwoLinkModelAsync(secondFails: false);

        summary.Should().Be("1 model(s) downloaded");
    }

    [Fact]
    public async Task WhenOneFileOfAModelFailsThenTheSummaryCountsOneModelFailedAndNoneDownloaded()
    {
        var summary = await InstallTwoLinkModelAsync(secondFails: true);

        summary.Should().Be("1 model(s) failed");
    }

    private async Task<string> InstallTwoLinkModelAsync(bool secondFails)
    {
        var model = new ModelDownload
        {
            Name = "flux",
            Destination = "models/vae",
            DownloadLinks =
            [
                new ModelDownloadLink { Url = "https://example.invalid/flux-a.safetensors" },
                new ModelDownloadLink { Url = "https://example.invalid/flux-b.safetensors" }
            ]
        };
        var handler = new StubHandler(request =>
            secondFails && request.RequestUri!.AbsolutePath.EndsWith("flux-b.safetensors", StringComparison.Ordinal)
                ? new HttpResponseMessage(HttpStatusCode.NotFound)
                : new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(Enumerable.Range(0, 64).Select(i => (byte)i).ToArray())
                });

        var root = Path.Combine(_temp.FullName, "ComfyUI");
        Directory.CreateDirectory(root);
        var service = new WorkloadInstallService(Mock.Of<IGitService>(), new HttpClient(handler));

        return await service.InstallSelectedAsync(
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
}
