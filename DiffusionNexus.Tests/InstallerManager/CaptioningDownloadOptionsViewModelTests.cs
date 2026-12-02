using DiffusionNexus.Domain.Enums;
using DiffusionNexus.Domain.Utilities;
using DiffusionNexus.Inference.Captioning;
using DiffusionNexus.UI.ViewModels;
using FluentAssertions;

namespace DiffusionNexus.Tests.InstallerManager;

/// <summary>
/// The download window of a captioning model names and checks the space of both files it fetches:
/// the model and its mmproj. It named the model alone for the models without VRAM tiers.
/// </summary>
public sealed class CaptioningDownloadOptionsViewModelTests
{
    private static readonly CaptioningModelManager Manager = new(Path.Combine(Path.GetTempPath(), "no-captioning-models"), null);

    private static CaptioningDownloadOptionsViewModel Create(CaptioningModelType type) => new(
        Manager,
        type,
        CaptioningModelManager.GetSupportedVramTiers(type),
        [new CaptioningModelManager.DownloadDestination(@"C:\models", "models", FreeSpaceResult.Known(long.MaxValue / 4), true)]);

    [Theory]
    [InlineData(CaptioningModelType.LLaVA_v1_6_34B, 20_658_710_784 + 699_985_504)]
    [InlineData(CaptioningModelType.Qwen2_5_VL_7B, 4_683_072_384 + 1_354_163_040)]
    [InlineData(CaptioningModelType.Qwen3_VL_8B, 5_027_784_800 + 1_159_029_824)]
    public void WhenModelHasNoVramTiers_ThenRequiredSpaceCountsModelAndMmproj(CaptioningModelType type, long expected)
    {
        var vm = Create(type);

        vm.Destinations[0].RequiredBytes.Should().Be(expected);
        vm.RequiredSpaceLabel.Should().Be($"Required: {expected / (1024d * 1024 * 1024):F1} GB (model + mmproj)");
    }

    /// <summary>The sizes of the files on HuggingFace. The table had GiB figures entered as GB, 0.4 to 0.7 GB too low.</summary>
    [Theory]
    [InlineData(8, 5_027_785_824 + 752_290_272)]
    [InlineData(12, 5_851_114_592 + 1_159_030_368)]
    [InlineData(16, 6_725_901_408 + 1_159_030_368)]
    [InlineData(24, 8_709_520_480 + 1_159_030_368)]
    [InlineData(32, 8_709_520_480 + 1_159_030_368)]
    public void WhenModelIsNsfwCaptionV4_ThenRequiredSpaceIsWhatIsDownloaded(int vramGb, long expected)
    {
        var vm = Create(CaptioningModelType.Qwen3_VL_8B_NSFW_Caption_V4);

        vm.SelectedVramGb = vramGb;

        vm.Destinations[0].RequiredBytes.Should().Be(expected);
    }

    [Fact]
    public void WhenModelHasVramTiers_ThenRequiredSpaceIsTheTotalOfTheTier()
    {
        var vm = Create(CaptioningModelType.Qwen3_VL_8B_Abliterated_Caption);

        vm.SelectedVramGb = 16;

        vm.Destinations[0].RequiredBytes.Should().Be(
            Manager.GetExpectedTierTotalBytes(CaptioningModelType.Qwen3_VL_8B_Abliterated_Caption, 16));
    }
}
