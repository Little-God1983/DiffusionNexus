using DiffusionNexus.Installer.SDK.Services.Installation.Utilities;
using DiffusionNexus.UI.Services;
using FluentAssertions;

namespace DiffusionNexus.Tests.InstallerManager;

/// <summary>
/// Tests for <see cref="WorkloadInstallService.TallyDownload"/> and
/// <see cref="WorkloadInstallService.DescribeDownload"/>, the mapping from the SDK's
/// <see cref="FileDownloadResult"/> onto this service's success/fail counters and
/// progress text.
///
/// SDK 1.2.34 replaced <c>DownloadSingleFileAsync</c>'s <c>bool</c> return with
/// <see cref="FileDownloadResult"/>. The bool conflated two pairs of distinct events:
/// downloaded vs. already-present (both <c>true</c>), and failed vs. skipped-by-user
/// (both <c>false</c>). The second conflation was a live bug — pressing Skip reported
/// "Failed to download X" and incremented the failure count.
/// </summary>
public class WorkloadInstallServiceDownloadResultTests
{
    private static FileDownloadResult Result(
        FileDownloadOutcome outcome, string? error = null, string? warning = null)
        => new() { Outcome = outcome, ErrorMessage = error, Warning = warning };

    #region TallyDownload

    [Theory]
    [InlineData(FileDownloadOutcome.Downloaded)]
    [InlineData(FileDownloadOutcome.AlreadyPresent)]
    public void WhenFilePresentThenCountsAsSuccess(FileDownloadOutcome outcome)
    {
        WorkloadInstallService.TallyDownload(Result(outcome)).Should().Be((1, 0));
    }

    [Fact]
    public void WhenDownloadFailedThenCountsAsFailure()
    {
        WorkloadInstallService.TallyDownload(Result(FileDownloadOutcome.Failed))
            .Should().Be((0, 1));
    }

    /// <summary>
    /// The regression this fix exists for: a user skip is neither a success nor a
    /// failure. Under the old bool return this asserted (0, 1).
    /// </summary>
    [Fact]
    public void WhenUserSkippedThenCountsAsNeitherSuccessNorFailure()
    {
        WorkloadInstallService.TallyDownload(Result(FileDownloadOutcome.SkippedByUser))
            .Should().Be((0, 0));
    }

    #endregion

    #region TallyModel

    /// <summary>
    /// The install summary counts models, so a model of several files counts once: failed when any file
    /// failed, downloaded when at least one arrived and none failed, neither when every file was skipped.
    /// </summary>
    [Theory]
    [InlineData(2, 0, 1, 0)]
    [InlineData(1, 1, 0, 1)]
    [InlineData(0, 2, 0, 1)]
    [InlineData(0, 0, 0, 0)]
    public void AModelOfSeveralFilesCountsOnce(int filesOk, int filesFailed, int modelOk, int modelFailed)
    {
        WorkloadInstallService.TallyModel(filesOk, filesFailed).Should().Be((modelOk, modelFailed));
    }

    #endregion

    #region DescribeDownload

    [Fact]
    public void WhenDownloadedThenMessageSaysDownloaded()
    {
        WorkloadInstallService.DescribeDownload("flux.safetensors", Result(FileDownloadOutcome.Downloaded))
            .Should().Be("Downloaded flux.safetensors");
    }

    [Fact]
    public void WhenAlreadyPresentThenMessageDistinguishesFromFreshDownload()
    {
        WorkloadInstallService.DescribeDownload("flux.safetensors", Result(FileDownloadOutcome.AlreadyPresent))
            .Should().Be("flux.safetensors already present");
    }

    [Fact]
    public void WhenUserSkippedThenMessageSaysSkippedNotFailed()
    {
        WorkloadInstallService.DescribeDownload("flux.safetensors", Result(FileDownloadOutcome.SkippedByUser))
            .Should().Be("Skipped flux.safetensors");
    }

    [Fact]
    public void WhenFailedWithoutErrorMessageThenMessageIsBare()
    {
        WorkloadInstallService.DescribeDownload("flux.safetensors", Result(FileDownloadOutcome.Failed))
            .Should().Be("Failed to download flux.safetensors");
    }

    [Fact]
    public void WhenFailedWithErrorMessageThenMessageIncludesIt()
    {
        var result = Result(FileDownloadOutcome.Failed, error: "404 Not Found");

        WorkloadInstallService.DescribeDownload("flux.safetensors", result)
            .Should().Be("Failed to download flux.safetensors: 404 Not Found");
    }

    /// <summary>
    /// A size-verification warning is advisory — it annotates the message but must not
    /// turn a completed download into a failure.
    /// </summary>
    [Fact]
    public void WhenDownloadCarriesWarningThenWarningIsAppendedToSuccessMessage()
    {
        var result = Result(FileDownloadOutcome.Downloaded, warning: "size unverifiable");

        WorkloadInstallService.DescribeDownload("flux.safetensors", result)
            .Should().Be("Downloaded flux.safetensors (size unverifiable)");
    }

    #endregion

    #region DescribeMultiFileDownload

    /// <summary>
    /// A model with several links used to say only how many files failed. The first failed file's
    /// reason is what the user can act on.
    /// </summary>
    [Fact]
    public void WhenAFileOfSeveralFailedWithAReasonThenTheMessageNamesIt()
    {
        WorkloadInstallService.DescribeMultiFileDownload("flux", success: 1, fail: 1, firstError: "404 Not Found")
            .Should().Be("Failed to download 1 file(s) for flux: 404 Not Found");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void WhenAFileOfSeveralFailedWithoutAReasonThenTheMessageIsAsBefore(string? firstError)
    {
        WorkloadInstallService.DescribeMultiFileDownload("flux", success: 0, fail: 2, firstError)
            .Should().Be("Failed to download 2 file(s) for flux");
    }

    [Fact]
    public void WhenEveryFileOfSeveralArrivedThenTheMessageSaysDownloaded()
    {
        WorkloadInstallService.DescribeMultiFileDownload("flux", success: 2, fail: 0, firstError: null)
            .Should().Be("Downloaded flux");
    }

    [Fact]
    public void WhenEveryFileOfSeveralWasSkippedThenTheMessageSaysSkipped()
    {
        WorkloadInstallService.DescribeMultiFileDownload("flux", success: 0, fail: 0, firstError: null)
            .Should().Be("Skipped flux");
    }

    #endregion
}
