using DiffusionNexus.Domain.Models;
using DiffusionNexus.Inference.Captioning;
using DiffusionNexus.UI.ViewModels;
using DiffusionNexus.UI.ViewModels.Tabs;
using FluentAssertions;
using Moq;

namespace DiffusionNexus.Tests.InstallerManager;

/// <summary>
/// The Captioning tab sent the user to a tile called "Diffusion Nexus Core" after the tile had been
/// renamed. The tile, the backend and the hints have to use one name.
/// </summary>
public sealed class LegacyEngineCoreNameTests
{
    [Fact]
    public void WhenCaptioningTabSendsTheUserToTheTile_ThenItNamesTheTileAsItIsCalled()
    {
        var tile = InstallerPackageCardViewModel.CreateCoreCard();

        CaptioningTabViewModel.ModelsHint.Should().Contain($"→ {tile.Name} → Workloads → Captioning Models");
    }

    [Fact]
    public void WhenCaptioningRunsInProcess_ThenTheBackendCarriesTheNameOfTheTile()
    {
        var backend = new LocalInferenceCaptioningBackend(new Mock<DiffusionNexus.Domain.Services.ICaptioningService>().Object);

        InstallerPackageCardViewModel.CreateCoreCard().Name.Should().StartWith(backend.DisplayName);
        backend.DisplayName.Should().Be(LegacyEngineCore.Name);
    }

    [Fact]
    public void WhenWorkflowsAreDescribed_ThenNoneNamesTheCoreByItsOldName()
    {
        var folder = Path.Combine(AppContext.BaseDirectory, "TestData", "Pipelines");
        var manifests = Directory.GetFiles(folder, "*.json");

        manifests.Should().NotBeEmpty();
        foreach (var manifest in manifests)
        {
            File.ReadAllText(manifest).Should().NotMatchRegex("(?i)diffusion ?nexus core", $"{Path.GetFileName(manifest)} is shown on screen");
        }
    }
}
