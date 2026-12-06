using DiffusionNexus.Domain.Services;
using DiffusionNexus.Service.Services;
using FluentAssertions;

namespace DiffusionNexus.Tests.Services.Updates;

/// <summary>
/// Behavioural tests for <see cref="AIToolkitUpdateService"/> through the injected
/// <see cref="IProcessRunner"/> seam (issue #439): the in-flight-collapse race, the
/// pull → package-reinstall ordering, and that the venv isolation profile is still
/// applied to the environment passed to each process.
/// </summary>
public class AIToolkitUpdateServiceTests : IDisposable
{
    private readonly string _root;

    public AIToolkitUpdateServiceTests()
    {
        _root = Path.Combine(Path.GetTempPath(), $"aitk_update_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    // ── In-flight collapse ──

    [Fact]
    public async Task WhenManyConcurrentChecksForSamePathThenGitFetchLaunchesExactlyOnce()
    {
        Directory.CreateDirectory(Path.Combine(_root, ".git"));

        var gate = new TaskCompletionSource();
        var runner = new RecordingProcessRunner(
            responder: (_, args, _) => args == "rev-parse --abbrev-ref HEAD"
                ? new ProcessResult(0, "main", string.Empty)
                : new ProcessResult(0, string.Empty, string.Empty),
            fetchGate: gate);

        var service = new AIToolkitUpdateService(runner);

        var first = service.CheckForUpdatesAsync(_root);
        runner.CountByArguments("fetch --all").Should().Be(1);

        var rest = Enumerable.Range(0, 15)
            .Select(_ => service.CheckForUpdatesAsync(_root))
            .ToArray();

        gate.SetResult();
        await Task.WhenAll(new[] { first }.Concat(rest));

        runner.CountByArguments("fetch --all").Should()
            .Be(1, "16 concurrent same-key checks must collapse to a single git fetch");
    }

    // ── Update ordering: git pull → packages of the pulled version → check ──

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WhenUpdatePullsChangesThenInstallsOnlyTheRequirementsAfterThePull(bool withUv)
    {
        CreateToolkit(withUv);
        var runner = new RecordingProcessRunner(responder: HeadChangesResponder());

        var result = await new AIToolkitUpdateService(runner).UpdateAsync(_root);

        result.Success.Should().BeTrue();
        result.NewHash.Should().Be("bbbbbbb");
        result.Message.Should().Be("Update completed successfully");

        var pull = runner.IndexOf(i =>
            i.Arguments == "pull --ff-only origin main" && i.WorkingDirectory == _root);
        var uninstall = runner.IndexOf(i => i.Arguments.Contains("pip uninstall"));
        var install = runner.IndexOf(i => i.Arguments.Contains("pip install"));
        var check = runner.IndexOf(i => i.Arguments.EndsWith("pip check"));

        pull.Should().BeGreaterThanOrEqualTo(0);
        uninstall.Should().BeGreaterThan(pull);
        install.Should().BeGreaterThan(uninstall, "the requirements bring back what they need");
        check.Should().BeGreaterThan(install, "what was installed is checked at the end");

        // Issue #689: a separate "transformers -U" lifted packages the requirements do not name
        // (kernels), and nothing brought those back.
        runner.Invocations.Where(i => i.Arguments.Contains("pip install")).Should().ContainSingle(
            "the requirements of the pulled version alone decide the packages")
            .Which.Arguments.Should().EndWith($"-r \"{Path.Combine(_root, "requirements.txt")}\"");
    }

    // uv swaps a changed git commit by itself and changes nothing when it cannot resolve; pip keeps
    // the old commit while the version number stays the same. Other packages of a newer transformers
    // (httpx2 ...) stay: a package the user added may need them.
    [Theory]
    [InlineData(true, "pip uninstall kernels")]
    [InlineData(false, "-u -m pip uninstall diffusers kernels -y")]
    public async Task WhenPackagesAreUpdatedThenOnlyWhatTheRequirementsWouldLeaveWrongIsUninstalled(bool withUv, string expected)
    {
        CreateToolkit(withUv);
        var runner = new RecordingProcessRunner(responder: HeadChangesResponder());

        await new AIToolkitUpdateService(runner).UpdateAsync(_root);

        runner.Invocations.Where(i => i.Arguments.Contains("pip uninstall"))
            .Should().ContainSingle().Which.Arguments.Should().Be(expected);
    }

    // With pip the old diffusers goes before the new one is there, so a download that fails leaves a
    // toolkit that does not start. Most pulls do not change the commit: then nothing has to go.
    [Theory]
    [InlineData("git+https://github.com/huggingface/diffusers.git@c943837", "c943837", "kernels")]
    [InlineData("git+https://github.com/huggingface/diffusers.git@c943837", "8600b4c", "diffusers kernels")]
    [InlineData("#git+https://github.com/huggingface/diffusers.git@c943837", "c943837", "diffusers kernels")]
    [InlineData("git+https://github.com/huggingface/diffusers.git", "c943837", "diffusers kernels")]
    [InlineData("diffusers==0.36.0", null, "diffusers kernels")]
    public async Task WhenTheInstalledDiffusersIsTheCommitAskedForThenPipKeepsIt(
        string requirement, string? installedCommit, string uninstalled)
    {
        CreateToolkit(withUv: false);
        // As in the toolkit: requirements.txt only names the file with the packages.
        File.WriteAllText(Path.Combine(_root, "requirements.txt"), "-r requirements_base.txt\nscipy==1.12.0");
        File.WriteAllText(Path.Combine(_root, "requirements_base.txt"), $"safetensors\n{requirement}\n");
        var info = InstallDistInfo("diffusers-0.36.0", withRecord: true);
        if (installedCommit is not null)
            File.WriteAllText(Path.Combine(info, "direct_url.json"),
                $$$"""{"url":"https://github.com/huggingface/diffusers","vcs_info":{"vcs":"git","commit_id":"{{{installedCommit}}}"}}""");
        var runner = new RecordingProcessRunner(responder: HeadChangesResponder());

        await new AIToolkitUpdateService(runner).UpdateAsync(_root);

        runner.Invocations.Single(i => i.Arguments.Contains("pip uninstall"))
            .Arguments.Should().Be($"-u -m pip uninstall {uninstalled} -y");
    }

    [Fact]
    public async Task WhenAnUpdateRunsThenItsFileWorkIsNotDoneOnTheCallersThread()
    {
        // The caller is the window: copying the headers or deleting a package folder must not hold it.
        CreateToolkit(withUv: true);
        var head = HeadChangesResponder();
        var onCaller = new List<bool>();
        var window = new SynchronizationContext();
        var runner = new RecordingProcessRunner(responder: (exe, args, dir) =>
        {
            onCaller.Add(ReferenceEquals(SynchronizationContext.Current, window));
            return head(exe, args, dir);
        });

        var before = SynchronizationContext.Current;
        Task<UpdateResult> update;
        SynchronizationContext.SetSynchronizationContext(window);
        try
        {
            update = new AIToolkitUpdateService(runner).UpdateAsync(_root);
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(before);
        }

        (await update).Success.Should().BeTrue();
        onCaller.Should().NotBeEmpty().And.NotContain(true);
    }

    [Fact]
    public async Task WhenTheLeftoverCannotBeRemovedThenTheUpdateIsNotASuccess()
    {
        CreateToolkit(withUv: true);
        var runner = new RecordingProcessRunner(responder: FailingAt("pip uninstall", "Access is denied"));

        var result = await new AIToolkitUpdateService(runner).UpdateAsync(_root);

        result.Success.Should().BeFalse();
        result.Message.Should().Contain("Access is denied");
    }

    // ── Packages that are not finished stay an available update ──

    [Theory]
    [InlineData("pip uninstall")]
    [InlineData("pip install")]
    public async Task WhenThePackagesFailThenTheUpdateStaysAvailableUntilOneSucceeds(string failingStep)
    {
        CreateToolkit(withUv: true);

        (await new AIToolkitUpdateService(new RecordingProcessRunner(responder: FailingAt(failingStep, "broken")))
            .UpdateAsync(_root)).Success.Should().BeFalse();

        // A new service each time: the app was restarted in between. No commit is behind any more.
        var upToDate = new RecordingProcessRunner(responder: NoChangesResponder());
        var afterFailure = await new AIToolkitUpdateService(upToDate).CheckForUpdatesAsync(_root);
        afterFailure.IsUpdateAvailable.Should().BeTrue();
        afterFailure.Summary.Should().Be("The Python packages need an update");

        (await new AIToolkitUpdateService(upToDate).UpdateAsync(_root)).Success.Should().BeTrue();
        var afterSuccess = await new AIToolkitUpdateService(upToDate).CheckForUpdatesAsync(_root);
        afterSuccess.IsUpdateAvailable.Should().BeFalse();
        afterSuccess.Summary.Should().Be("Up to date");
    }

    [Fact]
    public async Task WhenOnlyTheCheckFailsThenTheUpdateDoesNotStayAvailable()
    {
        // The requirements are installed, so another press would change nothing: a package the user
        // added may never fit, and the button must not stay for that.
        CreateToolkit(withUv: true);

        var result = await new AIToolkitUpdateService(
            new RecordingProcessRunner(responder: FailingAt("pip check", "broken"))).UpdateAsync(_root);

        result.Success.Should().BeFalse();
        result.IsUpToDate.Should().BeTrue("the button goes now, not only at the next start");
        (await new AIToolkitUpdateService(new RecordingProcessRunner(responder: NoChangesResponder()))
            .CheckForUpdatesAsync(_root)).IsUpdateAvailable.Should().BeFalse();
    }

    [Fact]
    public async Task WhenTheAppIsClosedDuringThePackagesThenTheNextStartKnows()
    {
        CreateToolkit(withUv: true);
        var marker = Path.Combine(_root, "venv", AIToolkitUpdateService.PackagesPendingMarker);
        var head = HeadChangesResponder();
        var seen = new List<bool>();
        var runner = new RecordingProcessRunner(responder: (exe, args, dir) =>
        {
            if (args.Contains("pip uninstall") || args.Contains("pip install") || args.EndsWith("pip check"))
                seen.Add(File.Exists(marker));
            return head(exe, args, dir);
        });

        await new AIToolkitUpdateService(runner).UpdateAsync(_root);

        seen.Should().Equal([true, true, false], "the packages are finished once the requirements are installed");
        File.Exists(marker).Should().BeFalse();
    }

    // ── Package info that a file held during an update left behind ──

    [Theory]
    [InlineData("tqdm-4.60.0", "tqdm-4.67.3")]
    [InlineData("Huggingface.Hub-0.36.2", "huggingface_hub-1.23.0")]
    public async Task WhenAnOldDistInfoWithoutARecordLiesBesideACompleteOneThenItIsGoneBeforeTheCheck(string old, string complete)
    {
        CreateToolkit(withUv: true);
        var oldInfo = InstallDistInfo(old, withRecord: false);
        var completeInfo = InstallDistInfo(complete, withRecord: true);
        bool? oldAtCheck = null;
        var head = HeadChangesResponder();
        var runner = new RecordingProcessRunner(responder: (exe, args, dir) =>
        {
            if (args.EndsWith("pip check"))
                oldAtCheck = Directory.Exists(oldInfo);
            return head(exe, args, dir);
        });

        (await new AIToolkitUpdateService(runner).UpdateAsync(_root)).Success.Should().BeTrue();

        oldAtCheck.Should().BeFalse();
        File.Exists(Path.Combine(completeInfo, "RECORD")).Should().BeTrue();
        Directory.GetFileSystemEntries(Path.Combine(_root, "venv")).Select(Path.GetFileName)
            .Should().BeEquivalentTo(["Lib", "Scripts"], "nothing is left beside the packages either");
    }

    [Theory]
    [InlineData(false, null)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task WhenThereIsNoSecondCompleteDistInfoThenNoneIsRemoved(bool firstHasRecord, bool? secondHasRecord)
    {
        CreateToolkit(withUv: true);
        var infos = new List<string> { InstallDistInfo("tqdm-4.60.0", firstHasRecord), InstallDistInfo("tqdm_extra-1.0", true) };
        if (secondHasRecord is { } withRecord)
            infos.Add(InstallDistInfo("tqdm-4.67.3", withRecord));

        await new AIToolkitUpdateService(new RecordingProcessRunner(responder: HeadChangesResponder())).UpdateAsync(_root);

        infos.Should().OnlyContain(info => Directory.Exists(info));
    }

    [Fact]
    public async Task WhenTheOldDistInfoIsStillHeldThenItStaysWholeAndTheUpdateGoesOn()
    {
        CreateToolkit(withUv: true);
        var oldInfo = InstallDistInfo("tqdm-4.60.0", withRecord: false);
        InstallDistInfo("tqdm-4.67.3", withRecord: true);
        using var held = File.Open(Path.Combine(oldInfo, "METADATA"), FileMode.Open, FileAccess.Read, FileShare.Read);
        var runner = new RecordingProcessRunner(responder: HeadChangesResponder());

        await new AIToolkitUpdateService(runner).UpdateAsync(_root);

        File.Exists(Path.Combine(oldInfo, "METADATA")).Should().BeTrue("a half deleted one would be worse");
        runner.IndexOf(i => i.Arguments.EndsWith("pip check")).Should().BeGreaterThanOrEqualTo(0, "the check reports it");
    }

    [Theory]
    [InlineData(true, "kernels")]
    [InlineData(false, "kernels")]
    [InlineData(false, "diffusers")]
    [InlineData(true, "diffusers")]
    [InlineData(true, "torch")]   // the requirements name it
    [InlineData(false, "torch")]
    public async Task WhenAPackageThatIsBroughtBackHasNoRecordThenItIsRemovedByHand(bool withUv, string package)
    {
        // Neither uv nor pip can uninstall it, so every later update would stop there. With the version
        // that is asked for, uv even takes it for installed, and the update would be called a success.
        CreateToolkit(withUv);
        var info = InstallDistInfo($"{package}-0.19.1", withRecord: false);
        var code = Path.Combine(Path.GetDirectoryName(info)!, package);
        Directory.CreateDirectory(code);
        File.WriteAllText(Path.Combine(code, "__init__.py"), string.Empty);
        bool? thereAtUninstall = null;
        var head = HeadChangesResponder();
        var runner = new RecordingProcessRunner(responder: (exe, args, dir) =>
        {
            if (args.Contains("pip uninstall"))
                thereAtUninstall = Directory.Exists(info) || Directory.Exists(code);
            return head(exe, args, dir);
        });

        (await new AIToolkitUpdateService(runner).UpdateAsync(_root)).Success.Should().BeTrue();

        thereAtUninstall.Should().BeFalse();
    }

    [Fact]
    public async Task WhenTheInfoOfAHalfDeletedPackageIsHeldThenItsCodeStaysToo()
    {
        // uv takes an info without its code for installed: the update would be a success and the
        // package could not be imported.
        CreateToolkit(withUv: true);
        var info = InstallDistInfo("torch-2.8.0", withRecord: false);
        var code = Path.Combine(Path.GetDirectoryName(info)!, "torch");
        Directory.CreateDirectory(code);
        File.WriteAllText(Path.Combine(code, "__init__.py"), string.Empty);
        using var held = File.Open(Path.Combine(info, "METADATA"), FileMode.Open, FileAccess.Read, FileShare.Read);

        var result = await new AIToolkitUpdateService(
            new RecordingProcessRunner(responder: HeadChangesResponder())).UpdateAsync(_root);

        File.Exists(Path.Combine(code, "__init__.py")).Should().BeTrue("both go or neither");
        File.Exists(Path.Combine(info, "METADATA")).Should().BeTrue();
        Directory.GetDirectories(Path.Combine(_root, "venv")).Select(Path.GetFileName)
            .Should().BeEquivalentTo(["Lib", "Scripts"], "nothing is left beside the packages");
        result.Success.Should().BeFalse("it is still half deleted");
        result.Message.Should().Contain("torch 2.8.0");
    }

    // ── Half deleted packages that nothing brings back (issue #691) ──

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WhenADependencyIsHalfDeletedThenItComesBackInItsVersionBeforeTheRequirements(bool withUv)
    {
        // The requirements do not name it, and neither uv nor pip says that it is broken.
        CreateToolkit(withUv);
        Directory.SetLastWriteTimeUtc(InstallDistInfo("Some.Other-0.9", withRecord: false), DateTime.UtcNow.AddDays(-1));
        InstallDistInfo("some_other-1.0", withRecord: false);
        // The requirements name this one, but PyPI has it without CUDA.
        InstallDistInfo("torch-2.8.0+cu128", withRecord: false);
        InstallDistInfo("torchvision-0.24.0.dev20250801+cu129", withRecord: false);
        InstallDistInfo("~qdm-4.60.0", withRecord: false);   // pip's own leftover, it ignores that too
        var runner = new RecordingProcessRunner(responder: Repairing(HeadChangesResponder()));

        var result = await new AIToolkitUpdateService(runner).UpdateAsync(_root);

        result.Success.Should().BeTrue(result.Message);
        var install = withUv ? "pip install --no-deps --reinstall-package {0} " : "-u -m pip install --progress-bar off --no-deps --ignore-installed ";
        RepairsIn(runner).Should().Equal(
            string.Format(install, "some_other") + "some_other==1.0",
            string.Format(install, "torch") + "--index-url https://download.pytorch.org/whl/cu128 torch==2.8.0+cu128",
            string.Format(install, "torchvision")
                + "--index-url https://download.pytorch.org/whl/nightly/cu129 torchvision==0.24.0.dev20250801+cu129");
        runner.IndexOf(i => i.Arguments.EndsWith("torch==2.8.0+cu128")).Should().BeLessThan(
            runner.IndexOf(i => i.Arguments.Contains("-r ")), "uv stops at an info without METADATA");
        Directory.GetDirectories(Path.Combine(_root, "venv", "Lib", "site-packages")).Select(Path.GetFileName)
            .Should().BeEquivalentTo(["some_other-1.0.dist-info", "torch-2.8.0+cu128.dist-info", "torchvision-0.24.0.dev20250801+cu129.dist-info", "~qdm-4.60.0.dist-info"]);
    }

    [Fact]
    public async Task WhenAHalfDeletedPackageCannotBeRepairedThenTheResultNamesItAndTheUpdateStaysAvailable()
    {
        CreateToolkit(withUv: true);
        InstallDistInfo("torch-2.8.0+cu128", withRecord: false);
        InstallDistInfo("other-1.0", withRecord: false);
        var repairing = Repairing(HeadChangesResponder());
        var runner = new RecordingProcessRunner(responder: (exe, args, dir) =>
        {
            // uv copies the info with its RECORD first, and can then stop at a file that is held.
            var answer = repairing(exe, args, dir);
            return args.EndsWith("torch==2.8.0+cu128") ? new ProcessResult(1, string.Empty, "failed to copy file")
                : args.EndsWith("pip check") ? new ProcessResult(1, "a requires b", string.Empty)
                : answer;
        });

        var result = await new AIToolkitUpdateService(runner).UpdateAsync(_root);

        result.Success.Should().BeFalse();
        result.Message.Should().Contain("torch 2.8.0+cu128").And.NotContain("other 1.0").And.Contain("a requires b");
        result.IsUpToDate.Should().BeFalse("another press can repair it");
        Directory.Exists(Path.Combine(_root, "venv", "Lib", "site-packages", "torch-2.8.0+cu128.dist-info")).Should().BeTrue();

        var later = new RecordingProcessRunner(responder: Repairing(NoChangesResponder()));
        (await new AIToolkitUpdateService(later).CheckForUpdatesAsync(_root)).IsUpdateAvailable.Should().BeTrue();
        (await new AIToolkitUpdateService(later).UpdateAsync(_root)).Success.Should().BeTrue();
        (await new AIToolkitUpdateService(later).CheckForUpdatesAsync(_root)).IsUpdateAvailable.Should().BeFalse();
    }

    [Fact]
    public async Task WhenAHalfDeletedPackageDidNotComeFromPyPiThenItIsOnlyNamed()
    {
        // PyPI may have another one of that version.
        CreateToolkit(withUv: true);
        File.WriteAllText(Path.Combine(InstallDistInfo("other-1.0", withRecord: false), "direct_url.json"), "{}");
        var runner = new RecordingProcessRunner(responder: Repairing(HeadChangesResponder()));

        var result = await new AIToolkitUpdateService(runner).UpdateAsync(_root);

        result.Success.Should().BeFalse();
        result.Message.Should().Contain("other 1.0 (not from PyPI, install it again yourself)");
        result.IsUpToDate.Should().BeTrue("another press would change nothing, so the button must not stay for it");
        RepairsIn(runner).Should().BeEmpty();
    }

    /// <summary>Does what uv and pip do: the package is complete again.</summary>
    private Func<string, string, string, ProcessResult> Repairing(Func<string, string, string, ProcessResult> other)
        => (exe, args, dir) =>
        {
            if (args.Contains("--no-deps"))
                InstallDistInfo(args[(args.LastIndexOf(' ') + 1)..].Replace("==", "-"), withRecord: true);
            return other(exe, args, dir);
        };

    private static IEnumerable<string> RepairsIn(RecordingProcessRunner runner)
        => runner.Invocations.Select(i => i.Arguments).Where(arguments => arguments.Contains("--no-deps"));

    [Fact]
    public async Task WhenTheToolkitIsCheckedWhileItIsUpdatedThenTheCheckStaysOutOfTheWay()
    {
        // Another entry of the same toolkit, so the window does not know that it is this one: the
        // unfinished packages are not an update, and a second fetch can make the pull fail.
        var toolkit = Path.Combine(_root, "AI-Toolkit");
        Directory.CreateDirectory(Path.Combine(toolkit, ".git"));
        Directory.CreateDirectory(Path.Combine(toolkit, "venv", "Scripts"));
        File.WriteAllText(Path.Combine(toolkit, "venv", "Scripts", "python.exe"), string.Empty);
        File.WriteAllText(Path.Combine(toolkit, "requirements.txt"), "torch");
        var head = HeadChangesResponder();
        AIToolkitUpdateService service = null!;
        Task<UpdateCheckResult>? during = null;
        var runner = new RecordingProcessRunner(responder: (exe, args, dir) =>
        {
            if (args.Contains("pip install"))
                during = service.CheckForUpdatesAsync(toolkit);
            return head(exe, args, dir);
        });
        service = new AIToolkitUpdateService(runner);

        (await service.UpdateAsync(_root)).Success.Should().BeTrue();

        (await during!).IsUpdateAvailable.Should().BeFalse();
        runner.CountByArguments("fetch --all").Should().Be(1, "only the update itself");
        await service.CheckForUpdatesAsync(toolkit);
        runner.CountByArguments("fetch --all").Should().Be(2, "the update is over");
    }

    [Fact]
    public async Task WhenAPackageToUninstallIsCompleteThenItIsLeftToTheTool()
    {
        CreateToolkit(withUv: true);
        var info = InstallDistInfo("kernels-0.19.1", withRecord: true);

        await new AIToolkitUpdateService(new RecordingProcessRunner(responder: HeadChangesResponder())).UpdateAsync(_root);

        Directory.Exists(info).Should().BeTrue("the fake uv removes nothing");
    }

    // The bounds are the ones transformers 5.5.3 and 4.57.3 name in their METADATA.
    [Theory]
    [InlineData("<0.13,>=0.12.0", "0.19.1", true)]
    [InlineData("<0.13,>=0.12.0", "0.13.0", true)]
    [InlineData("<0.13,>=0.12.0", "0.12.3", false)]
    [InlineData("<=0.9,>=0.6.1", "0.10.0", true)]
    [InlineData("<=0.9,>=0.6.1", "0.9.0", false)]
    [InlineData("<0.13,>=0.12.0", null, false)]
    [InlineData(">=0.12.0", "0.19.1", false)]
    public async Task WhenAnEarlierUpdateLeftAKernelsThatTransformersRulesOutThenAnUpdateIsAvailable(
        string bound, string? kernels, bool expected)
    {
        CreateToolkit(withUv: true);
        InstallTransformersAndKernels(bound, kernels);

        var check = await new AIToolkitUpdateService(new RecordingProcessRunner(responder: NoChangesResponder()))
            .CheckForUpdatesAsync(_root);

        check.IsUpdateAvailable.Should().Be(expected);
    }

    [Theory]
    [InlineData("transformers-4.57.3", null)]   // its METADATA is gone already
    [InlineData("transformers-4.57.3", "Requires-Dist: kernels<=0.20; extra == \"kernels\"\n")]
    [InlineData("kernels-0.12.0", "Name: kernels\n")]
    public async Task WhenAHalfDeletedInfoLiesBesideTheRealOneThenTheRealOneCounts(string halfDeleted, string? metadata)
    {
        CreateToolkit(withUv: true);
        InstallTransformersAndKernels("<0.13,>=0.12.0", "0.19.1");
        foreach (var real in Directory.GetDirectories(Path.Combine(_root, "venv", "Lib", "site-packages")))
        {
            File.AppendAllText(Path.Combine(real, "METADATA"), string.Empty);
            File.WriteAllText(Path.Combine(real, "RECORD"), string.Empty);
        }

        var old = InstallDistInfo(halfDeleted, withRecord: false);
        if (metadata is null)
            File.Delete(Path.Combine(old, "METADATA"));
        else
            File.WriteAllText(Path.Combine(old, "METADATA"), metadata);

        (await new AIToolkitUpdateService(new RecordingProcessRunner(responder: NoChangesResponder()))
            .CheckForUpdatesAsync(_root)).IsUpdateAvailable.Should().BeTrue();
    }

    [Fact]
    public async Task WhenAForkHasNoRequirementsFileThenItsKernelsAreNotReported()
    {
        CreateToolkit(withUv: true);
        InstallTransformersAndKernels("<0.13,>=0.12.0", "0.19.1");
        File.Delete(Path.Combine(_root, "requirements.txt"));

        var check = await new AIToolkitUpdateService(new RecordingProcessRunner(responder: NoChangesResponder()))
            .CheckForUpdatesAsync(_root);

        check.IsUpdateAvailable.Should().BeFalse("its update would not touch them");
    }

    // ── Which environment, and with which tool ──

    [Theory]
    [InlineData(true, ".venv")]
    [InlineData(false, "venv")]
    public async Task WhenThereAreTwoEnvironmentsThenTheOneTheToolkitUsesIsUpdated(bool dotVenvHasPython, string expected)
    {
        CreateToolkit(withUv: false);
        var scripts = Path.Combine(_root, ".venv", "Scripts");
        Directory.CreateDirectory(scripts);
        if (dotVenvHasPython)
            File.WriteAllText(Path.Combine(scripts, "python.exe"), string.Empty);
        var runner = new RecordingProcessRunner(responder: HeadChangesResponder());

        (await new AIToolkitUpdateService(runner).UpdateAsync(_root)).Success.Should().BeTrue();

        var install = runner.Invocations.Single(i => i.Arguments.Contains("pip install"));
        install.FileName.Should().Be(Path.Combine(_root, expected, "Scripts", "python.exe"));
        install.Environment!["VIRTUAL_ENV"].Should().Be(Path.Combine(_root, expected));
    }

    [Fact]
    public async Task WhenTheManagerOfTheToolkitBroughtItsOwnUvThenThatIsUsed()
    {
        CreateToolkit(withUv: false, venv: ".venv");
        Directory.CreateDirectory(Path.Combine(_root, ".uv"));
        var uv = Path.Combine(_root, ".uv", "uv.exe");
        File.WriteAllText(uv, string.Empty);
        var runner = new RecordingProcessRunner(responder: HeadChangesResponder());

        (await new AIToolkitUpdateService(runner).UpdateAsync(_root)).Success.Should().BeTrue();

        var install = runner.Invocations.Single(i => i.Arguments.Contains("pip install"));
        install.FileName.Should().Be(uv);
        install.Environment!["VIRTUAL_ENV"].Should().Be(Path.Combine(_root, ".venv"));
    }

    [Fact]
    public async Task WhenTheEnvironmentHasNoPipThenTheUvOfThePcIsUsed()
    {
        CreateToolkit(withUv: false, venv: ".venv");
        var runner = new RecordingProcessRunner(responder: FailingAt("-m pip", "No module named pip"));

        (await new AIToolkitUpdateService(runner).UpdateAsync(_root)).Success.Should().BeTrue();

        runner.Invocations.Single(i => i.Arguments.Contains("pip install")).FileName.Should().Be("uv");
    }

    [Fact]
    public async Task WhenThereIsNeitherPipNorUvThenTheResultSaysThatThePackagesWereNotUpdated()
    {
        CreateToolkit(withUv: false, venv: ".venv");
        var head = HeadChangesResponder();
        var runner = new RecordingProcessRunner(responder: (exe, args, dir) => args.Contains("-m pip") || exe == "uv"
            ? new ProcessResult(1, string.Empty, "not found")
            : head(exe, args, dir));

        var result = await new AIToolkitUpdateService(runner).UpdateAsync(_root);

        result.Success.Should().BeFalse();
        result.NewHash.Should().Be("bbbbbbb");
        result.Message.Should().Contain("packages were not updated").And.Contain("uv");
        runner.IndexOf(i => i.Arguments.Contains("pip install")).Should().Be(-1);
    }

    [Fact]
    public async Task WhenThereIsNoEnvironmentAtAllThenTheResultSaysThatThePackagesWereNotUpdated()
    {
        Directory.CreateDirectory(Path.Combine(_root, ".git"));
        File.WriteAllText(Path.Combine(_root, "requirements.txt"), "torch");

        var result = await new AIToolkitUpdateService(new RecordingProcessRunner(responder: HeadChangesResponder()))
            .UpdateAsync(_root);

        result.Success.Should().BeFalse();
        result.NewHash.Should().Be("bbbbbbb");
        result.Message.Should().Contain("packages were not updated").And.Contain(".venv");
        result.IsUpToDate.Should().BeTrue("a second press would find no new code and call itself complete");
    }

    [Fact]
    public async Task WhenThereIsNothingNewToPullThenThePackagesAreStillBroughtInOrder()
    {
        // The update before this one left the packages broken or stopped halfway: the code is
        // current, the packages are not.
        CreateToolkit(withUv: true);
        var runner = new RecordingProcessRunner(responder: NoChangesResponder());

        var result = await new AIToolkitUpdateService(runner).UpdateAsync(_root);

        result.Success.Should().BeTrue();
        result.Message.Should().Be("Already up to date, packages in order");
        runner.IndexOf(i => i.Arguments.Contains("pip uninstall") && i.Arguments.Contains("kernels"))
            .Should().BeGreaterThanOrEqualTo(0);
        runner.IndexOf(i => i.Arguments.Contains("pip install -r")).Should().BeGreaterThanOrEqualTo(0);
    }

    [Fact]
    public async Task WhenTheRequirementsCannotBeInstalledThenTheUpdateIsNotASuccess()
    {
        CreateToolkit(withUv: true);
        var head = HeadChangesResponder();
        var runner = new RecordingProcessRunner(responder: (exe, args, dir) => args.Contains("pip install")
            ? new ProcessResult(1, string.Empty, "No solution found")
            : head(exe, args, dir));

        var result = await new AIToolkitUpdateService(runner).UpdateAsync(_root);

        result.Success.Should().BeFalse();
        result.Message.Should().Contain("No solution found");
    }

    // The outputs of the first two are the real ones of a toolkit in the state of issue #689.
    [Theory]
    [InlineData(true, "", "Using Python 3.12.10 environment at: venv\nChecked 170 packages in 15ms\nFound 1 incompatibility\n"
        + "The package `kernels` requires `huggingface-hub>=1.32.0`, but `1.23.0` is installed\n",
        "The package `kernels` requires `huggingface-hub>=1.32.0`, but `1.23.0` is installed")]
    [InlineData(false, "kernels 0.19.1 has requirement huggingface-hub>=1.32.0, but you have huggingface-hub 1.23.0.\n", "",
        "kernels 0.19.1 has requirement huggingface-hub>=1.32.0, but you have huggingface-hub 1.23.0.")]
    [InlineData(false, "timm 1.0.22 requires torch, which is not installed.\n", "WARNING: Ignoring invalid distribution ~ip\n",
        "timm 1.0.22 requires torch, which is not installed.")]
    [InlineData(true, "", "Checked 170 packages in 15ms\nFound 1 incompatibility\n"
        + "The package `tqdm` has multiple installed distributions:\n  - C:/a/tqdm-4.60.0.dist-info\n  - C:/a/tqdm-4.70.1.dist-info\n",
        "The package `tqdm` has multiple installed distributions:\n- C:/a/tqdm-4.60.0.dist-info\n- C:/a/tqdm-4.70.1.dist-info")]
    [InlineData(false, "foo 1.0 is not supported on this platform\ntimm 1.0.22 requires torch, which is not installed.\n", "",
        "foo 1.0 is not supported on this platform\ntimm 1.0.22 requires torch, which is not installed.")]
    [InlineData(true, "", "Checked 170 packages in 15ms\nFound 2 incompatibilities\nThe package `foo` was built for a different platform\n"
        + "The package `timm` requires `torch`, but it's not installed\n",
        "The package `foo` was built for a different platform\nThe package `timm` requires `torch`, but it's not installed")]
    public async Task WhenThePackagesDoNotFitTogetherThenTheResultSaysSoAndIsNotASuccess(
        bool withUv, string checkOutput, string checkError, string expectedReason)
    {
        CreateToolkit(withUv);
        var head = HeadChangesResponder();
        var runner = new RecordingProcessRunner(responder: (exe, args, dir) => args.EndsWith("pip check")
            ? new ProcessResult(1, checkOutput, checkError)
            : head(exe, args, dir));

        var result = await new AIToolkitUpdateService(runner).UpdateAsync(_root);

        result.Success.Should().BeFalse();
        result.NewHash.Should().Be("bbbbbbb");
        result.Message.Should().Contain("do not fit together").And.EndWith(expectedReason.ReplaceLineEndings());
        result.Message.Should().NotContain("Checked 170 packages", "only the misfits are worth reading");
    }

    [Fact]
    public async Task WhenAForkHasNoRequirementsFileThenItUpdatesAndKeepsItsPackages()
    {
        CreateToolkit(withUv: true);
        File.Delete(Path.Combine(_root, "requirements.txt"));
        var runner = new RecordingProcessRunner(responder: HeadChangesResponder());

        var result = await new AIToolkitUpdateService(runner).UpdateAsync(_root);

        result.Success.Should().BeTrue();
        runner.IndexOf(i => i.Arguments.Contains("pip uninstall") || i.Arguments.Contains("pip install"))
            .Should().Be(-1, "nothing would bring an uninstalled package back");
    }

    [Fact]
    public async Task WhenAForkHasNoRequirementsFileThenItNeedsNeitherPipNorUv()
    {
        CreateToolkit(withUv: false, venv: ".venv");
        File.Delete(Path.Combine(_root, "requirements.txt"));
        // An update from when it still had one did not finish.
        File.WriteAllText(Path.Combine(_root, ".venv", AIToolkitUpdateService.PackagesPendingMarker), string.Empty);
        var head = HeadChangesResponder();
        var runner = new RecordingProcessRunner(responder: (exe, args, dir) => args.Contains("-m pip") || exe == "uv"
            ? new ProcessResult(1, string.Empty, "not found")
            : head(exe, args, dir));

        (await new AIToolkitUpdateService(runner).UpdateAsync(_root)).Success.Should().BeTrue("there is nothing to install");

        (await new AIToolkitUpdateService(new RecordingProcessRunner(responder: NoChangesResponder()))
            .CheckForUpdatesAsync(_root)).IsUpdateAvailable.Should().BeFalse("no press could ever finish it");
    }

    [Fact]
    public async Task WhenUpdateFindsNoChangesAndThereIsNoVenvThenSkipsReinstall()
    {
        Directory.CreateDirectory(Path.Combine(_root, ".git"));
        // Same pre/post hash and no venv → nothing to do.
        var runner = new RecordingProcessRunner(responder: NoChangesResponder());

        var service = new AIToolkitUpdateService(runner);

        var result = await service.UpdateAsync(_root);

        result.Success.Should().BeTrue();
        result.Message.Should().Be("Already up to date");
        runner.IndexOf(i => i.Arguments.Contains("pip uninstall")).Should().Be(-1);
    }

    // ── Venv isolation profile survives the seam ──

    [Fact]
    public async Task WhenRunningThenGitCallsClearAmbientPythonEnvAndPipCallsActivateVenv()
    {
        Directory.CreateDirectory(Path.Combine(_root, ".git"));
        var venvDir = Path.Combine(_root, "venv");
        Directory.CreateDirectory(Path.Combine(venvDir, "Scripts"));
        File.WriteAllText(Path.Combine(venvDir, "Scripts", "python.exe"), string.Empty);
        File.WriteAllText(Path.Combine(_root, "requirements.txt"), "torch");

        var runner = new RecordingProcessRunner(responder: HeadChangesResponder());
        var service = new AIToolkitUpdateService(runner);

        await service.UpdateAsync(_root);

        // git fetch runs with no venv → ambient Python config cleared, VIRTUAL_ENV removed.
        var fetch = runner.Invocations.First(i => i.Arguments == "fetch --all");
        fetch.Environment.Should().NotBeNull();
        fetch.Environment!.Should().ContainKey("PYTHONUNBUFFERED").WhoseValue.Should().Be("1");
        fetch.Environment.Should().ContainKey("GIT_LFS_SKIP_SMUDGE").WhoseValue.Should().Be("1");
        // Isolation keys are present with a null value, meaning "remove from environment".
        fetch.Environment.Should().ContainKey("VIRTUAL_ENV").WhoseValue.Should().BeNull();
        fetch.Environment.Should().ContainKey("PYTHONPATH").WhoseValue.Should().BeNull();

        // pip runs with the venv "activated": VIRTUAL_ENV set, venv Scripts prepended to PATH.
        var pip = runner.Invocations.First(i => i.Arguments.Contains("pip uninstall diffusers"));
        pip.Environment.Should().NotBeNull();
        pip.Environment!.Should().ContainKey("VIRTUAL_ENV").WhoseValue.Should().Be(venvDir);
        pip.Environment.Should().ContainKey("PATH");
        pip.Environment["PATH"].Should().StartWith(Path.Combine(venvDir, "Scripts"));
    }

    // With UV_SYSTEM_PYTHON=1 on the PC, uv changed the packages of the PC's own Python although
    // VIRTUAL_ENV named the toolkit's environment. PIP_PYTHON does the same to pip.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WhenThePcSendsPackagesToAnotherPythonThenTheUpdateStaysInTheEnvironment(bool withUv)
    {
        CreateToolkit(withUv);
        var runner = new RecordingProcessRunner(responder: HeadChangesResponder());

        await new AIToolkitUpdateService(runner).UpdateAsync(_root);

        var packageCalls = runner.Invocations.Where(i => i.Arguments.Contains("pip ")).ToList();
        packageCalls.Should().HaveCountGreaterThanOrEqualTo(3, "uninstall, install and check");
        foreach (var call in packageCalls)
        {
            call.Environment!["UV_PYTHON"].Should().Be(Path.Combine(_root, "venv", "Scripts", "python.exe"));
            foreach (var key in new[]
                     {
                         "UV_SYSTEM_PYTHON", "UV_TARGET", "UV_PREFIX",
                         "PIP_PYTHON", "PIP_TARGET", "PIP_PREFIX", "PIP_ROOT"
                     })
                call.Environment.Should().ContainKey(key).WhoseValue.Should().BeNull("null removes it");
            call.Environment["PIP_USER"].Should().Be("0", "with 'user = true' in the pip.ini of the PC, pip installs nothing into an environment");
        }
    }

    /// <summary>A git clone with a requirements.txt and a venv, with or without uv in it.</summary>
    private void CreateToolkit(bool withUv, string venv = "venv")
    {
        Directory.CreateDirectory(Path.Combine(_root, ".git"));
        var scripts = Path.Combine(_root, venv, "Scripts");
        Directory.CreateDirectory(scripts);
        File.WriteAllText(Path.Combine(scripts, "python.exe"), string.Empty);
        if (withUv)
            File.WriteAllText(Path.Combine(scripts, "uv.exe"), string.Empty);
        File.WriteAllText(Path.Combine(_root, "requirements.txt"), "torch");
    }

    // ── Python headers (DiffusionNexus.Installer.SDK issue 92) ──

    [Theory]
    [InlineData(false)]
    [InlineData(true)]   // an earlier copy stopped halfway
    public async Task WhenTheEnvironmentHasNoPythonHeadersThenTheUpdatePutsThoseOfItsPythonThere(bool halfThere)
    {
        CreateToolkit(withUv: true);
        var include = Path.Combine(_root, "venv", "Scripts", "Include");
        CreateBasePython(withHeaders: true);
        if (halfThere)
        {
            Directory.CreateDirectory(include);
            File.WriteAllText(Path.Combine(include, "abstract.h"), "hal");
        }
        bool? thereAtInstall = null;
        var answer = AnsweringInclude(include);
        var runner = new RecordingProcessRunner(responder: (exe, args, dir) =>
        {
            if (args.Contains("pip install"))
                thereAtInstall = File.Exists(Path.Combine(include, "Python.h"));
            return answer(exe, args, dir);
        });

        var result = await new AIToolkitUpdateService(runner).UpdateAsync(_root);

        result.Should().Be(new UpdateResult(true, "bbbbbbb", "Update completed successfully"));
        thereAtInstall.Should().BeTrue("a package that has to be built needs them too");
        File.ReadAllText(Path.Combine(include, "Python.h")).Should().Be("python");
        File.ReadAllText(Path.Combine(include, "abstract.h")).Should().Be("abstract");
        File.ReadAllText(Path.Combine(include, "cpython", "code.h")).Should().Be("code");
    }

    [Fact]
    public async Task WhenTheEnvironmentHasItsPythonHeadersThenTheyStayAsTheyAre()
    {
        CreateToolkit(withUv: true);
        CreateBasePython(withHeaders: true);
        var include = Path.Combine(_root, "venv", "Scripts", "Include");
        Directory.CreateDirectory(include);
        File.WriteAllText(Path.Combine(include, "Python.h"), "its own");

        await new AIToolkitUpdateService(new RecordingProcessRunner(responder: AnsweringInclude(include))).UpdateAsync(_root);

        Directory.GetFileSystemEntries(include).Should().ContainSingle();
        File.ReadAllText(Path.Combine(include, "Python.h")).Should().Be("its own");
    }

    [Theory]
    [InlineData("../elsewhere/Include", true)]   // a normal environment looks in the folder of its Python
    [InlineData("venv/Scripts/Include", false)]
    public async Task WhenTheHeadersAreNotTheEnvironmentsOrThereAreNoneThenNothingIsCopied(string include, bool pythonHasHeaders)
    {
        CreateToolkit(withUv: true);
        CreateBasePython(pythonHasHeaders);
        include = Path.GetFullPath(Path.Combine(_root, include));

        var result = await new AIToolkitUpdateService(
            new RecordingProcessRunner(responder: AnsweringInclude(include))).UpdateAsync(_root);

        result.Message.Should().Be("Update completed successfully");
        Directory.Exists(include).Should().BeFalse();
    }

    [Fact]
    public async Task WhenTheHeadersCannotBeCopiedThenTheUpdateIsAGoodOneAndSaysSo()
    {
        CreateToolkit(withUv: true);
        var include = Path.Combine(_root, "venv", "Scripts", "Include");
        var headers = CreateBasePython(withHeaders: true);
        using var held = File.Open(Path.Combine(headers, "abstract.h"), FileMode.Open, FileAccess.Read, FileShare.None);

        var result = await new AIToolkitUpdateService(
            new RecordingProcessRunner(responder: AnsweringInclude(include))).UpdateAsync(_root);

        result.Success.Should().BeTrue();
        result.Message.Should().StartWith("Update completed successfully").And.Contain("Python headers");
        File.Exists(Path.Combine(include, "Python.h")).Should().BeFalse("the next update has to try again");
    }

    [Theory]
    [InlineData("pip check")]
    [InlineData("pip install")]   // a package that has to be built may have failed because of the headers
    public async Task WhenTheHeadersCannotBeCopiedAndThePackagesFailThenTheResultNamesBoth(string failingStep)
    {
        CreateToolkit(withUv: true);
        var answer = AnsweringInclude(Path.Combine(_root, "venv", "Scripts", "Include"));
        var headers = CreateBasePython(withHeaders: true);
        using var held = File.Open(Path.Combine(headers, "abstract.h"), FileMode.Open, FileAccess.Read, FileShare.None);

        var result = await new AIToolkitUpdateService(new RecordingProcessRunner(responder: (exe, args, dir) =>
            args.Contains(failingStep) ? new ProcessResult(1, string.Empty, "a requires b") : answer(exe, args, dir))).UpdateAsync(_root);

        result.Success.Should().BeFalse();
        result.Message.Should().Contain("a requires b").And.Contain("Python headers");
    }

    [Fact]
    public async Task WhenOnlyThePythonHeadersAreMissingThenNoUpdateIsAvailable()
    {
        CreateToolkit(withUv: true);
        CreateBasePython(withHeaders: true);

        (await new AIToolkitUpdateService(new RecordingProcessRunner(responder: NoChangesResponder()))
            .CheckForUpdatesAsync(_root)).IsUpdateAvailable.Should().BeFalse();
    }

    /// <summary>The Python the environment was made from. Returns its headers folder.</summary>
    private string CreateBasePython(bool withHeaders)
    {
        var home = Path.Combine(_root, "python_embeded");
        var headers = Path.Combine(home, "include");
        Directory.CreateDirectory(home);
        File.WriteAllText(Path.Combine(_root, "venv", "pyvenv.cfg"), $"home = {home}\nversion_info = 3.12.10.final.0\n");
        if (withHeaders)
        {
            Directory.CreateDirectory(Path.Combine(headers, "cpython"));
            File.WriteAllText(Path.Combine(headers, "Python.h"), "python");
            File.WriteAllText(Path.Combine(headers, "abstract.h"), "abstract");
            File.WriteAllText(Path.Combine(headers, "cpython", "code.h"), "code");
        }

        return headers;
    }

    /// <summary>An update with new commits, whose Python says that it looks for its headers in <paramref name="include"/>.</summary>
    private static Func<string, string, string, ProcessResult> AnsweringInclude(string include)
    {
        var head = HeadChangesResponder();
        return (exe, args, dir) => args.Contains("sysconfig")
            ? new ProcessResult(0, System.Text.Json.JsonSerializer.Serialize(include) + "\r\n", string.Empty)
            : head(exe, args, dir);
    }

    private string InstallDistInfo(string nameAndVersion, bool withRecord)
    {
        var info = Path.Combine(_root, "venv", "Lib", "site-packages", $"{nameAndVersion}.dist-info");
        Directory.CreateDirectory(info);
        File.WriteAllText(Path.Combine(info, "METADATA"), string.Empty);
        if (withRecord)
            File.WriteAllText(Path.Combine(info, "RECORD"), string.Empty);
        return info;
    }

    private void InstallTransformersAndKernels(string kernelsBound, string? kernelsVersion)
    {
        var sitePackages = Path.Combine(_root, "venv", "Lib", "site-packages");
        var transformers = Path.Combine(sitePackages, "transformers-5.5.3.dist-info");
        Directory.CreateDirectory(transformers);
        File.WriteAllText(Path.Combine(transformers, "METADATA"),
            $"Name: transformers\nRequires-Dist: tqdm>=4.27\nRequires-Dist: kernels{kernelsBound}; extra == \"kernels\"\n");
        if (kernelsVersion is not null)
            Directory.CreateDirectory(Path.Combine(sitePackages, $"kernels-{kernelsVersion}.dist-info"));
    }

    /// <summary>Responder for a pull with new commits after which one step fails.</summary>
    private static Func<string, string, string, ProcessResult> FailingAt(string step, string error)
    {
        var head = HeadChangesResponder();
        return (exe, args, dir) => args.Contains(step)
            ? new ProcessResult(1, string.Empty, error)
            : head(exe, args, dir);
    }

    /// <summary>Responder for a clone that is already at the newest commit.</summary>
    private static Func<string, string, string, ProcessResult> NoChangesResponder()
        => (_, args, _) => args switch
        {
            "rev-parse --short HEAD" => new ProcessResult(0, "deadbee", string.Empty),
            "rev-parse --abbrev-ref HEAD" => new ProcessResult(0, "main", string.Empty),
            _ => new ProcessResult(0, string.Empty, string.Empty)
        };

    /// <summary>
    /// Responder that returns two different short hashes for successive
    /// <c>rev-parse --short HEAD</c> calls so the service sees the pull as a real change.
    /// </summary>
    private static Func<string, string, string, ProcessResult> HeadChangesResponder()
    {
        var headCalls = 0;
        return (_, args, _) =>
        {
            if (args == "rev-parse --short HEAD")
                return new ProcessResult(0, Interlocked.Increment(ref headCalls) == 1 ? "aaaaaaa" : "bbbbbbb", string.Empty);
            if (args == "rev-parse --abbrev-ref HEAD")
                return new ProcessResult(0, "main", string.Empty);
            return new ProcessResult(0, string.Empty, string.Empty);
        };
    }
}
