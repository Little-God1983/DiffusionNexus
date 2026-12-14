using System.Diagnostics;
using System.Text.RegularExpressions;
using DiffusionNexus.Tests.Helpers;
using FluentAssertions;

namespace DiffusionNexus.Tests.BuildScripts;

/// <summary>The helpers in Scripts\_common.ps1, dot-sourced the way build.ps1 does it.</summary>
public sealed class BuildScriptHelperTests : BuildScriptTestBase
{
    [Theory]
    [InlineData("0.11.0.1", 2483, "0.11.0.2483")]
    [InlineData("0.11.0", 7, "0.11.0.7")]
    [InlineData("1.2.3.4", 65535, "1.2.3.65535")]
    public void TheStableVersion_IsThePropsBuildWithTheCommitCount(string current, int count, string expected)
    {
        var result = Pwsh.RunCommon($"Get-StableVersion '{current}' {count}");

        result.ExitCode.Should().Be(0, result.Output);
        result.Output.Trim().Should().Be(expected);
    }

    [Fact]
    public void ACommitCountAWindowsFileVersionCannotHold_IsRefused()
    {
        // Each part of a Windows file version is 16 bits. The build would otherwise fail deep inside
        // the compiler with nothing to say why.
        var result = Pwsh.RunCommon("Get-StableVersion '0.11.0.1' 65536");

        result.ExitCode.Should().Be(1);
        result.Output.Should().Contain("65535");
    }

    [Theory]
    [InlineData("'feat(ui): add a tab', 'fix: a crash'", "0.12.0", "0.13.0 True")]
    [InlineData("'feat!: drop the old setting'", "0.12.0", "0.13.0 True")]
    [InlineData("'fix: a crash', 'docs: readme', 'chore(deps): bump'", "0.12.0", "0.12.1 True")]
    [InlineData("'fix: the feat: button'", "0.12.0", "0.12.1 True")]
    [InlineData("'fix: a crash'", "1.0.0", "1.0.0 True")]
    [InlineData("'feat: a tab'", "0.13.0", "0.13.0 True")]
    [InlineData("", "0.12.0", "0.12.0 False")]
    public void TheNextRelease_RaisesMinorForAFeatureAndBuildOtherwise_NeverBelowTheProps(string subjects, string floor, string expected)
    {
        // The last release was v0.12.0. A feat: anywhere since raises the middle number; anything else
        // the third. The props number is a floor, the one way to jump (to 1.0.0, say). Nothing new since
        // the tag is nothing to release, and the version is the tag's own.
        var result = Pwsh.RunCommon(
            $"$r = Get-NextReleaseVersion -LastTag 'v0.12.0' -Subjects @({subjects}) -Floor '{floor}'; \"$($r.Version) $($r.New)\"");

        result.ExitCode.Should().Be(0, result.Output);
        result.Output.Trim().Should().Be(expected);
    }

    [Fact]
    public void WithNoReleaseTagYet_TheFirstReleaseIsTheProps()
    {
        var result = Pwsh.RunCommon(
            "$r = Get-NextReleaseVersion -LastTag '' -Subjects @('feat: a tab') -Floor '0.12.0'; \"$($r.Version) $($r.New)\"");

        result.ExitCode.Should().Be(0, result.Output);
        result.Output.Trim().Should().Be("0.12.0 True");
    }

    [Fact]
    public void TheLastRelease_IsTheHighestPlainVersionTag_NotTheNewestOrTheFirstListed()
    {
        // git lists tags by name, so v0.9.12 sorts after v0.12.0 as text. A tag that is not a plain
        // vX.Y.Z (a pre-release, someone's marker) is no release.
        var git =
            "function Invoke-Git { param([string[]]$Arguments, [switch]$Quiet) $global:LASTEXITCODE = 0; " +
            "switch ($Arguments[0]) { " +
            "'tag' { 'v0.12.0'; 'v0.9.12'; 'v1.0.0-rc.1'; 'nightly'; 'v0.11.0' } " +
            "'log' { Add-Content -LiteralPath $env:TEMP_LOG -Value ($Arguments -join ' '); 'fix: a crash' } } }";
        using var temp = new TempFolder();
        var log = Path.Combine(temp.Path, "git.log");

        var result = Pwsh.RunCommon(
            $"$env:TEMP_LOG = '{log}'; {git}; $r = Get-ReleaseVersion; \"$($r.LastTag) $($r.Version) $($r.New)\"");

        result.ExitCode.Should().Be(0, result.Output);
        result.Output.Trim().Should().Be("v0.12.0 0.12.1 True");
        File.ReadAllText(log).Should().Contain("v0.12.0..HEAD").And.Contain("--no-merges");
    }

    [Fact]
    public void AGitLogThatFails_StopsTheRelease()
    {
        // A shallow clone without the tag's commit makes git log exit non-zero with nothing on stdout,
        // which would otherwise read as "nothing new".
        var git =
            "function Invoke-Git { param([string[]]$Arguments, [switch]$Quiet) $global:LASTEXITCODE = 0; " +
            "switch ($Arguments[0]) { 'tag' { 'v0.12.0' } 'log' { $global:LASTEXITCODE = 128 } } }";

        var result = Pwsh.RunCommon($"{git}; Get-ReleaseVersion");

        result.ExitCode.Should().Be(1);
        result.Output.Should().Contain("v0.12.0");
    }

    [Theory]
    [InlineData("abc1234 p1 p2", 0)]
    [InlineData("abc1234 p1", 1)]
    public void AReleaseOfASquashOrRebaseMerge_IsRefused(string parents, int expectedExitCode)
    {
        // A squash or rebase merge into main has one parent. Its subject is the PR title, so the feat:
        // commits are lost, and develop never contains the commit the tag would go on: every later
        // count would start from the merge before it.
        var git =
            "function Invoke-Git { param([string[]]$Arguments, [switch]$Quiet) $global:LASTEXITCODE = 0; " +
            $"if ($Arguments[0] -eq 'rev-list' -and $Arguments -contains '--parents') {{ '{parents}' }} }}";

        var result = Pwsh.RunCommon($"{git}; Assert-ReleaseMerge");

        result.ExitCode.Should().Be(expectedExitCode, result.Output);
        if (expectedExitCode != 0)
        {
            result.Output.Should().Contain("merge commit");
        }
    }

    [Theory]
    [InlineData(@"root\DiffusionNexus-0.11.0.9", true)]
    [InlineData(@"root", false)]
    [InlineData(@"rootOld\DiffusionNexus", false)]
    [InlineData(@"builds\DiffusionNexus", false)]
    public void APathIsUnderARoot_OnlyBelowAFolderBoundary(string path, bool under)
    {
        // In a folder of the test's own: the check opens the folders it is asked about, and the real
        // E:\StableVersion is not this test's to open.
        using var temp = new TempFolder();
        var root = Directory.CreateDirectory(Path.Combine(temp.Path, "root")).FullName;
        Directory.CreateDirectory(Path.Combine(temp.Path, "rootOld"));

        var result = Pwsh.RunCommon($"Test-PathUnder '{Path.Combine(temp.Path, path)}' '{root}'");

        result.Output.Trim().Should().BeEquivalentTo(under.ToString());
    }

    [Theory]
    [InlineData(@"alias\DiffusionNexus-0.11.0.9", true)]
    [InlineData(@"alias", true)]
    [InlineData(@"root\DiffusionNexus-0.11.0.9", true)]
    [InlineData(@"rootOld\DiffusionNexus-0.11.0.9", false)]
    public void APathThroughAnAliasOfTheRoot_IsStillUnderTheRoot(string path, bool under)
    {
        // E:\STABLE~1\..., a junction or a subst drive leads into E:\StableVersion without matching
        // it as a string. The folder asked about does not exist yet - a new one-off build's target.
        using var temp = new TempFolder();
        var root = Directory.CreateDirectory(Path.Combine(temp.Path, "root")).FullName;

        var result = Pwsh.RunCommon(
            $"New-Item -ItemType Junction -Path '{Path.Combine(temp.Path, "alias")}' -Target '{root}' | Out-Null; " +
            $"Test-PathUnder '{Path.Combine(temp.Path, path)}' '{root}' -OrEqual");

        result.Output.Trim().Should().BeEquivalentTo(under.ToString());
    }

    [Fact]
    public void ADriveRootAsTheParent_IsTheRoot_NotTheFolderTheScriptRunsIn()
    {
        // A local $parent was the parameter $Parent (names ignore case), so the ID was asked of "E:",
        // which Windows reads as the current folder on E:. Only a share path gets as far as the ID,
        // and only a run from another folder shows it.
        using var temp = new TempFolder();
        var drive = temp.Path[..2];
        var runFrom = Directory.CreateDirectory(Path.Combine(temp.Path, "runFrom")).FullName;
        var share = @"\\localhost\" + temp.Path[0] + "$" + temp.Path[2..];
        if (!Directory.Exists(share))
        {
            return; // No admin share to this drive for this user: nothing to ask.
        }

        var result = Pwsh.RunCommon(
            $"[Environment]::CurrentDirectory = '{runFrom}'; " +
            $"Test-PathUnder '{share}\\root\\DiffusionNexus-0.11.0.2483' '{drive}\\'; " +
            $"Test-PathUnder '{share}\\root\\DiffusionNexus-0.11.0.2483' '{runFrom}'");

        Lines(result.Output).Should().Equal("True", "False");
    }

    [Fact]
    public void ADriveRootAsThePath_IsTheRoot_NotTheFolderTheScriptRunsIn()
    {
        // The same trap on the path side: with -OrEqual the ID loop started at "E:". Run from inside the
        // stable root, -InstallDir E:\ was the stable root itself. The share spelling of the root as the
        // parent passes the text check by, so the ID answers the second line.
        using var temp = new TempFolder();
        var drive = temp.Path[..3];
        var shareRoot = @"\\localhost\" + temp.Path[0] + "$";
        if (!Directory.Exists(shareRoot))
        {
            return; // No admin share to this drive for this user: nothing to ask.
        }

        var result = Pwsh.RunCommon(
            $"[Environment]::CurrentDirectory = '{temp.Path}'; " +
            $"Test-PathUnder '{drive}' '{temp.Path}' -OrEqual; " +
            $"Test-PathUnder '{drive}' '{shareRoot}' -OrEqual");

        Lines(result.Output).Should().Equal("False", "True");
    }

    [Fact]
    public void OnlyAFolderWithOurMarker_IsOurs()
    {
        using var temp = new TempFolder();
        var ours = Directory.CreateDirectory(Path.Combine(temp.Path, "ours")).FullName;
        var foreign = Directory.CreateDirectory(Path.Combine(temp.Path, "foreign")).FullName;
        var unmarked = Directory.CreateDirectory(Path.Combine(temp.Path, "unmarked")).FullName;
        File.WriteAllText(Path.Combine(foreign, MarkerName), """{ "app": "RawCutX" }""");
        File.WriteAllText(Path.Combine(unmarked, "keep.txt"), "x");

        var result = Pwsh.RunCommon(
            $"Write-InstallMarker '{ours}' '0.11.0.9'; " +
            $"(Test-OurInstall '{ours}'), (Test-OurInstall '{foreign}'), (Test-OurInstall '{unmarked}') -join ','");

        result.Output.Trim().Should().Be("True,False,False");
    }

    [Theory]
    [InlineData("DiffusionNexus-0.11.0.2483", true)]
    [InlineData("DiffusionNexus-installer-2.0", false)]
    [InlineData("DiffusionNexus-data", false)]
    [InlineData("DiffusionNexus", false)]
    [InlineData("DiffusionNexus_old-0.11.0.1", false)]
    public void OnlyTheAppNameADashAndADigit_IsAVersionFolder(string name, bool isVersion)
    {
        // E:\StableVersion already holds DiffusionNexus-installer-2.0, and the data folder sits beside
        // the versions. Neither is a build whose app could be "the stable build" or lose a link.
        var result = Pwsh.RunCommon($"Test-VersionFolderName '{name}'");

        result.Output.Trim().Should().BeEquivalentTo(isVersion.ToString());
    }

    [Theory]
    [InlineData("0123456")]
    [InlineData("1234567")]
    [InlineData("f31a120")]
    [InlineData("")]
    public void AOneOffStamp_IsNeverANumericPrereleaseIdentifier(string commit)
    {
        // NuGet's restore rejects a SemVer prerelease identifier that is all digits with a leading
        // zero: -p:Version=0.11.0.1-oneoff.0123456 fails with MSB4181, about 1 commit in 270. The
        // rule itself is checked, not the spelling: every dot-separated part after the dash is a
        // number without a leading zero, or has a letter or a dash in it.
        var result = Pwsh.RunCommon($"Get-OneOffVersion '0.11.0.1' '{commit}'");

        var stamp = result.Output.Trim();
        stamp.Should().StartWith("0.11.0.1-oneoff.").And.EndWith(commit);
        stamp[(stamp.IndexOf('-') + 1)..].Split('.').Should().AllSatisfy(
            identifier => identifier.Should().MatchRegex(@"^(0|[1-9]\d*|\d*[A-Za-z-][0-9A-Za-z-]*)$"));
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(128, 1)]
    public void AFailingGitStatus_IsNotACleanTree(int statusExitCode, int expectedExitCode)
    {
        // A corrupt index or a safe.directory refusal makes git status print nothing to stdout and
        // exit non-zero. Empty output on its own reads as "no changes", so the exit code has to be
        // what decides.
        var result = Pwsh.RunCommon($"{FakeGit(status: $"$global:LASTEXITCODE = {statusExitCode}")}; Assert-ReleaseReady");

        result.ExitCode.Should().Be(expectedExitCode, result.Output);
        if (expectedExitCode != 0)
        {
            result.Output.Should().Contain("git status failed");
        }
    }

    [Theory]
    [InlineData("1`t0", "ahead of origin")]
    [InlineData("0`t3", "behind origin")]
    [InlineData("2`t3", "ahead of origin")]
    public void ADevelopThatIsNotLevelWithOrigin_IsRefused(string leftRight, string expected)
    {
        // Ahead: the build would be of commits no PR has seen, and its number - the commit count -
        // would later belong to a different commit on origin. Behind: not what is on origin.
        var result = Pwsh.RunCommon($"{FakeGit(leftRight: leftRight)}; Assert-ReleaseReady");

        result.ExitCode.Should().Be(1);
        result.Output.Should().Contain(expected);
    }

    [Fact]
    public void AStableBuildFromAnotherBranch_IsRefused()
    {
        var result = Pwsh.RunCommon($"{FakeGit(branch: "feature/x")}; Assert-ReleaseReady");

        result.ExitCode.Should().Be(1);
        result.Output.Should().Contain("not develop");
    }

    [Fact]
    public void AShallowClone_IsRefused()
    {
        // A shallow clone counts only what it fetched, so it would hand out a number an earlier build had.
        var result = Pwsh.RunCommon($"{FakeGit(shallow: "true")}; Get-CommitCount");

        result.ExitCode.Should().Be(1);
        result.Output.Should().Contain("git fetch --unshallow");
    }

    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 0)]
    public void AFinishedStableFolder_IsNeverRepublishedOver(bool complete, int expectedExitCode)
    {
        // The same number is the same develop commit, built before. Its folder may be the one the
        // Start Menu opens, possibly running. A folder an interrupted publish left half-done was
        // never made current, so it may go.
        using var temp = new TempFolder();
        var folder = Path.Combine(temp.Path, "DiffusionNexus-0.11.0.9");
        var marker = complete ? "-Complete" : "";

        var result = Pwsh.RunCommon(
            $"Write-InstallMarker '{folder}' '0.11.0.9' {marker}; Set-Content '{Path.Combine(folder, ExeName)}' 'x'; " +
            $"Assert-StableTargetFree '{folder}' '0.11.0.9'");

        result.ExitCode.Should().Be(expectedExitCode, result.Output);
        if (complete)
        {
            result.Output.Should().Contain("already published");
        }
    }

    [Fact]
    public void TheFolderTheCurrentLinkPointsAt_IsNeverRepublishedOver_WhateverItsMarkerSays()
    {
        // The link moves first and the marker is written second. A run that dies between the two
        // leaves the live folder without its finished mark; the link itself still says it is live.
        using var temp = new TempFolder();
        var folder = Path.Combine(temp.Path, "DiffusionNexus-0.11.0.9");

        var result = Pwsh.RunCommon(
            $"Write-InstallMarker '{folder}' '0.11.0.9'; Set-Content '{Path.Combine(folder, ExeName)}' 'x'; " +
            $"New-Item -ItemType Junction -Path '{Path.Combine(temp.Path, "DiffusionNexus")}' -Target '{folder}' | Out-Null; " +
            $"Assert-StableTargetFree '{folder}' '0.11.0.9'");

        result.ExitCode.Should().Be(1);
        result.Output.Should().Contain("already published");
    }

    [Theory]
    [InlineData("true", 1)]
    [InlineData("false", 0)]
    [InlineData("\"false\"", 0)]
    public void OnlyARealTrue_MarksAFolderFinished(string completeJson, int expectedExitCode)
    {
        // A marker edited by hand to "complete": "false" is a non-empty string, which a plain
        // [bool] cast reads as true.
        using var temp = new TempFolder();
        var folder = Directory.CreateDirectory(Path.Combine(temp.Path, "DiffusionNexus-0.11.0.9")).FullName;
        File.WriteAllText(
            Path.Combine(folder, MarkerName),
            $$"""{ "app": "DiffusionNexus", "version": "0.11.0.9", "complete": {{completeJson}} }""");
        File.WriteAllText(Path.Combine(folder, ExeName), "x");

        var result = Pwsh.RunCommon($"Assert-StableTargetFree '{folder}' '0.11.0.9'");

        result.ExitCode.Should().Be(expectedExitCode, result.Output);
    }

    [Theory]
    [InlineData("0.11.0.9", false)]
    [InlineData("0.11.0.1-oneoff.gf31a120", true)]
    public void AOneOffBuild_OnlyReusesAOneOffFolder(string markedVersion, bool reusable)
    {
        // A second line behind the path check: a stable release is never a one-off's folder.
        using var temp = new TempFolder();
        var folder = Path.Combine(temp.Path, "DiffusionNexus-test");

        var result = Pwsh.RunCommon(
            $"Write-InstallMarker '{folder}' '{markedVersion}' -Complete; Test-OurInstall '{folder}' -OneOff");

        result.Output.Trim().Should().BeEquivalentTo(reusable.ToString());
    }

    [Theory]
    [InlineData(@"\\localhost\")]
    [InlineData(@"\\127.0.0.1\")]
    [InlineData(@"\\?\UNC\localhost\")]
    public void APathThroughAShareToThisPc_IsStillUnderTheRoot(string server)
    {
        // \\localhost\E$\StableVersion\... is E:\StableVersion\..., but Windows keeps a share path a
        // share path, so no spelling of it ever starts with the root. Which folder it is decides.
        using var temp = new TempFolder();
        var root = Directory.CreateDirectory(Path.Combine(temp.Path, "root")).FullName;
        Directory.CreateDirectory(Path.Combine(temp.Path, "rootOld"));
        var share = server + temp.Path[0] + "$" + temp.Path[2..];
        if (!Directory.Exists(share))
        {
            return; // No admin share to this drive for this user: nothing to ask.
        }

        var result = Pwsh.RunCommon(
            $"Test-PathUnder '{share}\\root\\DiffusionNexus-0.11.0.9' '{root}' -OrEqual; " +
            $"Test-PathUnder '{share}\\root' '{root}' -OrEqual; " +
            $"Test-PathUnder '{share}\\root' '{root}'; " +
            $"Test-PathUnder '{share}\\rootOld\\DiffusionNexus-0.11.0.9' '{root}' -OrEqual");

        Lines(result.Output).Should().Equal("True", "True", "False", "False");
    }

    [Fact]
    public void TheFolderTheCurrentLinkPointsAt_IsCurrent_HoweverTheLinkSpellsIt()
    {
        // A link remade by hand through another spelling of the root still points at the same
        // folder. "alias" stands in for E:\STABLE~1 or a subst drive.
        using var temp = new TempFolder();
        var root = Directory.CreateDirectory(Path.Combine(temp.Path, "root")).FullName;
        var folder = Directory.CreateDirectory(Path.Combine(root, "DiffusionNexus-0.11.0.9")).FullName;
        var other = Directory.CreateDirectory(Path.Combine(root, "DiffusionNexus-0.11.0.8")).FullName;
        var alias = Path.Combine(temp.Path, "alias");

        var result = Pwsh.RunCommon(
            $"New-Item -ItemType Junction -Path '{alias}' -Target '{root}' | Out-Null; " +
            $"New-Item -ItemType Junction -Path '{Path.Combine(root, "DiffusionNexus")}' -Target '{alias}\\DiffusionNexus-0.11.0.9' | Out-Null; " +
            $"Test-InstallCurrent '{folder}'; Test-InstallCurrent '{other}'");

        Lines(result.Output).Should().Equal("True", "False");
    }

    [Fact]
    public void AFolderId_CarriesTheRealVolumeSerial()
    {
        // BY_HANDLE_FILE_INFORMATION packs its FILETIMEs on 4 bytes. Declared as 8-aligned longs,
        // every field after them moved, the serial read as 0 and C:\ and E:\ got the same ID - so
        // folders on two drives could pass for one.
        using var temp = new TempFolder();
        var drive = temp.Path[..2];

        var result = Pwsh.RunCommon(
            $"(Get-FolderId '{temp.Path}').Split(':')[0]; " +
            $"(Get-CimInstance Win32_LogicalDisk -Filter \"DeviceID='{drive}'\").VolumeSerialNumber");

        var lines = Lines(result.Output);
        lines.Should().HaveCount(2, result.Output);
        lines[0].Should().BeEquivalentTo(lines[1]);
    }

    [Fact]
    public void ACurrentLinkThatCannotBeRemade_KeepsPointingAtTheOldVersion()
    {
        // The old link is deleted before the new one is made. When the new one fails - a virus
        // scanner, access denied - the Start Menu entry and every taskbar pin would lead nowhere.
        using var temp = new TempFolder();
        var root = Directory.CreateDirectory(Path.Combine(temp.Path, "root")).FullName;
        var old = Directory.CreateDirectory(Path.Combine(root, "DiffusionNexus-0.11.0.8")).FullName;
        var link = Path.Combine(root, "DiffusionNexus");

        var result = Pwsh.RunCommon(
            $"New-Item -ItemType Junction -Path '{link}' -Target '{old}' | Out-Null; " +
            $"Set-CurrentLink '{root}' '{Path.Combine(root, "no|such|folder")}'");

        result.ExitCode.Should().Be(1, result.Output);
        result.Output.Should().Contain("still opens the previous version");
        new DirectoryInfo(link).LinkTarget.Should().Be(old);
    }

    [Fact]
    public void AFirstCurrentLinkThatCannotBeMade_DoesNotClaimOneWasLost()
    {
        // On a first build there was no link to lose, and the Start Menu entry is made only after the
        // link, so it does not exist yet either: neither may be named as the thing to fix.
        using var temp = new TempFolder();
        var root = Directory.CreateDirectory(Path.Combine(temp.Path, "root")).FullName;

        var result = Pwsh.RunCommon($"Set-CurrentLink '{root}' '{Path.Combine(root, "no|such|folder")}'");

        result.ExitCode.Should().Be(1, result.Output);
        result.Output.Should().Contain("There is no current link now");
        result.Output.Should().NotContain("is gone");
        result.Output.Should().NotContain("Start Menu");
    }

    [Fact]
    public void ACurrentLinkThatCannotBePutBack_SaysWhy()
    {
        // When the old link cannot be made again either, its reason was swallowed, so the message never
        // said why the link is gone. New-Item is replaced after the first junction: a function wins
        // over the cmdlet, so every later junction is refused.
        using var temp = new TempFolder();
        var root = Directory.CreateDirectory(Path.Combine(temp.Path, "root")).FullName;
        var old = Directory.CreateDirectory(Path.Combine(root, "DiffusionNexus-0.11.0.2482")).FullName;
        var next = Directory.CreateDirectory(Path.Combine(root, "DiffusionNexus-0.11.0.2483")).FullName;
        var link = Path.Combine(root, "DiffusionNexus");

        var result = Pwsh.RunCommon(
            $"New-Item -ItemType Junction -Path '{link}' -Target '{old}' | Out-Null; " +
            "function New-Item { throw 'every junction is refused' }; " +
            $"Set-CurrentLink '{root}' '{next}'");

        result.ExitCode.Should().Be(1, result.Output);
        result.Output.Should().Contain("could not be put back (every junction is refused)");
        Directory.Exists(link).Should().BeFalse();
    }

    [Fact]
    public void ARunningApp_IsFoundByItsRealFolder_HoweverItWasStarted()
    {
        // The real lookup, with stand-ins that keep running: copies of ping.exe under the app's name.
        // One is started through the current link, the way the Start Menu starts DiffusionNexus, and
        // Windows then reports the link's path - not the version folder's - as where it runs from.
        // The other runs from DiffusionNexus-installer-2.0, a neighbour that is no version of ours.
        using var temp = new TempFolder();
        var root = Directory.CreateDirectory(Path.Combine(temp.Path, "root")).FullName;
        var folder = Directory.CreateDirectory(Path.Combine(root, "DiffusionNexus-0.11.0.9")).FullName;
        var neighbour = Directory.CreateDirectory(Path.Combine(root, "DiffusionNexus-0.11.0.8")).FullName;
        var installer = Directory.CreateDirectory(Path.Combine(root, "DiffusionNexus-installer-2.0")).FullName;
        var link = Path.Combine(root, "DiffusionNexus");
        File.Copy(Path.Combine(Environment.SystemDirectory, "ping.exe"), Path.Combine(folder, ExeName));
        File.Copy(Path.Combine(Environment.SystemDirectory, "ping.exe"), Path.Combine(installer, ExeName));
        Pwsh.Run($"New-Item -ItemType Junction -Path '{link}' -Target '{folder}' | Out-Null").ExitCode.Should().Be(0);

        using var app = StartStandIn(Path.Combine(link, ExeName));
        using var stranger = StartStandIn(Path.Combine(installer, ExeName));
        try
        {
            var result = Pwsh.RunCommon(
                $"(Get-AppProcess '{folder}').ProcessId; 'by folder'; " +
                $"(Get-AppProcess -AnyVersion -InstallRoot '{root}').ProcessId; 'by root'; " +
                $"(Get-AppProcess '{neighbour}').ProcessId; 'neighbour'; " +
                $"(Get-AppProcess -AnyVersion -InstallRoot '{temp.Path}').ProcessId; 'other root'");

            Lines(result.Output).Should().Equal(
                app.Id.ToString(), "by folder", app.Id.ToString(), "by root", "neighbour", "other root");
        }
        finally
        {
            app.Kill();
            stranger.Kill();
            app.WaitForExit();
            stranger.WaitForExit();
        }
    }

    [Fact]
    public void ACleanThatStopsHalfWay_LeavesTheMarker_AlsoThroughAShortPath()
    {
        // C:\Users\LITTLE~1\... is what %TEMP% looks like for a user name with a space in it. The
        // folder listing writes that name out long, so a marker looked for by its full path is never
        // found, and goes with everything else.
        using var temp = new TempFolder();
        var folder = Path.Combine(temp.Path, "a long folder name", "DiffusionNexus-0.11.0.9");

        var result = Pwsh.RunCommon(
            $"Write-InstallMarker '{folder}' '0.11.0.9'; " +
            $"Set-Content '{folder}\\free.dll' x; Set-Content '{folder}\\zz-held.dll' x; " +
            $"$short = (New-Object -ComObject Scripting.FileSystemObject).GetFolder('{folder}').ShortPath; " +
            $"if ($short -ieq '{folder}') {{ 'no short names here'; return }}; " +
            $"$held = [IO.File]::Open('{folder}\\zz-held.dll', 'Open', 'Read', 'None'); " +
            $"try {{ Remove-InstallFolder $short; 'cleaned' }} catch {{ 'stopped' }} finally {{ $held.Dispose() }}");

        if (result.Output.Trim() == "no short names here")
        {
            return; // The volume keeps no 8.3 names, so there is no short spelling to pass.
        }

        result.Output.Trim().Should().Be("stopped");
        File.Exists(Path.Combine(folder, MarkerName)).Should().BeTrue();
        File.Exists(Path.Combine(folder, "free.dll")).Should().BeFalse();
    }

    [Fact]
    public void ACleanThatStopsHalfWay_LeavesTheMarker()
    {
        // The marker is what lets the next run clean the folder. A plain recursive delete can take it
        // before it stops at a file somebody holds open - leaving a folder every later run refuses to
        // publish into and refuses to clean.
        using var temp = new TempFolder();
        var folder = Path.Combine(temp.Path, "DiffusionNexus-0.11.0.9");

        var result = Pwsh.RunCommon(
            $"Write-InstallMarker '{folder}' '0.11.0.9'; " +
            $"Set-Content '{folder}\\free.dll' x; Set-Content '{folder}\\zz-held.dll' x; " +
            $"$held = [IO.File]::Open('{folder}\\zz-held.dll', 'Open', 'Read', 'None'); " +
            $"try {{ Remove-InstallFolder '{folder}'; 'cleaned' }} catch {{ 'stopped' }} finally {{ $held.Dispose() }}");

        result.Output.Trim().Should().Be("stopped");
        File.Exists(Path.Combine(folder, MarkerName)).Should().BeTrue();
        File.Exists(Path.Combine(folder, "free.dll")).Should().BeFalse();
    }

    [Theory]
    [InlineData("pwsh")]
    [InlineData("powershell")]
    public void ACleanUnlinksTheOutputsJunction_AndNeverEntersIt(string shell)
    {
        // The outputs folder of every version is a junction to the user's generated images. A
        // recursive delete that follows it takes them with the old version. build.cmd falls back to
        // Windows PowerShell 5.1, so both are asked.
        using var temp = new TempFolder();
        var folder = Path.Combine(temp.Path, "DiffusionNexus-0.11.0.9");
        var images = Directory.CreateDirectory(Path.Combine(temp.Path, "DiffusionNexus-data", "outputs")).FullName;
        var image = Path.Combine(images, "canvas-0001.png");
        File.WriteAllText(image, "an image");

        var result = Pwsh.RunCommon(
            $"Write-InstallMarker '{folder}' '0.11.0.9'; Set-Content '{folder}\\app.dll' x; " +
            $"New-Item -ItemType Junction -Path '{folder}\\outputs' -Target '{images}' | Out-Null; " +
            $"Remove-InstallFolder '{folder}'",
            shell);

        result.ExitCode.Should().Be(0, result.Output);
        Directory.Exists(folder).Should().BeFalse();
        File.Exists(image).Should().BeTrue();
    }

    [Fact]
    public void TheStableBuild_HasNoRootOfItsOwnToPointElsewhere()
    {
        // A different -InstallRoot would still repoint the real Start Menu shortcut - a trap.
        // -InstallDir is the one way to build somewhere else.
        var buildScript = Path.Combine(Pwsh.ScriptsFolder, "build.ps1");

        var result = Pwsh.Run($"(Get-Command '{buildScript}').Parameters.Keys -join ','");

        result.ExitCode.Should().Be(0, result.Output);
        result.Output.Trim().Split(',').Should().Contain("InstallDir").And.NotContain("InstallRoot");
    }

    [Fact]
    public void AProcessCopyOfTheVariable_IsNotTheSetting()
    {
        // A terminal that was open before the folder was changed or taken away still has the old one. The
        // build would go there, and CodeSwitchX's Yard look elsewhere.
        var name = "DNX_TEST_" + Guid.NewGuid().ToString("N");

        var result = Pwsh.RunCommon($"$env:{name} = 'D:\\Old'; Get-StableRoot '{name}' 'E:\\Default'");

        Lines(result.Output).Should().Equal(@"E:\Default");
    }

    [Theory]
    [InlineData("DiffusionNexus")]
    [InlineData("DiffusionNexus-707")]
    public void ACloneUnderTheStableRoot_IsNotTheStableBuild(string name)
    {
        // With a root such as D:\Repos a clone of this repo takes the current link's place, or a worktree has
        // a version folder's name. A build running from there is not "the old version" to restart.
        using var temp = new TempFolder();
        var clone = Directory.CreateDirectory(Path.Combine(temp.Path, name)).FullName;
        File.Copy(Path.Combine(Environment.SystemDirectory, "ping.exe"), Path.Combine(clone, ExeName));
        using var app = StartStandIn(Path.Combine(clone, ExeName));
        try
        {
            var result = Pwsh.RunCommon(
                $"(Get-AppProcess '{clone}').ProcessId; 'by folder'; (Get-AppProcess -AnyVersion -InstallRoot '{temp.Path}').ProcessId; 'by root'");

            Lines(result.Output).Should().Equal(app.Id.ToString(), "by folder", "by root");
        }
        finally
        {
            app.Kill();
            app.WaitForExit();
        }
    }

    [Fact]
    public void AVersionFolder_IsKnownByItsMarker_AlsoWhenTheRootIsAWholeDrive()
    {
        // A drive root keeps its backslash, and "D:" is not "D:\": without care no version in it is found. Only
        // the marker is stood in for there, as a test writes nothing into a drive root.
        using var temp = new TempFolder();
        var folder = Path.Combine(temp.Path, "DiffusionNexus-0.11.0.9");
        var drive = Path.GetPathRoot(temp.Path)!;

        var result = Pwsh.RunCommon(
            $"Write-InstallMarker '{folder}' '0.11.0.9'; " +
            $"Test-VersionedInstallPath '{Path.Combine(folder, ExeName)}' '{temp.Path}'; " +
            $"Test-VersionedInstallPath '{Path.Combine(folder, "bin", ExeName)}' '{temp.Path}'; " +
            "function Test-OurInstall { $true }; " +
            $"Test-VersionedInstallPath '{Path.Combine(drive, "DiffusionNexus-0.11.0.9", ExeName)}' '{drive}'");

        Lines(result.Output).Should().Equal("True", "False", "True");
    }

    [Fact]
    public void TheStartMenuEntry_TellsWhereTheLastBuildWent()
    {
        // The real shortcut functions, on a file of this test's own.
        using var temp = new TempFolder();
        var folder = Directory.CreateDirectory(Path.Combine(temp.Path, "root", "DiffusionNexus")).FullName;
        File.WriteAllText(Path.Combine(folder, ExeName), "x");

        var result = Pwsh.RunCommon(
            $"function Get-ShortcutPath {{ '{Path.Combine(temp.Path, "entry.lnk")}' }}; " +
            $"\"none: $(Get-ShortcutTarget)\"; Write-StartMenuShortcut '{folder}' | Out-Null; Get-ShortcutTarget");

        result.ExitCode.Should().Be(0, result.Output);
        Lines(result.Output).Should().Equal("none:", Path.Combine(folder, ExeName));
    }

    [Fact]
    public void AStartMenuEntry_IsRightOnlyThroughTheCurrentLink()
    {
        // The version folder itself opens the same exe, until the next build. The root may be spelled another way.
        using var temp = new TempFolder();
        var root = Directory.CreateDirectory(Path.Combine(temp.Path, "root")).FullName;
        var folder = Directory.CreateDirectory(Path.Combine(root, "DiffusionNexus-0.11.0.9")).FullName;
        File.WriteAllText(Path.Combine(folder, ExeName), "x");
        var link = Path.Combine(root, "DiffusionNexus");
        var alias = Path.Combine(temp.Path, "alias");

        var result = Pwsh.RunCommon(
            $"New-Item -ItemType Junction -Path '{link}' -Target '{folder}' | Out-Null; New-Item -ItemType Junction -Path '{alias}' -Target '{root}' | Out-Null; " +
            $"function Get-ShortcutPath {{ '{Path.Combine(temp.Path, "entry.lnk")}' }}; Test-ShortcutOpens '{link}'; " +
            $"foreach ($dir in '{link}', '{Path.Combine(alias, "DiffusionNexus")}', '{folder}', '{temp.Path}') {{ Write-StartMenuShortcut $dir | Out-Null; Test-ShortcutOpens '{link}' }}");

        result.ExitCode.Should().Be(0, result.Output);
        Lines(result.Output).Should().Equal("False", "True", "True", "False", "False");
    }

    [Theory]
    [InlineData("pwsh")]
    [InlineData("powershell")]
    public void TheEarlierRoots_AreTheBuiltInOneAndTheOneTheStartMenuOpens(string shell)
    {
        // Each once, only when it is there, and never the root the build goes to. build.cmd falls back to
        // Windows PowerShell 5.1.
        using var temp = new TempFolder();
        var builtIn = Directory.CreateDirectory(Path.Combine(temp.Path, "built-in")).FullName;
        var now = Directory.CreateDirectory(Path.Combine(temp.Path, "now")).FullName;
        var before = Directory.CreateDirectory(Path.Combine(temp.Path, "before")).FullName;

        var result = Pwsh.RunCommon(
            $"$BuiltInInstallRoot = '{builtIn}'; $opened = ''; function Get-ShortcutTarget {{ $script:opened }}; " +
            $"Get-EarlierRoot '{now}'; '-'; " +
            $"$script:opened = '{Path.Combine(before, "DiffusionNexus", ExeName)}'; Get-EarlierRoot '{now}'; '-'; " +
            $"$script:opened = '{Path.Combine(builtIn, "DiffusionNexus", ExeName)}'; Get-EarlierRoot '{now}'; '-'; " +
            $"$script:opened = '{Path.Combine(now, "DiffusionNexus", ExeName)}'; Get-EarlierRoot '{builtIn}'; '-'; " +
            $"$BuiltInInstallRoot = '{Path.Combine(temp.Path, "gone")}'; Get-EarlierRoot '{now}'",
            shell);

        result.ExitCode.Should().Be(0, result.Output);
        Lines(result.Output).Should().Equal(builtIn, "-", builtIn, before, "-", builtIn, "-", now, "-");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ThePayloadReport_WarnsAboutAMissingVideoRuntime(bool healthy)
    {
        // Without LibVLC the app still starts; only a video preview would say something is wrong.
        using var temp = new TempFolder();
        File.WriteAllText(Path.Combine(temp.Path, ExeName), "x");
        if (healthy)
        {
            var vlc = Directory.CreateDirectory(Path.Combine(temp.Path, @"libvlc\win-x64")).FullName;
            File.WriteAllText(Path.Combine(vlc, "libvlc.dll"), "x");
        }

        var result = Pwsh.RunCommon($"Write-PayloadReport '{temp.Path}' *>&1 | Out-String");

        result.ExitCode.Should().Be(0, result.Output);
        result.Output.Contains("libvlc.dll is missing").Should().Be(!healthy);
    }
}

/// <summary>The real build.ps1, run in a <see cref="BuildScriptTestBase.FakeRepo"/>.</summary>
public sealed class BuildScriptRunTests : BuildScriptTestBase
{
    [Fact]
    public void AStableBuild_PublishesLinksTheDataAndMarksTheFolderFinished_AndLeavesTheRepoAlone()
    {
        using var repo = new FakeRepo();

        var result = repo.Build();

        result.ExitCode.Should().Be(0, result.Output);
        var folder = repo.VersionFolder("0.11.0.2483");
        FakeRepo.IsMarkedComplete(folder).Should().BeTrue();
        repo.CurrentLinkTarget.Should().Be(folder);
        new DirectoryInfo(Path.Combine(folder, "outputs")).LinkTarget.Should().Be(Path.Combine(repo.DataDir, "outputs"));
        File.Exists(Path.Combine(folder, "LICENSE")).Should().BeTrue();
        File.Exists(Path.Combine(folder, "THIRD-PARTY-NOTICES.txt")).Should().BeTrue();
        repo.Calls.Should().Contain("shortcut " + repo.CurrentLink);
        repo.Calls.Where(call => call.StartsWith("dotnet ")).Should().Equal(
            "dotnet build DiffusionNexus.sln -p:Version=0.11.0.2483",
            "dotnet test DiffusionNexus.sln",
            "dotnet publish DiffusionNexus.UI.csproj -p:Version=0.11.0.2483");
        repo.Calls.Should().NotContain(call => call.StartsWith("git commit") || call.StartsWith("git push"));
        repo.PropsText.Should().Be(FakeRepo.OriginalProps);
    }

    [Theory]
    [InlineData("feat: a tab|fix: a crash", "0.12.0.2483")]
    [InlineData("fix: a crash", "0.11.1.2483")]
    [InlineData("", "0.11.0.2483")]
    public void AStableBuild_CarriesTheVersionTheNextReleaseGets(string subjects, string expected)
    {
        // release.yml counts up from the last tag, so the stable build of develop does too: the number
        // in the title bar is the one this code will ship as. With nothing new since the tag, develop
        // is the release itself.
        using var repo = new FakeRepo();

        var result = repo.Build(before: $"$env:FAKE_TAGS = 'v0.11.0'; $env:FAKE_LOG = '{subjects}'");

        result.ExitCode.Should().Be(0, result.Output);
        repo.CurrentLinkTarget.Should().Be(repo.VersionFolder(expected));
        repo.PropsText.Should().Be(FakeRepo.OriginalProps);
    }

    [Fact]
    public void AStableBuild_FetchesTheReleaseTags()
    {
        // Release tags sit on main's merge commits, which develop never contains, so fetching develop
        // alone never brings them: the build would count from an old tag and stamp a number that has
        // already shipped. --force: a release tag re-made on origin otherwise stops the fetch with
        // "would clobber existing tag", which the build reports as a network problem.
        using var repo = new FakeRepo();

        var result = repo.Build();

        result.ExitCode.Should().Be(0, result.Output);
        repo.Calls.Should().Contain(call =>
            call.StartsWith("git fetch") && call.Contains("--tags") && call.Contains("--force") && call.EndsWith("origin develop"));
    }

    [Fact]
    public void ASecondRunOfTheSameCommit_LeavesTheInstalledVersionAlone()
    {
        // develop has not moved, so the count - and the folder - are the same as last time. That
        // folder is the one the Start Menu opens.
        using var repo = new FakeRepo();
        repo.Build().ExitCode.Should().Be(0);
        var folder = repo.VersionFolder("0.11.0.2483");

        var result = repo.Build();

        result.ExitCode.Should().Be(1);
        result.Output.Should().Contain("0.11.0.2483 is already published");
        File.Exists(Path.Combine(folder, ExeName)).Should().BeTrue();
        repo.Calls.Count(call => call.StartsWith("dotnet build")).Should().Be(1);
    }

    [Fact]
    public void AfterTheStableRootWasChangedAndChangedBack_TheStartMenuEntryIsPutRight_WithoutANewCommit()
    {
        // The version in the first root is installed, so the build was refused while the entry went on opening the
        // other root. And the data the user worked with last is in that other root, also when this one has its own.
        using var repo = new FakeRepo();
        repo.Build().ExitCode.Should().Be(0);
        File.WriteAllText(Path.Combine(repo.CurrentLink, "mappings.xml"), "<first />");
        File.WriteAllText(Path.Combine(repo.DataDir, "outputs", "canvas-0001.png"), "an image");
        var elsewhere = Directory.CreateDirectory(Path.Combine(repo.Outside, "stable [x] here")).FullName;
        repo.Build(before: repo.SavedRoot(elsewhere)).ExitCode.Should().Be(0);
        var otherLink = Path.Combine(elsewhere, "DiffusionNexus");
        File.WriteAllText(Path.Combine(otherLink, "mappings.xml"), "<second />");
        File.WriteAllText(Path.Combine(otherLink, "outputs", "canvas-0002.png"), "an image");
        repo.ForgetCalls();

        var back = repo.Build(before: $"$env:FAKE_RUNNING_FROM = '{Path.Combine(otherLink, ExeName)}'");
        var again = repo.Build();

        back.ExitCode.Should().Be(0, back.Output);
        back.Output.Should().Contain("the Start Menu entry opened " + Path.Combine(otherLink, ExeName));
        back.Output.Should().Contain("already installed, so nothing was built");
        repo.ShortcutTarget.Should().Be(Path.Combine(repo.CurrentLink, ExeName));
        back.Output.Should().Contain("other custom mappings of LoRA sort than this version: " + Path.Combine(otherLink, "mappings.xml"));
        back.Output.Should().Contain("stay in " + Path.Combine(elsewhere, "DiffusionNexus-data", "outputs"));
        back.Output.Should().Contain("is still running from " + Path.Combine(otherLink, ExeName));
        File.ReadAllText(Path.Combine(repo.CurrentLink, "mappings.xml")).Should().Be("<first />");

        again.ExitCode.Should().Be(1);
        again.Output.Should().Contain("already published").And.Contain($"{repo.CurrentLink} opens it.");
        again.Output.Should().NotContain("Start Menu entry").And.NotContain("earlier builds");
        repo.Calls.Should().NotContain(call => call.StartsWith("dotnet "));
    }

    [Theory]
    [InlineData("101")]
    [InlineData("102")]
    public void AStableRootMovedByHand_IsRefused_AndMovedBackEverythingIsThere(string commitCount)
    {
        // A junction keeps the path it was made with. Put right here, only some of the links would follow, and the
        // images and the mappings were split between two places. With a new commit and without one.
        using var repo = new FakeRepo();
        ARootInUse(repo);
        var moved = Path.Combine(repo.Outside, "moved");
        Directory.Move(repo.Root, moved);
        repo.ForgetCalls();
        var before = State(moved);

        var refused = repo.Build(before: $"{repo.SavedRoot(moved)}; $env:FAKE_COMMIT_COUNT = '{commitCount}'");

        refused.ExitCode.Should().Be(1);
        refused.Output.Should().Contain("was moved or copied by hand").And.Contain($"move this folder back to {repo.Root}");
        refused.Output.Should().Contain("Nothing was built and nothing was changed").And.NotContain("already published");
        repo.Calls.Should().NotContain(call => call.StartsWith("dotnet build") || call.StartsWith("shortcut"));
        State(moved).Should().Equal(before);

        Directory.Move(moved, repo.Root);
        repo.Build(before: "$env:FAKE_COMMIT_COUNT = '102'").ExitCode.Should().Be(0);
        File.ReadAllText(Path.Combine(repo.CurrentLink, "mappings.xml")).Should().Be("<newest />");
        File.Exists(Path.Combine(repo.CurrentLink, "outputs", "canvas-0001.png")).Should().BeTrue();
    }

    [Fact]
    public void TheNewPlaceAfterAMovedRoot_HasTheImagesAndTheNewestMappings()
    {
        // The other way out of the refusal, followed step by step.
        using var repo = new FakeRepo();
        ARootInUse(repo);
        var moved = Path.Combine(repo.Outside, "moved");
        Directory.Move(repo.Root, moved);
        var empty = Directory.CreateDirectory(Path.Combine(repo.Outside, "empty")).FullName;

        var refused = repo.Build(before: $"{repo.SavedRoot(moved)}; $env:FAKE_COMMIT_COUNT = '102'");

        var lines = Lines(refused.Output);
        lines.Should().Contain($"2. Copy {Path.Combine(moved, "DiffusionNexus-data")} into it.");
        // Newest first, and the shared ones are in the list too, so that an old leftover is not taken over them.
        var files = lines.Where(line => line.EndsWith("mappings.xml")).Select(line => line[(line.IndexOf("  ", StringComparison.Ordinal) + 2)..]).ToArray();
        files.Select(File.ReadAllText).Should().Equal("<newest />", "<older />");
        Directory.Move(Path.Combine(moved, "DiffusionNexus-data"), Path.Combine(empty, "DiffusionNexus-data"));
        File.Copy(files[0], Path.Combine(empty, "DiffusionNexus-data", "mappings.xml"), overwrite: true);

        var result = repo.Build(before: $"{repo.SavedRoot(empty)}; $env:FAKE_COMMIT_COUNT = '102'");

        result.ExitCode.Should().Be(0, result.Output);
        File.ReadAllText(Path.Combine(empty, "DiffusionNexus", "mappings.xml")).Should().Be("<newest />");
        File.Exists(Path.Combine(empty, "DiffusionNexus", "outputs", "canvas-0001.png")).Should().BeTrue();
    }

    [Theory]
    [InlineData("101", false, "pwsh")]
    [InlineData("101", true, "powershell")]
    [InlineData("102", false, "powershell")]
    [InlineData("102", true, "pwsh")]
    public void AMovedRootWithABuildAtTheOldPlaceSince_LosesNothingWhicheverWayIsTaken(string commitCount, bool inANewPlace, string shell)
    {
        // The setting was not changed after the move, so a build started anew at the old place. With the same commit
        // the links of the moved folder lead somewhere again, and the nearly empty old place was taken for the original.
        using var repo = new FakeRepo();
        ARootInUse(repo);
        var movedOutputs = Directory.CreateDirectory(Path.Combine(repo.DataDir, "outputs", "2026")).Parent!.FullName;
        File.WriteAllText(Path.Combine(movedOutputs, "2026", "canvas-0002.png"), "an image");
        File.WriteAllText(Path.Combine(movedOutputs, ".favorites.json"), "[ \"canvas-0001.png\" ]");
        var moved = Path.Combine(repo.Outside, "moved");
        Directory.Move(repo.Root, moved);
        movedOutputs = Path.Combine(moved, "DiffusionNexus-data", "outputs");
        repo.Build(before: $"$env:FAKE_COMMIT_COUNT = '{commitCount}'").ExitCode.Should().Be(0);
        var oldOutputs = Path.Combine(repo.DataDir, "outputs");
        File.WriteAllText(Path.Combine(oldOutputs, "anew.png"), "an image");
        File.WriteAllText(Path.Combine(oldOutputs, ".favorites.json"), "[]");

        var refused = repo.Build(before: $"{repo.SavedRoot(moved)}; $env:FAKE_COMMIT_COUNT = '103'", shell: shell);

        refused.ExitCode.Should().Be(1);
        refused.Output.Should().Contain($"{repo.Root} is still there").And.NotContain("original");
        var lines = Lines(refused.Output);
        lines.Should().Contain($"2 file(s) of {movedOutputs} are not in {oldOutputs}.");
        lines.Should().Contain($"1 file(s) of {movedOutputs} are in {oldOutputs} under the same name with another content. Do not copy those over.");
        Array.FindIndex(lines, line => line.Contains("file(s) of")).Should().BeLessThan(Array.FindIndex(lines, line => line.Contains("is still there")));

        // Followed as it says: the folder to go on with, the data folder it names, and the files that are not in it.
        string root = repo.Root, outputs = oldOutputs;
        if (inANewPlace)
        {
            var copied = lines.Single(line => line.StartsWith("2. Copy "))["2. Copy ".Length..^" into it.".Length];
            root = Path.Combine(repo.Outside, "empty");
            Directory.CreateDirectory(root);
            Cmd.Run($"/c robocopy \"{copied}\" \"{Path.Combine(root, "DiffusionNexus-data")}\" /E /NJH /NJS").ExitCode.Should().BeLessThan(8);
            outputs = Path.Combine(root, "DiffusionNexus-data", "outputs");
        }

        foreach (var line in lines.Where(line => line.Contains("file(s) of") && line.Contains("are not in")))
        {
            var from = line[(line.IndexOf(" of ", StringComparison.Ordinal) + 4)..line.IndexOf(" are not in ", StringComparison.Ordinal)];
            Cmd.Run($"/c robocopy \"{from}\" \"{outputs}\" /E /XC /XN /XO /NJH /NJS").ExitCode.Should().BeLessThan(8);
        }

        var newest = lines.First(line => line.EndsWith("mappings.xml"));
        File.Copy(
            newest[(newest.IndexOf("  ", StringComparison.Ordinal) + 2)..],
            Path.Combine(root, inANewPlace ? "DiffusionNexus-data" : "DiffusionNexus", "mappings.xml"),
            overwrite: true);
        var result = repo.Build(before: $"{repo.SavedRoot(root)}; $env:FAKE_COMMIT_COUNT = '103'");

        result.ExitCode.Should().Be(0, result.Output);
        var link = Path.Combine(root, "DiffusionNexus");
        foreach (var image in new[] { "canvas-0001.png", @"2026\canvas-0002.png", "anew.png" })
        {
            File.Exists(Path.Combine(link, "outputs", image)).Should().BeTrue(image);
        }

        File.ReadAllText(Path.Combine(link, "mappings.xml")).Should().Be("<newest />");
    }

    [Fact]
    public void AVersionFolderFromAnotherRoot_HasOnlyToBeTakenOutAgain()
    {
        using var repo = new FakeRepo();
        ARootInUse(repo);
        var other = Path.Combine(repo.Outside, "other");
        repo.Build(before: $"{repo.SavedRoot(other)}; $env:FAKE_COMMIT_COUNT = '99'").ExitCode.Should().Be(0);
        var stranger = repo.VersionFolder("0.11.0.99");
        Directory.Move(Path.Combine(other, "DiffusionNexus-0.11.0.99"), stranger);

        var refused = repo.Build(before: "$env:FAKE_COMMIT_COUNT = '102'");

        refused.ExitCode.Should().Be(1);
        refused.Output.Should().Contain($"The version folder {stranger} was moved or copied here by hand").And.Contain($"Move that folder back to {other}");
        refused.Output.Should().NotContain("Set the stable folder");

        Directory.Move(stranger, Path.Combine(other, "DiffusionNexus-0.11.0.99"));
        repo.Build(before: "$env:FAKE_COMMIT_COUNT = '102'").ExitCode.Should().Be(0);
    }

    [Fact]
    public void AfterAMovedRoot_MappingsTheUserDeletedAreNotAdvisedBack()
    {
        using var repo = new FakeRepo();
        ARootInUse(repo);
        File.Delete(Path.Combine(repo.CurrentLink, "mappings.xml"));
        var moved = Path.Combine(repo.Outside, "moved");
        Directory.Move(repo.Root, moved);

        var result = repo.Build(before: repo.SavedRoot(moved));

        result.Output.Should().Contain("Delete mappings.xml from that copy if you deleted your custom mappings");
        result.Output.Should().NotContain("Copy the newest mappings");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ACopyWhoseLinksLeadToTheOriginal_IsRefused(bool withItsCurrentLink)
    {
        // robocopy /SJ keeps the links. The app started from the copy saved into the original, or the version folder
        // alone did, with the current link deleted.
        using var repo = new FakeRepo();
        ARootInUse(repo);
        var copy = Path.Combine(repo.Outside, "copy");
        Cmd.Run($"/c robocopy \"{repo.Root}\" \"{copy}\" /E /SJ /NJH /NJS").ExitCode.Should().BeLessThan(8);
        File.WriteAllText(Path.Combine(repo.DataDir, "outputs", "later.png"), "an image");
        if (!withItsCurrentLink)
        {
            Directory.Delete(Path.Combine(copy, "DiffusionNexus"));
        }

        var before = State(copy);
        var result = repo.Build(before: $"{repo.SavedRoot(copy)}; $env:FAKE_COMMIT_COUNT = '101'");

        result.ExitCode.Should().Be(1);
        result.Output.Should().Contain("was moved or copied by hand").And.Contain($"{repo.Root} is still there");
        result.Output.Should().NotContain("Not all of your images", "both ways go on with the folder that has them all");
        result.Output.Should().Contain($"2. Copy {repo.DataDir} into it.");
        result.Output.Should().Contain($"'{repo.Root}', 'User')");
        State(copy).Should().Equal(before);
    }

    [Fact]
    public void ACurrentLinkThatAloneLeadsToAnotherRoot_IsRefused()
    {
        // The versions here are in order, but the Start Menu opens one of another root: its mappings are the ones the
        // user has, and a build would take them along and leave its images.
        using var repo = new FakeRepo();
        ARootInUse(repo);
        var other = Directory.CreateDirectory(Path.Combine(repo.Outside, "other", "DiffusionNexus-0.11.0.101")).FullName;
        Directory.Delete(repo.CurrentLink);
        Pwsh.Run($"New-Item -ItemType Junction -Path '{repo.CurrentLink}' -Target '{other}' | Out-Null").ExitCode.Should().Be(0);

        var result = repo.Build(before: "$env:FAKE_COMMIT_COUNT = '102'");

        result.ExitCode.Should().Be(1);
        result.Output.Should().Contain($"{repo.CurrentLink} leads to {other}");
        repo.CurrentLinkTarget.Should().Be(other);
    }

    [Fact]
    public void ACopyWhoseLinksBecameFolders_IsRefusedUntilItsImagesAreLookedAt()
    {
        // The Explorer and robocopy /E do this. "Already published" left the images in the version folder, for the
        // user to delete with it.
        using var repo = new FakeRepo();
        ARootInUse(repo);
        var copy = Path.Combine(repo.Outside, "copy");
        Cmd.Run($"/c robocopy \"{repo.Root}\" \"{copy}\" /E /NJH /NJS").ExitCode.Should().BeLessThan(8);
        var link = Path.Combine(copy, "DiffusionNexus");
        var outputs = Path.Combine(copy, "DiffusionNexus-0.11.0.101", "outputs");
        File.WriteAllText(Path.Combine(outputs, "canvas-0002.png"), "saved since");
        var sameCommit = $"{repo.SavedRoot(copy)}; $env:FAKE_COMMIT_COUNT = '101'";

        var folderForLink = repo.Build(before: sameCommit);
        Directory.Delete(link, recursive: true);
        var folderForOutputs = repo.Build(before: sameCommit);
        File.Move(Path.Combine(outputs, "canvas-0002.png"), Path.Combine(copy, "DiffusionNexus-data", "outputs", "canvas-0002.png"));
        File.Delete(Path.Combine(outputs, "canvas-0001.png"));
        var emptyOutputs = repo.Build(before: sameCommit);
        Directory.Delete(outputs);
        var result = repo.Build(before: sameCommit);

        folderForLink.ExitCode.Should().Be(1);
        folderForLink.Output.Should().Contain("A copy of the stable folder turns that link into a folder").And.NotContain("clone");
        folderForOutputs.ExitCode.Should().Be(1);
        folderForOutputs.Output.Should().Contain($"{outputs} is a folder").And.Contain("It holds 2 file(s)").And.NotContain("already published");
        emptyOutputs.Output.Should().Contain($"{outputs} is a folder").And.Contain("It holds no files. Delete it");
        result.ExitCode.Should().Be(0, result.Output);
        // Version 100 still has its folder: named, and left alone.
        result.Output.Should().Contain(Path.Combine(copy, "DiffusionNexus-0.11.0.100", "outputs") + " is a folder with files in it");
        File.Exists(Path.Combine(link, "outputs", "canvas-0002.png")).Should().BeTrue();
        File.ReadAllText(Path.Combine(link, "mappings.xml")).Should().Be("<newest />");
    }

    [Fact]
    public void AnOutputsFolderInTheVersionTheStartMenuOpens_StopsTheNextVersionToo()
    {
        using var repo = new FakeRepo();
        repo.Build(before: "$env:FAKE_COMMIT_COUNT = '100'").ExitCode.Should().Be(0);
        var outputs = Path.Combine(repo.VersionFolder("0.11.0.100"), "outputs");
        Directory.Delete(outputs);
        File.WriteAllText(Path.Combine(Directory.CreateDirectory(outputs).FullName, "canvas-0001.png"), "an image");
        repo.ForgetCalls();

        var result = repo.Build(before: "$env:FAKE_COMMIT_COUNT = '101'");

        result.ExitCode.Should().Be(1);
        result.Output.Should().Contain($"{outputs} is a folder").And.Contain("It holds 1 file(s)");
        repo.Calls.Should().NotContain(call => call.StartsWith("dotnet build"));
    }

    [Fact]
    public void AnOutputsFolderInAnOlderVersion_IsNamedAtTheEnd()
    {
        using var repo = new FakeRepo();
        repo.Build(before: "$env:FAKE_COMMIT_COUNT = '100'").ExitCode.Should().Be(0);
        repo.Build(before: "$env:FAKE_COMMIT_COUNT = '101'").ExitCode.Should().Be(0);
        var outputs = Path.Combine(repo.VersionFolder("0.11.0.100"), "outputs");
        Directory.Delete(outputs);
        var image = Path.Combine(Directory.CreateDirectory(outputs).FullName, "canvas-0001.png");
        File.WriteAllText(image, "an image");

        var result = repo.Build(before: "$env:FAKE_COMMIT_COUNT = '102'");

        result.ExitCode.Should().Be(0, result.Output);
        result.Output.Should().Contain($"{outputs} is a folder with files in it");
        File.Exists(image).Should().BeTrue();
    }

    [Fact]
    public void WithoutACurrentLink_MappingsThatAreNotTheSharedOnesAreNamed()
    {
        // Nothing tells which version was used last. The build said there was nothing to carry over.
        using var repo = new FakeRepo();
        repo.Build(before: "$env:FAKE_COMMIT_COUNT = '100'").ExitCode.Should().Be(0);
        var own = Path.Combine(repo.VersionFolder("0.11.0.100"), "mappings.xml");
        File.WriteAllText(own, "<mine />");
        Directory.Delete(repo.CurrentLink);

        var result = repo.Build(before: "$env:FAKE_COMMIT_COUNT = '101'");
        var next = repo.Build(before: "$env:FAKE_COMMIT_COUNT = '102'");

        result.ExitCode.Should().Be(0, result.Output);
        Lines(result.Output).Should().Contain(line => line.EndsWith("  " + own));
        result.Output.Should().Contain($"copy it to {Path.Combine(repo.CurrentLink, "mappings.xml")}").And.NotContain("in the current version - nothing");
        next.ExitCode.Should().Be(0, next.Output);
        next.Output.Should().NotContain(own);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TheOutputsLinkOfAnInstalledVersion_IsPutBack(bool itIsGone)
    {
        // The link itself deleted by hand, or the shared folder it leads to: the app cannot write through a dead link.
        using var repo = new FakeRepo();
        repo.Build().ExitCode.Should().Be(0);
        var outputs = Path.Combine(repo.VersionFolder("0.11.0.2483"), "outputs");
        Directory.Delete(itIsGone ? outputs : Path.Combine(repo.DataDir, "outputs"));

        var result = repo.Build();

        result.ExitCode.Should().Be(0, result.Output);
        result.Output.Should().Contain($"{outputs} led nowhere and leads to");
        new DirectoryInfo(outputs).LinkTarget.Should().Be(Path.Combine(repo.DataDir, "outputs"));
        Directory.Exists(Path.Combine(repo.DataDir, "outputs")).Should().BeTrue();
        repo.Calls.Count(call => call.StartsWith("dotnet build")).Should().Be(1);
    }

    [Fact]
    public void ACurrentLinkToADeletedVersion_GivesWayToTheInstalledOne()
    {
        using var repo = new FakeRepo();
        repo.Build(before: "$env:FAKE_COMMIT_COUNT = '100'").ExitCode.Should().Be(0);
        repo.Build(before: "$env:FAKE_COMMIT_COUNT = '101'").ExitCode.Should().Be(0);
        var old = repo.VersionFolder("0.11.0.100");
        Directory.Delete(repo.CurrentLink);
        Pwsh.Run($"New-Item -ItemType Junction -Path '{repo.CurrentLink}' -Target '{old}' | Out-Null").ExitCode.Should().Be(0);
        FakeRepo.DeleteVersion(old);

        var result = repo.Build(before: "$env:FAKE_COMMIT_COUNT = '101'");

        result.ExitCode.Should().Be(0, result.Output);
        repo.CurrentLinkTarget.Should().Be(repo.VersionFolder("0.11.0.101"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ARepair_NamesAnAppOfThisRootThatRunsAnotherVersion(bool anotherVersion)
    {
        // Somebody went back to 100, runs it through the link, and then deletes the link to go on with 101. Once the
        // link is made again, the path the app was started by leads to 101, whatever it runs.
        using var repo = new FakeRepo();
        repo.Build(before: "$env:FAKE_COMMIT_COUNT = '100'").ExitCode.Should().Be(0);
        repo.Build(before: "$env:FAKE_COMMIT_COUNT = '101'").ExitCode.Should().Be(0);
        Directory.Delete(repo.CurrentLink);
        var exe = Path.Combine(anotherVersion ? repo.CurrentLink : repo.VersionFolder("0.11.0.101"), ExeName);

        var result = repo.Build(before: $"$env:FAKE_COMMIT_COUNT = '101'; $env:FAKE_RUNNING_FROM = '{exe}'");

        result.ExitCode.Should().Be(0, result.Output);
        result.Output.Contains("was started through " + repo.CurrentLink).Should().Be(anotherVersion, result.Output);
        result.Output.Should().NotContain("is still running from");
    }

    [Fact]
    public void AnAppOfTheSameVersionInAnotherRoot_IsNotToldToRestart()
    {
        using var repo = new FakeRepo();
        repo.Build().ExitCode.Should().Be(0);
        var exe = Path.Combine(repo.CurrentLink, ExeName);

        var result = repo.Build(before: $"{repo.SavedRoot(Path.Combine(repo.Outside, "stable here"))}; $env:FAKE_RUNNING_FROM = '{exe}'");

        result.ExitCode.Should().Be(0, result.Output);
        result.Output.Should().Contain($"still running from {exe} (PID 4242) - the same version").And.NotContain("restart it");
    }

    [Theory]
    [InlineData(true, "puts the link back")]
    [InlineData(false, "rebuilds it")]
    public void ACurrentLinkThatCannotBeMade_SaysWhatTheNextRunDoes(bool installed, string nextRun)
    {
        using var temp = new TempFolder();
        var folder = Path.Combine(temp.Path, "DiffusionNexus-0.11.0.9");

        var result = Pwsh.RunCommon(
            $"Write-InstallMarker '{folder}' '0.11.0.9' {(installed ? "-Complete" : "")}; function New-Item {{ throw 'the junction is refused' }}; " +
            $"Set-CurrentLink '{temp.Path}' '{folder}'");

        result.ExitCode.Should().Be(1, result.Output);
        result.Output.Should().Contain("the next run of this commit " + nextRun);
    }

    [Fact]
    public void AnOutputsLinkThatCannotBeMade_IsSaidInWords()
    {
        using var repo = new FakeRepo();
        repo.Build().ExitCode.Should().Be(0);
        Directory.Delete(Path.Combine(repo.VersionFolder("0.11.0.2483"), "outputs"));

        var result = repo.Build(before: $"$env:FAKE_NO_JUNCTION_TO = '{Path.Combine(repo.DataDir, "outputs")}'");

        result.ExitCode.Should().Be(1, result.Output);
        result.Output.Should().Contain("Could not make the link").And.Contain("the junction is refused");
    }

    /// <summary>
    /// Two versions and an image. The shared mappings are older than those of the current version, where the user deleted
    /// all and made new ones: the file there is no longer the shared one.
    /// </summary>
    private static void ARootInUse(FakeRepo repo)
    {
        repo.Build(before: "$env:FAKE_COMMIT_COUNT = '100'").ExitCode.Should().Be(0);
        File.WriteAllText(Path.Combine(repo.CurrentLink, "mappings.xml"), "<older />");
        repo.Build(before: "$env:FAKE_COMMIT_COUNT = '101'").ExitCode.Should().Be(0);
        var own = Path.Combine(repo.VersionFolder("0.11.0.101"), "mappings.xml");
        File.Delete(own);
        File.WriteAllText(own, "<newest />");
        foreach (var older in new[] { repo.DataDir, repo.VersionFolder("0.11.0.100") })
        {
            File.SetLastWriteTimeUtc(Path.Combine(older, "mappings.xml"), DateTime.UtcNow.AddDays(-1));
        }

        File.WriteAllText(Path.Combine(repo.DataDir, "outputs", "canvas-0001.png"), "an image");
    }

    /// <summary>Everything in a folder, with where each link leads; a link is not followed.</summary>
    private static string[] State(string folder) =>
        [.. Directory.EnumerateFileSystemEntries(folder, "*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint })
            .Concat(new DirectoryInfo(folder).EnumerateDirectories("*", SearchOption.TopDirectoryOnly).SelectMany(child => child.LinkTarget is null ? child.EnumerateDirectories() : [child])
                .Where(child => child.LinkTarget is not null).Select(child => $"{child.FullName} -> {child.LinkTarget}"))
            .Order(StringComparer.Ordinal)];

    [Fact]
    public void AMissingCurrentLink_IsPutBack_AndOneToAnotherVersionStays()
    {
        using var repo = new FakeRepo();
        repo.Build(before: "$env:FAKE_COMMIT_COUNT = '100'").ExitCode.Should().Be(0);
        repo.Build(before: "$env:FAKE_COMMIT_COUNT = '101'").ExitCode.Should().Be(0);
        Directory.Delete(repo.CurrentLink);

        var putBack = repo.Build(before: "$env:FAKE_COMMIT_COUNT = '101'");

        putBack.ExitCode.Should().Be(0, putBack.Output);
        putBack.Output.Should().Contain($"{repo.CurrentLink} led nowhere and opens");
        repo.CurrentLinkTarget.Should().Be(repo.VersionFolder("0.11.0.101"));

        // Somebody went back to the old version.
        Directory.Delete(repo.CurrentLink);
        var old = repo.VersionFolder("0.11.0.100");
        Pwsh.Run($"New-Item -ItemType Junction -Path '{repo.CurrentLink}' -Target '{old}' | Out-Null").ExitCode.Should().Be(0);

        var left = repo.Build(before: "$env:FAKE_COMMIT_COUNT = '101'");

        left.ExitCode.Should().Be(1);
        left.Output.Should().Contain($"{repo.CurrentLink} opens {old}, not this version");
        repo.CurrentLinkTarget.Should().Be(old);
    }

    [Fact]
    public void NoShortcut_LeavesAnEntryThatOpensAnotherRoot_AndTheRefusalSaysWhatItOpens()
    {
        using var repo = new FakeRepo();
        repo.Build().ExitCode.Should().Be(0);
        repo.ForgetCalls();

        var result = repo.Build("-NoShortcut", before: @"$env:FAKE_SHORTCUT_TARGET = 'D:\Other\DiffusionNexus\DiffusionNexus.UI.exe'");

        result.ExitCode.Should().Be(1);
        result.Output.Should().Contain(@"The Start Menu entry opens D:\Other\DiffusionNexus\DiffusionNexus.UI.exe");
        repo.Calls.Should().NotContain(call => call.StartsWith("shortcut"));
    }

    [Fact]
    public void AStartMenuEntryThatCannotBeWritten_IsAWarning_AndTheNextRunWritesIt()
    {
        // It ended the script with PowerShell's own error: the version was marked finished by then, so no later run
        // wrote the entry, and where the earlier images are was never said.
        using var repo = new FakeRepo();
        repo.Build(before: "$env:FAKE_COMMIT_COUNT = '100'").ExitCode.Should().Be(0);
        File.WriteAllText(Path.Combine(repo.DataDir, "outputs", "canvas-0001.png"), "an image");
        var elsewhere = Directory.CreateDirectory(Path.Combine(repo.Outside, "stable here")).FullName;
        var saved = repo.SavedRoot(elsewhere);

        var failed = repo.Build(before: $"{saved}; $env:FAKE_SHORTCUT_FAILS = '1'");
        var failedAgain = repo.Build(before: $"{saved}; $env:FAKE_SHORTCUT_FAILS = '1'");
        var written = repo.Build(before: saved);

        failed.ExitCode.Should().Be(0, failed.Output);
        failed.Output.Should().Contain("the Start Menu entry could not be written - the Start Menu is read-only");
        failed.Output.Should().Contain("Build complete").And.Contain("stay in " + Path.Combine(repo.DataDir, "outputs"));
        failed.Output.Should().NotContain("Start it from the Start Menu").And.Contain("Start it: ");
        failedAgain.ExitCode.Should().Be(1, failedAgain.Output);
        written.ExitCode.Should().Be(0, written.Output);
        repo.ShortcutTarget.Should().Be(Path.Combine(elsewhere, "DiffusionNexus", ExeName));
    }

    [Theory]
    [InlineData("DiffusionNexus")]
    [InlineData("DiffusionNexus-0.11.0.2483")]
    [InlineData(@"DiffusionNexus-0.11.0.2483\libvlc")]
    [InlineData(@"DiffusionNexus\not there yet")]
    public void AStableRootInAnInstalledVersion_IsRefused(string below)
    {
        // The next version would lie in that one and go with it, and so would the user's images beside it.
        using var repo = new FakeRepo();
        repo.Build().ExitCode.Should().Be(0);
        Directory.CreateDirectory(Path.Combine(repo.CurrentLink, "libvlc"));
        var before = Directory.GetFileSystemEntries(repo.CurrentLink).Length;
        repo.ForgetCalls();

        var result = repo.Build(before: repo.SavedRoot(Path.Combine(repo.Root, below)));

        result.ExitCode.Should().Be(1);
        result.Output.Should().Contain("which is in an installed version").And.Contain("Settings > Yard");
        repo.Calls.Should().NotContain(call => call.StartsWith("dotnet "));
        Directory.GetFileSystemEntries(repo.CurrentLink).Length.Should().Be(before);
    }

    [Fact]
    public void AnInstallAboveAFolder_IsFoundOfEveryApp_AndThroughALink()
    {
        // The plain parent of the versions holds no marker, and that is the stable root everybody has.
        using var temp = new TempFolder();
        var install = Directory.CreateDirectory(Path.Combine(temp.Path, "root", "Other-1.0", "sub")).Parent!.FullName;
        File.WriteAllText(Path.Combine(install, "other-install.json"), "{ \"installedAt\": \"2026-01-01\" }");
        // Not a build's marker, only a name that ends like one. And a link that leads nowhere is no error.
        File.WriteAllText(Path.Combine(temp.Path, "root", "npm-install.json"), "{ \"name\": \"tool\" }");
        var dead = Path.Combine(temp.Path, "dead");
        var alias = Path.Combine(temp.Path, "alias");

        var result = Pwsh.RunCommon(
            $"New-Item -ItemType Junction -Path '{alias}' -Target '{Path.Combine(install, "sub")}' | Out-Null; " +
            $"\"[$(Get-InstallAbove '{Path.Combine(install, "sub", "deeper")}')]\"; " +
            $"\"[$(Get-InstallAbove '{Path.Combine(alias, "deeper")}')]\"; " +
            $"New-Item -ItemType Junction -Path '{Path.Combine(install, "out")}' -Target '{temp.Path}' | Out-Null; " +
            $"\"[$(Get-InstallAbove '{Path.Combine(install, "out", "deeper")}')]\"; " +
            $"\"[$(Get-InstallAbove '{Path.Combine(temp.Path, "root")}')]\"; " +
            $"New-Item -ItemType Junction -Path '{dead}' -Target '{Directory.CreateDirectory(Path.Combine(temp.Path, "gone")).FullName}' | Out-Null; Remove-Item '{Path.Combine(temp.Path, "gone")}'; " +
            $"\"[$(Get-InstallAbove '{Path.Combine(dead, "deeper")}')]\"");

        result.ExitCode.Should().Be(0, result.Output);
        Lines(result.Output).Should().Equal($"[{install}]", $"[{install}]", $"[{install}]", "[]", "[]");
    }

    [Fact]
    public void MappingsDeletedInACurrentVersionThatLostItsExe_StayDeleted()
    {
        // Its folder is still there and has none, so that is what the user left. The shared file has the old ones.
        using var repo = new FakeRepo();
        repo.Build(before: "$env:FAKE_COMMIT_COUNT = '100'").ExitCode.Should().Be(0);
        File.WriteAllText(Path.Combine(repo.VersionFolder("0.11.0.100"), "mappings.xml"), "<old />");
        repo.Build(before: "$env:FAKE_COMMIT_COUNT = '101'").ExitCode.Should().Be(0);
        var folder = repo.VersionFolder("0.11.0.101");
        File.Delete(Path.Combine(folder, "mappings.xml"));
        File.Delete(Path.Combine(folder, ExeName));

        var result = repo.Build(before: "$env:FAKE_COMMIT_COUNT = '101'");

        result.ExitCode.Should().Be(0, result.Output);
        File.Exists(Path.Combine(folder, ExeName)).Should().BeTrue();
        File.Exists(Path.Combine(folder, "mappings.xml")).Should().BeFalse();
    }

    [Fact]
    public void APortableDatabaseInACurrentVersionWithoutItsExe_IsNotCleaned()
    {
        // The app uses a database beside its exe instead of the one in %LocalAppData%: the user's models and settings.
        using var repo = new FakeRepo();
        repo.Build().ExitCode.Should().Be(0);
        var folder = repo.VersionFolder("0.11.0.2483");
        var database = Path.Combine(folder, "Diffusion_Nexus-core.db");
        File.WriteAllText(database, "the user's");
        File.Delete(Path.Combine(folder, ExeName));
        repo.ForgetCalls();

        var result = repo.Build();

        result.ExitCode.Should().Be(1);
        result.Output.Should().Contain($"{database} is a database DiffusionNexus keeps beside its exe");
        File.ReadAllText(database).Should().Be("the user's");
        repo.CurrentLinkTarget.Should().Be(folder);
        repo.Calls.Should().NotContain(call => call.StartsWith("dotnet build"));
    }

    [Fact]
    public void WhatIsSavedWhileTheBuildRuns_IsNotCleanedEither()
    {
        // The build and the tests take minutes, and the half-built version may be started meanwhile.
        using var repo = new FakeRepo();
        repo.Build(before: "$env:FAKE_PUBLISH_FAILS = '1'").ExitCode.Should().Be(1);
        var database = Path.Combine(repo.VersionFolder("0.11.0.2483"), "Diffusion_Nexus-core.db");

        var result = repo.Build(before: $"$env:FAKE_TEST_WRITES = '{database}'");

        result.ExitCode.Should().Be(1);
        result.Output.Should().Contain("is a database DiffusionNexus keeps beside its exe");
        File.Exists(database).Should().BeTrue();
    }

    [Fact]
    public void Dotnet_RunsInTheRepo_AndOneThatCannotSayItsVersionStopsTheBuild()
    {
        // dotnet takes the SDK from the global.json of the folder it runs in, and one that fails printed an empty "[ok]".
        using var repo = new FakeRepo();
        repo.Build().ExitCode.Should().Be(0);
        repo.Calls.Where(call => call.StartsWith("in ")).Distinct().Should().Equal("in " + repo.Repo);
        repo.ForgetCalls();

        var result = repo.Build(before: "$env:FAKE_SDK_MISSING = '1'; $env:FAKE_COMMIT_COUNT = '1'");

        result.ExitCode.Should().Be(1);
        result.Output.Should().Contain("dotnet --version failed").And.NotContain("[ok] .NET SDK");
        result.Output.Should().Contain("9.0.100 [C:\\dotnet\\sdk]", "what dotnet says is shown");
        repo.Calls.Should().NotContain(call => call.StartsWith("dotnet "));
    }

    [Fact]
    public void AFolderWithASpaceAnApostropheAndBrackets_GetsThroughBuildCmd()
    {
        // build.cmd is what the messages name: a fresh Windows refuses a .ps1 that is typed into PowerShell.
        using var repo = new FakeRepo();
        var folder = Path.Combine(repo.Outside, "it's a [test] folder");

        var result = repo.BuildThroughCmd($"-InstallDir \"{folder}\"");

        result.ExitCode.Should().Be(0, result.Output);
        File.Exists(Path.Combine(folder, ExeName)).Should().BeTrue();
        FakeRepo.IsMarkedComplete(folder).Should().BeTrue();
        repo.Calls.Should().Contain("output " + folder);
    }

    [Fact]
    public void AFolderWhoseClosingQuoteWasSwallowed_IsRefused()
    {
        // "C:\a b\" typed in a Command Prompt, or 'C:\a b\' in Windows PowerShell: the quote and the next switches
        // become part of the path.
        using var repo = new FakeRepo();

        var result = repo.BuildThroughCmd($"-InstallDir \"{repo.Outside}\\a b\\\" -SkipTests");

        result.ExitCode.Should().Be(1, result.Output);
        result.Output.Should().Contain("-InstallDir holds a quote").And.Contain("Leave out the backslash");
        repo.Calls.Should().BeEmpty();
        Directory.GetFileSystemEntries(repo.Outside).Should().BeEmpty();
    }

    [Fact]
    public void TheCommandsOutOfTheMessages_RunAsTheyArePrinted()
    {
        // One names an example folder, one the folder of the build that failed. They are pasted into PowerShell, and
        // into a Command Prompt, which does not take single quotes off.
        using var repo = new FakeRepo();
        var folder = Path.Combine(repo.Outside, "it's a test");
        var quoted = folder.Replace("'", "''");

        var refused = repo.Build(before: $"$env:FAKE_BRANCH = 'feature/x'; $env:FAKE_EXAMPLE = '{quoted}'");
        var command = Lines(refused.Output).Single(line => line.StartsWith(@".\Scripts\build.cmd -InstallDir"));
        var failed = repo.Paste(command, before: "$env:FAKE_PUBLISH_FAILS = '1'");
        var clean = Lines(failed.Output).Single(line => line.EndsWith(" -Clean")).Split(":  ")[1];
        var result = repo.Paste(clean);
        var fromCmd = Cmd.Run($"/s /c \"cd /d \"{repo.Repo}\" && {clean}\"", ("DIFFUSIONNEXUS_BUILD_PAUSE", "never"));

        command.Should().Be($".\\Scripts\\build.cmd -InstallDir \"{folder}\"");
        result.ExitCode.Should().Be(0, result.Output);
        FakeRepo.IsMarkedComplete(folder).Should().BeTrue();
        fromCmd.ExitCode.Should().Be(0, fromCmd.Output);
        Directory.GetFileSystemEntries(repo.Outside).Should().Equal(folder);
    }

    [Theory]
    [InlineData(@"C:\a b\", "\"C:\\a b\"")]
    [InlineData(@"C:\", @"C:\")]
    [InlineData(@"C:\it's", "\"C:\\it's\"")]
    [InlineData(@"C:\it's $new", "'C:\\it''s $new'")]
    public void AFolderInAMessage_IsQuotedSoThatItCanBeTyped(string folder, string typed)
    {
        var result = Pwsh.RunCommon($"Format-PathArgument '{folder.Replace("'", "''")}'");

        Lines(result.Output).Should().Equal(typed);
    }

    [Fact]
    public void NoMessageAsksForAPs1ToBeTyped()
    {
        foreach (var script in new[] { "_common.ps1", "build.ps1", "README.md" })
        {
            File.ReadAllText(Path.Combine(Pwsh.ScriptsFolder, script)).Should().NotMatchRegex(@"(?m)\.\\Scripts\\build\.ps1(?! -Full)", script);
        }
    }

    [Fact]
    public void AVersionWhoseFolderWasDeletedByHand_IsBuiltAgain_WithTheMappingsTheVersionsShare()
    {
        // The link outlives the folder it names. It made the version look installed, so until develop got a new
        // commit every build was refused while the Start Menu entry opened nothing. And the version to carry the
        // mappings on from is the one built here: asked after the publish, it is there and has none.
        using var repo = new FakeRepo();
        repo.Build(before: "$env:FAKE_COMMIT_COUNT = '100'").ExitCode.Should().Be(0);
        File.WriteAllText(Path.Combine(repo.VersionFolder("0.11.0.100"), "mappings.xml"), "<kept />");
        repo.Build(before: "$env:FAKE_COMMIT_COUNT = '101'").ExitCode.Should().Be(0);
        var folder = repo.VersionFolder("0.11.0.101");
        var image = Path.Combine(repo.DataDir, "outputs", "canvas-0001.png");
        File.WriteAllText(image, "an image");
        FakeRepo.DeleteVersion(folder);

        var result = repo.Build(before: "$env:FAKE_COMMIT_COUNT = '101'");

        result.ExitCode.Should().Be(0, result.Output);
        File.Exists(Path.Combine(folder, ExeName)).Should().BeTrue();
        FakeRepo.IsMarkedComplete(folder).Should().BeTrue();
        repo.CurrentLinkTarget.Should().Be(folder);
        File.ReadAllText(Path.Combine(folder, "mappings.xml")).Should().Be("<kept />");
        File.Exists(image).Should().BeTrue();
    }

    [Fact]
    public void ARebuildOfADeletedVersionThatStopsHalfWay_DoesNotCountAsInstalled()
    {
        // With the dead link left in place, it would name the half-built folder, and the next run would call
        // that one "already published".
        using var repo = new FakeRepo();
        repo.Build().ExitCode.Should().Be(0);
        var folder = repo.VersionFolder("0.11.0.2483");
        FakeRepo.DeleteVersion(folder);
        var broken = repo.Build(before: "$env:FAKE_PUBLISH_FAILS = '1'");
        broken.ExitCode.Should().Be(1);
        broken.Output.Should().Contain("opens nothing until a build succeeds").And.NotContain("The current version is unchanged");
        File.Exists(Path.Combine(folder, ExeName)).Should().BeTrue("the publish got that far");
        repo.CurrentLinkTarget.Should().BeNull();

        var result = repo.Build();

        result.ExitCode.Should().Be(0, result.Output);
        repo.CurrentLinkTarget.Should().Be(folder);
        FakeRepo.IsMarkedComplete(folder).Should().BeTrue();
    }

    [Fact]
    public void ADeadLinkThatCannotBeRemoved_IsNamed()
    {
        using var repo = new FakeRepo();
        repo.Build().ExitCode.Should().Be(0);
        FakeRepo.DeleteVersion(repo.VersionFolder("0.11.0.2483"));

        var result = repo.Build(before: "$env:FAKE_LINK_STAYS = '1'");

        result.ExitCode.Should().Be(1);
        result.Output.Should().Contain($"Could not remove the link {repo.CurrentLink}");
        Directory.Exists(repo.VersionFolder("0.11.0.2483")).Should().BeFalse();
    }

    [Fact]
    public void ACurrentVersionWithoutItsExe_IsBuiltAgain_AndKeepsTheMappingsSavedInIt()
    {
        // A virus scanner can take the exe alone. The folder is cleaned for the rebuild, and its mappings.xml was
        // saved next to the app and is in no other place yet.
        using var repo = new FakeRepo();
        repo.Build().ExitCode.Should().Be(0);
        var folder = repo.VersionFolder("0.11.0.2483");
        File.WriteAllText(Path.Combine(folder, "mappings.xml"), "<saved here />");
        File.WriteAllText(Path.Combine(folder, "outputs", "canvas-0001.png"), "an image");
        File.Delete(Path.Combine(folder, ExeName));

        var result = repo.Build();

        result.ExitCode.Should().Be(0, result.Output);
        File.Exists(Path.Combine(repo.CurrentLink, ExeName)).Should().BeTrue();
        File.ReadAllText(Path.Combine(folder, "mappings.xml")).Should().Be("<saved here />");
        File.ReadAllText(Path.Combine(repo.DataDir, "mappings.xml")).Should().Be("<saved here />");
        File.Exists(Path.Combine(repo.DataDir, "outputs", "canvas-0001.png")).Should().BeTrue();
    }

    [Theory]
    [InlineData(@"outputs\canvas-0001.png", "is a real folder with files in it")]
    [InlineData("mappings.xml", "is not the one your versions share")]
    [InlineData("Diffusion_Nexus-core.db", "is a database DiffusionNexus keeps beside its exe")]
    [InlineData("Diffusion_Nexus-core.db-wal", "is a database DiffusionNexus keeps beside its exe")]
    public void AHalfBuiltVersionSomebodySavedIn_IsNotCleaned(string file, string message)
    {
        // Started by hand before the data was linked, the app saves into the folder itself. The next run of the
        // commit would clean it, images and all.
        using var repo = new FakeRepo();
        repo.Build(before: "$env:FAKE_PUBLISH_FAILS = '1'").ExitCode.Should().Be(1);
        var folder = repo.VersionFolder("0.11.0.2483");
        var saved = Path.Combine(folder, file);
        Directory.CreateDirectory(Path.GetDirectoryName(saved)!);
        File.WriteAllText(saved, "the user's");
        repo.ForgetCalls();

        var result = repo.Build();

        result.ExitCode.Should().Be(1);
        result.Output.Should().Contain(message);
        repo.Calls.Should().NotContain(call => call.StartsWith("dotnet build"), "a refusal does not wait for the tests");
        File.ReadAllText(saved).Should().Be("the user's");
        File.Exists(Path.Combine(folder, ExeName)).Should().BeTrue("nothing in the folder is touched");
    }

    [Theory]
    [InlineData("''")]
    [InlineData("' '")]
    public void AnEmptyInstallDir_StopsBeforeAnythingIsBuilt(string installDir)
    {
        // An empty variable after -InstallDir asked for a test build and got the real stable one.
        using var repo = new FakeRepo();

        var result = repo.Build($"-InstallDir {installDir}");

        result.ExitCode.Should().Be(1);
        result.Output.Should().Contain("-InstallDir is empty");
        repo.Calls.Should().BeEmpty();
        Directory.GetFileSystemEntries(repo.Root).Should().BeEmpty();
    }

    [Fact]
    public void TheStableRoot_IsTheOneTheEnvironmentVariableNames_WithItsData()
    {
        // A PC without E:. Every check goes by the same folder, and so does the data beside the versions.
        using var repo = new FakeRepo();
        var elsewhere = Directory.CreateDirectory(Path.Combine(repo.Outside, "stable here")).FullName;
        var saved = repo.SavedRoot(elsewhere);

        var result = repo.Build(before: saved);
        var oneOff = repo.Build($"-InstallDir '{Path.Combine(elsewhere, "test")}'", before: saved);
        var inTheBuiltInRoot = repo.Build($"-InstallDir '{Path.Combine(repo.Root, "test")}'", before: saved);

        result.ExitCode.Should().Be(0, result.Output);
        var folder = Path.Combine(elsewhere, "DiffusionNexus-0.11.0.2483");
        File.Exists(Path.Combine(folder, ExeName)).Should().BeTrue();
        new DirectoryInfo(Path.Combine(elsewhere, "DiffusionNexus")).LinkTarget.Should().Be(folder);
        new DirectoryInfo(Path.Combine(folder, "outputs")).LinkTarget.Should().Be(Path.Combine(elsewhere, "DiffusionNexus-data", "outputs"));
        repo.Calls.Should().Contain("shortcut " + Path.Combine(elsewhere, "DiffusionNexus"));
        Directory.GetFileSystemEntries(repo.Root).Should().BeEmpty();
        // The built-in root too: the versions built before the variable was set, and their data, are still in it.
        oneOff.ExitCode.Should().Be(1);
        oneOff.Output.Should().Contain($"must be outside the stable root ({elsewhere})");
        inTheBuiltInRoot.ExitCode.Should().Be(1);
        inTheBuiltInRoot.Output.Should().Contain($"must be outside the stable root ({repo.Root})");
    }

    [Fact]
    public void AfterTheStableRootWasChanged_TheBuildSaysWhereTheDataIs_AndLeavesItThere()
    {
        // The new root starts without the images and the mappings of the builds before. Nothing is copied, and
        // the advice it gives has to work: the next build shares the file that was put next to the app.
        using var repo = new FakeRepo();
        repo.Build(before: "$env:FAKE_COMMIT_COUNT = '100'").ExitCode.Should().Be(0);
        var oldMappings = Path.Combine(repo.CurrentLink, "mappings.xml");
        var oldImage = Path.Combine(repo.DataDir, "outputs", "canvas-0001.png");
        File.WriteAllText(oldMappings, "<mine />");
        File.WriteAllText(oldImage, "an image");
        var elsewhere = Directory.CreateDirectory(Path.Combine(repo.Outside, "stable here")).FullName;
        var saved = repo.SavedRoot(elsewhere);
        var newMappings = Path.Combine(elsewhere, "DiffusionNexus", "mappings.xml");

        var first = repo.Build(before: $"{saved}; $env:FAKE_COMMIT_COUNT = '101'");

        first.ExitCode.Should().Be(0, first.Output);
        first.Output.Should().Contain("still in " + oldMappings).And.Contain("copy that file to " + newMappings);
        first.Output.Should().Contain("stay in " + Path.Combine(repo.DataDir, "outputs"));
        File.ReadAllText(oldMappings).Should().Be("<mine />");
        File.Exists(oldImage).Should().BeTrue();
        File.Exists(newMappings).Should().BeFalse();

        File.Copy(oldMappings, newMappings);
        File.WriteAllText(Path.Combine(elsewhere, "DiffusionNexus", "outputs", "canvas-0002.png"), "an image");
        var second = repo.Build(before: $"{saved}; $env:FAKE_COMMIT_COUNT = '102'");

        second.ExitCode.Should().Be(0, second.Output);
        File.ReadAllText(Path.Combine(elsewhere, "DiffusionNexus-0.11.0.102", "mappings.xml")).Should().Be("<mine />");
        File.ReadAllText(Path.Combine(elsewhere, "DiffusionNexus-data", "mappings.xml")).Should().Be("<mine />");
        second.Output.Should().NotContain("earlier builds");
    }

    [Fact]
    public void ABuildInTheSameRootAsEver_SaysNothingAboutEarlierData()
    {
        using var repo = new FakeRepo();
        repo.Build(before: "$env:FAKE_COMMIT_COUNT = '100'").ExitCode.Should().Be(0);
        File.WriteAllText(Path.Combine(repo.DataDir, "mappings.xml"), "<deleted in the app since />");

        var result = repo.Build(before: $"$env:FAKE_COMMIT_COUNT = '101'; $env:FAKE_SHORTCUT_TARGET = '{Path.Combine(repo.CurrentLink, ExeName)}'");

        result.ExitCode.Should().Be(0, result.Output);
        result.Output.Should().NotContain("earlier builds");
    }

    [Fact]
    public void MappingsDeletedInTheEarlierRoot_AreNotOfferedAgain()
    {
        // The shared file there still has the old content: what the current version there has is what counts.
        using var repo = new FakeRepo();
        repo.Build(before: "$env:FAKE_COMMIT_COUNT = '100'").ExitCode.Should().Be(0);
        File.WriteAllText(Path.Combine(repo.DataDir, "mappings.xml"), "<deleted in the app since />");
        var ask = $"$left = Get-LeftBehindData '{repo.Root}' '{repo.Outside}' '{repo.Outside}'; \"[$($left.Mappings)]\"";

        var withItsVersion = repo.RunCommon(ask);
        FakeRepo.DeleteVersion(repo.VersionFolder("0.11.0.100"));
        var withoutAnyVersion = repo.RunCommon(ask);

        // The root the Start Menu opened until now is named also when this one has its own, but not for the same file.
        File.WriteAllText(Path.Combine(repo.Outside, "mappings.xml"), "<deleted in the app since />");
        var same = repo.RunCommon(ask.Replace("$left = Get-LeftBehindData", "$left = Get-LeftBehindData -Always"));
        File.WriteAllText(Path.Combine(repo.Outside, "mappings.xml"), "<others />");
        var others = repo.RunCommon(ask.Replace("$left = Get-LeftBehindData", "$left = Get-LeftBehindData -Always"));

        Lines(same.Output).Should().Equal("[]");
        Lines(others.Output).Should().Equal($"[{Path.Combine(repo.DataDir, "mappings.xml")}]");
        Lines(withItsVersion.Output).Should().Equal("[]");
        Lines(withoutAnyVersion.Output).Should().Equal($"[{Path.Combine(repo.DataDir, "mappings.xml")}]");
    }

    [Fact]
    public void AnAppStillRunningFromTheEarlierRoot_IsNamedAtTheEnd()
    {
        using var repo = new FakeRepo();
        repo.Build(before: "$env:FAKE_COMMIT_COUNT = '100'").ExitCode.Should().Be(0);
        var exe = Path.Combine(repo.CurrentLink, ExeName);
        var elsewhere = Directory.CreateDirectory(Path.Combine(repo.Outside, "stable here")).FullName;

        var result = repo.Build(before: $"{repo.SavedRoot(elsewhere)}; $env:FAKE_COMMIT_COUNT = '101'; $env:FAKE_RUNNING_FROM = '{exe}'");

        result.ExitCode.Should().Be(0, result.Output);
        Lines(result.Output).Count(line => line.Contains("is still running from " + exe)).Should().Be(1, result.Output);
    }

    [Fact]
    public void AStableRootInsideTheRepo_IsRefusedByItsOwnName()
    {
        using var repo = new FakeRepo();
        var inside = Path.Combine(repo.Repo, "stable");

        var result = repo.Build(before: repo.SavedRoot(inside));

        result.ExitCode.Should().Be(1);
        result.Output.Should().Contain("which is inside the repo").And.NotContain("-InstallDir");
        Directory.Exists(inside).Should().BeFalse();
    }

    [Fact]
    public void AStableRootWithACloneInTheLinksPlace_IsRefused()
    {
        // A root such as D:\Repos: the link could not be made, and CodeSwitchX's Yard would never see the build.
        using var repo = new FakeRepo();
        var file = Path.Combine(Directory.CreateDirectory(repo.CurrentLink).FullName, "DiffusionNexus.sln");
        File.WriteAllText(file, "x");

        var result = repo.Build();

        result.ExitCode.Should().Be(1);
        result.Output.Should().Contain($"{repo.CurrentLink} is a folder of its own there");
        repo.Calls.Should().NotContain(call => call.StartsWith("dotnet "));
        File.Exists(file).Should().BeTrue();
        Directory.GetFileSystemEntries(repo.Root).Should().Equal(repo.CurrentLink);
    }

    [Fact]
    public void AStableRootThatCannotHoldALink_StopsBeforeTheBuild()
    {
        // A network share or an exFAT drive: the build would run for minutes, publish and only then fail, every time.
        using var repo = new FakeRepo();

        var result = repo.Build(before: $"$env:FAKE_NO_JUNCTION_TO = '{repo.Root}'");

        result.ExitCode.Should().Be(1);
        result.Output.Should().Contain("no folder link can be made there");
        repo.Calls.Should().NotContain(call => call.StartsWith("dotnet "));
        Directory.GetFileSystemEntries(repo.Root).Should().BeEmpty();
    }

    [Fact]
    public void TheTrialLink_IsGoneAfterwards()
    {
        using var repo = new FakeRepo();

        repo.RunCommon($"Assert-InstallRootUsable '{repo.Root}'").ExitCode.Should().Be(0);

        Directory.GetFileSystemEntries(repo.Root).Should().BeEmpty();
    }

    [Theory]
    [InlineData("StableVersion", "which is not a full path")]
    [InlineData("<missing drive>:StableVersion", "which is not a full path")]
    [InlineData(@"<missing drive>:\StableVersion", "this PC cannot open")]
    public void AStableRootThatCannotBeUsed_StopsBeforeAnythingIsBuilt(string root, string message)
    {
        // Only a drive that is not there, and run from this test's own folder: with a check gone, the build must not
        // go to a real folder of this PC.
        using var repo = new FakeRepo();
        root = root.Replace("<missing drive>", MissingDrive()[..1]);

        var result = repo.Build(before: $"Set-Location -LiteralPath '{repo.Outside}'; {repo.SavedRoot(root)}");

        result.ExitCode.Should().Be(1);
        result.Output.Should().Contain(message).And.Contain("Settings > Yard");
        result.Output.Should().Contain($"'{Environment.GetEnvironmentVariable("SystemDrive")}\\StableVersion'", "an example on a drive that is there");
        repo.Calls.Should().NotContain(call => call.StartsWith("dotnet "));
    }

    [Theory]
    [InlineData("  ", @"E:\Default")]
    [InlineData(@" D:\Mine ", @"D:\Mine")]
    public void ABlankEnvironmentVariable_MeansTheDefaultRoot(string saved, string root)
    {
        using var repo = new FakeRepo();

        var result = repo.RunCommon($"Get-StableRoot '{repo.RootVariable}' 'E:\\Default'", before: repo.SavedRoot(saved));

        Lines(result.Output).Should().Equal(root);
    }

    [Fact]
    public void AOneOffBuildOntoADriveThatIsNotThere_SaysSo()
    {
        using var repo = new FakeRepo();
        var drive = MissingDrive();

        var result = repo.Build($"-InstallDir '{drive}Builds\\test'");

        result.ExitCode.Should().Be(1);
        result.Output.Should().Contain($"This PC cannot open {drive}").And.Contain(@"\Builds\DiffusionNexus-test""");
        repo.Calls.Should().NotContain(call => call.StartsWith("dotnet "));
    }

    [Fact]
    public void AOneOffBuild_WorksOnAPcWithoutTheDriveOfTheStableRoot()
    {
        // Join-Path fails on a drive that is not there, and the one-off ended with PowerShell's own error: it asks
        // for the stable version's mappings.
        using var repo = new FakeRepo();
        var folder = Path.Combine(repo.Outside, "DiffusionNexus-test");

        var result = repo.Build($"-InstallDir '{folder}'", before: repo.SavedRoot(MissingDrive() + "StableVersion"));

        result.ExitCode.Should().Be(0, result.Output);
        File.Exists(Path.Combine(folder, ExeName)).Should().BeTrue();
    }

    [Fact]
    public void UntrackedFiles_AreAskedForWhateverGitIsSetTo()
    {
        // status.showUntrackedFiles=no hides a new file that was never added, and the SDK builds it all the same.
        using var repo = new FakeRepo();

        repo.Build().ExitCode.Should().Be(0);
        repo.Build($"-InstallDir '{Path.Combine(repo.Outside, "DiffusionNexus-test")}'").ExitCode.Should().Be(0);

        repo.Calls.Where(call => call.StartsWith("git status")).Should().Equal(
            Enumerable.Repeat("git status --porcelain --untracked-files=normal", 2));
    }

    /// <summary>A drive letter this PC has nothing on.</summary>
    private static string MissingDrive() =>
        "QWYZXVUTSRPONMLKJ".First(letter => !Directory.Exists($@"{letter}:\")) + @":\";

    [Fact]
    public void ANewCommit_GetsANewFolder_AndTheOldOneStillSavesIntoTheSharedOutputs()
    {
        // The old folder stays for a rollback. Started from there by hand, Canvas saves next to its
        // exe - which has to stay the shared folder, or the rollback's images end up in a folder the
        // next clean-up deletes.
        using var repo = new FakeRepo();
        repo.Build(before: "$env:FAKE_COMMIT_COUNT = '100'").ExitCode.Should().Be(0);
        var old = repo.VersionFolder("0.11.0.100");

        var result = repo.Build(before: "$env:FAKE_COMMIT_COUNT = '101'");

        result.ExitCode.Should().Be(0, result.Output);
        repo.CurrentLinkTarget.Should().Be(repo.VersionFolder("0.11.0.101"));
        File.Exists(Path.Combine(old, ExeName)).Should().BeTrue();
        File.WriteAllText(Path.Combine(old, "outputs", "rollback-0001.png"), "an image");
        File.ReadAllText(Path.Combine(repo.DataDir, "outputs", "rollback-0001.png")).Should().Be("an image");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AnAppStartedThroughTheCurrentLink_IsToldItNowLoadsTheNewVersionsFiles(bool throughTheLink)
    {
        // The Start Menu starts the exe through E:\StableVersion\DiffusionNexus. Once that link points
        // at the new folder, every file the running app opens beside its exe later - LibVLC, the LGPL
        // assemblies, workflows - comes from the new version. "Still running the old version" is not
        // what it does, so the build has to say what it does.
        using var repo = new FakeRepo();
        repo.Build(before: "$env:FAKE_COMMIT_COUNT = '100'").ExitCode.Should().Be(0);
        var exe = Path.Combine(throughTheLink ? repo.CurrentLink : repo.VersionFolder("0.11.0.100"), ExeName);

        var result = repo.Build(before: $"$env:FAKE_COMMIT_COUNT = '101'; $env:FAKE_RUNNING_FROM = '{exe}'");

        result.ExitCode.Should().Be(0, result.Output);
        result.Output.Contains("was started through").Should().Be(throughTheLink, result.Output);
        result.Output.Contains("is still running from").Should().Be(!throughTheLink, result.Output);
    }

    [Fact]
    public void AFailedPublish_DoesNotClaimTheStableRootIsUntouched()
    {
        // The folder was claimed before the publish, so a publish that stops half-way leaves it behind.
        using var repo = new FakeRepo();

        var result = repo.Build(before: "$env:FAKE_PUBLISH_FAILS = '1'");

        result.ExitCode.Should().Be(1);
        result.Output.Should().NotContain("The stable root is as it was");
        result.Output.Should().Contain("the next run of this commit cleans it");
        repo.CurrentLinkTarget.Should().BeNull();
    }

    [Fact]
    public void TheMappingsOfTheCurrentVersion_AreSharedWithTheNextOne()
    {
        // mappings.xml is written next to the exe. The new version starts with what the current one
        // has, and from then on both are one file: a save in either is seen by the other.
        using var repo = new FakeRepo();
        repo.Build(before: "$env:FAKE_COMMIT_COUNT = '100'").ExitCode.Should().Be(0);
        var old = repo.VersionFolder("0.11.0.100");
        File.WriteAllText(Path.Combine(old, "mappings.xml"), "<saved by the old version />");

        var result = repo.Build(before: "$env:FAKE_COMMIT_COUNT = '101'");

        result.ExitCode.Should().Be(0, result.Output);
        var mappings = Path.Combine(repo.VersionFolder("0.11.0.101"), "mappings.xml");
        File.ReadAllText(mappings).Should().Be("<saved by the old version />");
        // The way CustomTagMapXmlService saves: a StreamWriter over the path, which truncates in place.
        using (var writer = new StreamWriter(mappings))
        {
            writer.Write("<saved by the new version />");
        }

        File.ReadAllText(Path.Combine(repo.DataDir, "mappings.xml")).Should().Be("<saved by the new version />");
    }

    [Fact]
    public void MappingsDeletedInTheCurrentVersion_StayDeleted()
    {
        // "Delete all mappings" deletes the file next to the exe, and so its link to the shared one.
        // The shared file still has the old content, which must not come back.
        using var repo = new FakeRepo();
        repo.Build(before: "$env:FAKE_COMMIT_COUNT = '100'").ExitCode.Should().Be(0);
        File.WriteAllText(Path.Combine(repo.VersionFolder("0.11.0.100"), "mappings.xml"), "<old />");
        repo.Build(before: "$env:FAKE_COMMIT_COUNT = '101'").ExitCode.Should().Be(0);
        File.Delete(Path.Combine(repo.VersionFolder("0.11.0.101"), "mappings.xml"));

        var result = repo.Build(before: "$env:FAKE_COMMIT_COUNT = '102'");

        result.ExitCode.Should().Be(0, result.Output);
        File.Exists(Path.Combine(repo.VersionFolder("0.11.0.102"), "mappings.xml")).Should().BeFalse();
    }

    [Fact]
    public void WithNoCurrentVersionToAsk_TheSharedMappingsAreStillCarriedOn()
    {
        // The current link is gone (a remake that failed twice) or its folder was deleted by hand.
        // "No current version" is not "the current version has no mappings": the shared file is all
        // there is, and dropping it would lose the mappings for every later version.
        using var repo = new FakeRepo();
        repo.Build(before: "$env:FAKE_COMMIT_COUNT = '100'").ExitCode.Should().Be(0);
        File.WriteAllText(Path.Combine(repo.VersionFolder("0.11.0.100"), "mappings.xml"), "<kept />");
        repo.Build(before: "$env:FAKE_COMMIT_COUNT = '101'").ExitCode.Should().Be(0);
        Directory.Delete(repo.CurrentLink);

        var result = repo.Build(before: "$env:FAKE_COMMIT_COUNT = '102'");

        result.ExitCode.Should().Be(0, result.Output);
        File.ReadAllText(Path.Combine(repo.VersionFolder("0.11.0.102"), "mappings.xml")).Should().Be("<kept />");
    }

    [Fact]
    public void AOneOffBuild_GetsACopyOfTheMappings_AndNeverWritesTheStableOnes()
    {
        // A one-off is unmerged code. Through a hard link, its saves - a changed format, a save bug -
        // would land in the file every stable version reads.
        using var repo = new FakeRepo();
        repo.Build(before: "$env:FAKE_COMMIT_COUNT = '100'").ExitCode.Should().Be(0);
        var stable = Path.Combine(repo.VersionFolder("0.11.0.100"), "mappings.xml");
        File.WriteAllText(stable, "<stable />");
        var folder = Path.Combine(repo.Outside, "DiffusionNexus-test");

        var result = repo.Build($"-InstallDir '{folder}'");

        result.ExitCode.Should().Be(0, result.Output);
        var oneOff = Path.Combine(folder, "mappings.xml");
        File.ReadAllText(oneOff).Should().Be("<stable />");
        File.WriteAllText(oneOff, "<one-off />");
        File.ReadAllText(stable).Should().Be("<stable />");
        File.Exists(Path.Combine(repo.DataDir, "mappings.xml")).Should().BeFalse();
    }

    [Fact]
    public void AnAppStartedThroughALinkThatDidNotMove_IsNotToldItLoadsTheNewFiles()
    {
        // A junction of the user's own to an old version - a rollback shortcut - still leads there.
        using var repo = new FakeRepo();
        repo.Build(before: "$env:FAKE_COMMIT_COUNT = '100'").ExitCode.Should().Be(0);
        var own = Path.Combine(repo.Outside, "rollback");
        Pwsh.Run($"New-Item -ItemType Junction -Path '{own}' -Target '{repo.VersionFolder("0.11.0.100")}' | Out-Null").ExitCode.Should().Be(0);

        var result = repo.Build(before: $"$env:FAKE_COMMIT_COUNT = '101'; $env:FAKE_RUNNING_FROM = '{Path.Combine(own, ExeName)}'");

        result.ExitCode.Should().Be(0, result.Output);
        result.Output.Should().NotContain("was started through").And.Contain("is still running from");
    }

    [Fact]
    public void ARealOutputsFolder_IsNeverMergedOrDeleted()
    {
        // It may hold images saved there before the link existed.
        using var temp = new TempFolder();
        var folder = Directory.CreateDirectory(Path.Combine(temp.Path, "DiffusionNexus-0.11.0.9")).FullName;
        var image = Path.Combine(Directory.CreateDirectory(Path.Combine(folder, "outputs")).FullName, "canvas-0001.png");
        File.WriteAllText(image, "an image");

        var result = Pwsh.RunCommon($"Set-OutputsLink '{folder}' '{Path.Combine(temp.Path, "DiffusionNexus-data")}'");

        result.ExitCode.Should().Be(1);
        result.Output.Should().Contain("is a real folder, not a link to your shared outputs");
        File.Exists(image).Should().BeTrue();
    }


    [Fact]
    public void AFolderThatNeverBecameCurrent_IsRebuiltByTheNextRun()
    {
        // Published, but the link could not be made: the folder was never used. Marked finished at
        // that point, every later run of this commit would refuse it for good.
        using var repo = new FakeRepo();
        var folder = repo.VersionFolder("0.11.0.2483");
        var failed = repo.Build(before: "$env:FAKE_LINK_FAILS = '1'");
        failed.Output.Should().Contain("the junction could not be made");
        FakeRepo.IsMarkedComplete(folder).Should().BeFalse();

        var result = repo.Build();

        result.ExitCode.Should().Be(0, result.Output);
        FakeRepo.IsMarkedComplete(folder).Should().BeTrue();
    }

    [Fact]
    public void ABuildSomebodyStartedByHandBeforeItWasCurrent_IsNotCleanedUnderThem()
    {
        // The folder is not finished, so the guard would let the next run clean it - and the clean
        // would delete what it can and stop at the locked exe.
        using var repo = new FakeRepo();
        var folder = repo.VersionFolder("0.11.0.2483");
        var exe = Path.Combine(folder, ExeName);
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, MarkerName), """{ "app": "DiffusionNexus", "version": "0.11.0.2483", "complete": false }""");
        File.WriteAllText(exe, "x");

        var result = repo.Build(before: $"$env:FAKE_RUNNING_FROM = '{exe}'");

        result.ExitCode.Should().Be(1);
        result.Output.Should().Contain($"DiffusionNexus is running from {folder}");
        File.Exists(exe).Should().BeTrue();
        repo.Calls.Should().NotContain(call => call.StartsWith("dotnet "));
    }

    [Fact]
    public void AStableBuildFromAFeatureBranch_StopsBeforeBuilding()
    {
        using var repo = new FakeRepo();

        var result = repo.Build(before: "$env:FAKE_BRANCH = 'feature/x'");

        result.ExitCode.Should().Be(1);
        result.Output.Should().Contain("not develop");
        repo.Calls.Should().NotContain(call => call.StartsWith("dotnet "));
        Directory.Exists(repo.VersionFolder("0.11.0.2483")).Should().BeFalse();
    }

    [Fact]
    public void AOneOffBuild_IsStampedAndLeavesTheStableRootAlone()
    {
        // AssemblyVersion and FileVersion follow $(Version) in Directory.Build.props and must be
        // numeric, so they keep the plain number while the shown version carries the stamp. With no
        // release tag yet, that number is the props floor.
        using var repo = new FakeRepo();
        var folder = Path.Combine(repo.Outside, "DiffusionNexus-test");

        var result = repo.Build($"-InstallDir '{folder}'", before: "$env:FAKE_BRANCH = 'feature/x'");

        result.ExitCode.Should().Be(0, result.Output);
        File.ReadAllText(Path.Combine(folder, MarkerName)).Should().Contain("\"version\": \"0.11.0.0-oneoff.gabc1234\"");
        FakeRepo.IsMarkedComplete(folder).Should().BeTrue();
        repo.Calls.Should().Contain(
            "dotnet publish DiffusionNexus.UI.csproj -p:Version=0.11.0.0-oneoff.gabc1234 -p:AssemblyVersion=0.11.0.0 -p:FileVersion=0.11.0.0");
        repo.Calls.Should().NotContain(call => call.StartsWith("shortcut"));
        repo.CurrentLinkTarget.Should().BeNull();
    }

    [Fact]
    public void AOneOffBuild_NeverLinksTheSharedOutputs()
    {
        // Started once, the app registers <its folder>\outputs in the shared settings. Through a link
        // into the stable images the Generation Gallery would list each of them twice, and unmerged
        // code would save into and clean up the stable images.
        using var repo = new FakeRepo();
        var folder = Path.Combine(repo.Outside, "DiffusionNexus-test");

        var result = repo.Build($"-InstallDir '{folder}'");

        result.ExitCode.Should().Be(0, result.Output);
        Directory.Exists(Path.Combine(folder, "outputs")).Should().BeFalse();
    }

    [Fact]
    public void AOneOffBuild_CarriesTheVersionTheNextReleaseGets()
    {
        // The props number is only a floor and falls behind with every release. A one-off stamped
        // from it would sit below every build that has shipped since.
        using var repo = new FakeRepo();
        var folder = Path.Combine(repo.Outside, "DiffusionNexus-test");

        var result = repo.Build(
            $"-InstallDir '{folder}'",
            before: "$env:FAKE_BRANCH = 'feature/x'; $env:FAKE_TAGS = 'v0.11.0'; $env:FAKE_LOG = 'feat: a tab'");

        result.ExitCode.Should().Be(0, result.Output);
        repo.Calls.Should().Contain(
            "dotnet publish DiffusionNexus.UI.csproj -p:Version=0.12.0.0-oneoff.gabc1234 -p:AssemblyVersion=0.12.0.0 -p:FileVersion=0.12.0.0");
    }

    [Fact]
    public void AOneOffBuildOfUncommittedChanges_SaysSoInItsVersion()
    {
        // Two one-offs of the same commit with different uncommitted edits are different code.
        using var repo = new FakeRepo();
        var folder = Path.Combine(repo.Outside, "DiffusionNexus-test");

        var result = repo.Build($"-InstallDir '{folder}'", before: "$env:FAKE_DIRTY = '1'");

        result.ExitCode.Should().Be(0, result.Output);
        File.ReadAllText(Path.Combine(folder, MarkerName)).Should().Contain("\"version\": \"0.11.0.0-oneoff.gabc1234.dirty\"");
    }

    [Fact]
    public void AOneOffFolderGivenWithATrailingBackslash_ReachesThePublishWithoutIt()
    {
        // Windows PowerShell 5.1 quotes a path with a space as "E:\My Builds\x\", and the backslash
        // then escapes the closing quote: dotnet reads the rest of the line as part of the path.
        using var repo = new FakeRepo();
        var folder = Path.Combine(repo.Outside, "My Builds", "DiffusionNexus-test");

        var result = repo.Build($"-InstallDir '{folder}\\'");

        result.ExitCode.Should().Be(0, result.Output);
        repo.Calls.Should().Contain("output " + folder);
    }

    [Fact]
    public void AOneOffBuild_ThroughAnAliasOfTheStableRoot_IsRefused()
    {
        // The folder does not exist yet, so there is no marker to read: only the real path can tell
        // that this one-off would land in the stable root, under a stable version's name.
        using var repo = new FakeRepo();
        var alias = Path.Combine(repo.Outside, "alias");

        var result = repo.Build(
            $"-InstallDir '{Path.Combine(alias, "DiffusionNexus-0.11.0.2483")}'",
            before: $"New-Item -ItemType Junction -Path '{alias}' -Target '{repo.Root}' | Out-Null");

        result.ExitCode.Should().Be(1);
        result.Output.Should().Contain("must be outside the stable root");
        Directory.Exists(repo.VersionFolder("0.11.0.2483")).Should().BeFalse();
    }

    [Fact]
    public void ABuildWhoseCleanStopsHalfWay_LeavesAFolderTheNextRunCanClean()
    {
        // build.ps1 itself has to delete the marker last, not only the helper it calls: one file in
        // the folder is held open, the clean stops there, and the next run must still own the folder.
        using var repo = new FakeRepo();
        var folder = Path.Combine(repo.Outside, "DiffusionNexus-test");
        repo.Build($"-InstallDir '{folder}'").ExitCode.Should().Be(0);
        var held = Path.Combine(folder, "zz-held.dll");
        File.WriteAllText(held, "x");

        PwshResult stopped;
        using (new FileStream(held, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            stopped = repo.Build($"-InstallDir '{folder}' -Clean");
        }

        stopped.ExitCode.Should().Be(1);
        stopped.Output.Should().Contain("Could not clean");
        File.Exists(Path.Combine(folder, MarkerName)).Should().BeTrue();
        File.Exists(Path.Combine(folder, ExeName)).Should().BeFalse();

        var result = repo.Build($"-InstallDir '{folder}' -Clean");

        result.ExitCode.Should().Be(0, result.Output);
        File.Exists(held).Should().BeFalse();
    }

    [Fact]
    public void AOneOffBuild_NeverCleansAStableFolder()
    {
        using var repo = new FakeRepo();
        var folder = Directory.CreateDirectory(Path.Combine(repo.Outside, "looks-like-a-test-folder")).FullName;
        File.WriteAllText(Path.Combine(folder, MarkerName), """{ "app": "DiffusionNexus", "version": "0.11.0.9", "complete": true }""");
        File.WriteAllText(Path.Combine(folder, ExeName), "x");

        var result = repo.Build($"-InstallDir '{folder}' -Clean");

        result.ExitCode.Should().Be(1);
        result.Output.Should().Contain("not a one-off DiffusionNexus build");
        File.Exists(Path.Combine(folder, ExeName)).Should().BeTrue();
    }
}

/// <summary>build.cmd in a real cmd, and the helper that tells it whether Explorer started it.</summary>
public sealed class BuildCmdTests : BuildScriptTestBase
{
    [Fact]
    public void AGoodBuild_DoesNotWaitForAKey_UnlessExplorerStartedIt()
    {
        // PowerShell, Git Bash, a VS Code task and a CI step all run a .cmd as cmd /c "<path>",
        // exactly as a double click does. Their window stays open, or nobody is there - and a caller
        // that leaves stdin open would wait for ever. This test process is such a caller. -? is a
        // quick success.
        var result = Cmd.Run($"/c \"\"{BuildCmd}\" -?\"");

        result.ExitCode.Should().Be(0, result.Output);
        result.Output.Should().NotContain(PauseLine);
    }

    [Fact]
    public void AFailedBuild_WaitsForAKey()
    {
        // An unknown switch stops PowerShell before build.ps1 runs a line.
        var result = Cmd.Run($"/c \"\"{BuildCmd}\" -NoSuchSwitch\"");

        result.ExitCode.Should().NotBe(0);
        result.Output.Should().Contain(PauseLine);
    }

    [Theory]
    [InlineData("always", "-?", true)]
    [InlineData("never", "-NoSuchSwitch", false)]
    [InlineData("never ", "-NoSuchSwitch", false)]
    [InlineData(" Always", "-?", true)]
    public void TheWait_CanBeForcedOrSwitchedOff(string setting, string arguments, bool waits)
    {
        // "always" is what a double click amounts to; "never" is for a caller that must not hang.
        // The space is what "set DIFFUSIONNEXUS_BUILD_PAUSE=never && build.cmd" stores at the end.
        var result = Cmd.Run($"/c \"\"{BuildCmd}\" {arguments}\"", ("DIFFUSIONNEXUS_BUILD_PAUSE", setting));

        result.Output.Contains(PauseLine).Should().Be(waits, result.Output);
    }

    [Fact]
    public void ASettingThatIsNeitherWord_IsIgnoredOutLoud()
    {
        var result = Cmd.Run($"/c \"\"{BuildCmd}\" -NoSuchSwitch\"", ("DIFFUSIONNEXUS_BUILD_PAUSE", "off"));

        result.Output.Should().Contain("neither never nor always").And.Contain(PauseLine);
    }

    [Theory]
    [InlineData("/c", true, 0)]
    [InlineData("/c", false, 1)]
    [InlineData("/k", true, 1)]
    public void StartedByExplorer_MeansACmdSlashC_WhoseParentIsExplorer(string cmdSwitch, bool parentIsTheStarter, int expected)
    {
        // A test cannot have Explorer as its parent, so the helper is told to look for this test
        // process instead. The chain is a double click's: helper, cmd /c "<file>", starter. cmd /k
        // is an open Command Prompt, which runs a typed .cmd inside itself: Explorer's child too,
        // but no double click.
        using var temp = new TempFolder();
        using var self = Process.GetCurrentProcess();
        var starter = parentIsTheStarter ? Path.GetFileName(self.MainModule!.FileName) : "somebody-else.exe";
        var wrapper = Path.Combine(temp.Path, "wrapper.cmd");
        File.WriteAllText(
            wrapper,
            $"@pwsh -NoProfile -ExecutionPolicy Bypass -File \"{Path.Combine(Pwsh.ScriptsFolder, "_started-by-explorer.ps1")}\" -StarterName \"{starter}\"\r\n" +
            "@echo result=%ERRORLEVEL%\r\n");

        var result = Cmd.Run($"{cmdSwitch} \"\"{wrapper}\"\"");

        result.Output.Should().Contain($"result={expected}");
    }
}

/// <summary>
/// Scripts\_common.ps1, build.ps1 and build.cmd: the stable build that publishes into E:\StableVersion
/// from develop. They are run in a real pwsh and a real cmd, because the rules worth pinning - which
/// version a build gets, which folder may be deleted, where the user's outputs live - are in
/// PowerShell, not in C#. Three test classes, so xunit runs the slow groups side by side.
/// </summary>
public abstract class BuildScriptTestBase
{
    protected const string PauseLine = "Press any key to continue";
    protected const string MarkerName = "diffusionnexus-install.json";
    protected const string ExeName = "DiffusionNexus.UI.exe";

    protected static Process StartStandIn(string exe) =>
        Process.Start(new ProcessStartInfo(exe, "-n 120 127.0.0.1")
        {
            RedirectStandardOutput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        })!;

    /// <summary>A stand-in for Invoke-Git with a develop that is clean and level with origin, unless told otherwise.</summary>
    protected static string FakeGit(string branch = "develop", string status = "", string leftRight = "0`t0", string shallow = "false") =>
        "function Invoke-Git { param([string[]]$Arguments, [switch]$Quiet) " +
        "$global:LASTEXITCODE = 0; " +
        "switch ($Arguments[0]) { " +
        $"'rev-parse' {{ if ($Arguments -contains '--is-shallow-repository') {{ '{shallow}' }} else {{ '{branch}' }} }} " +
        $"'status' {{ {status} }} " +
        $"'rev-list' {{ if ($Arguments -contains '--left-right') {{ \"{leftRight}\" }} else {{ '2483' }} }} }} }}";

    protected static string[] Lines(string output) =>
        output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    protected static string BuildCmd => Path.Combine(Pwsh.ScriptsFolder, "build.cmd");

    /// <summary>
    /// A throwaway copy of the scripts in a repo-shaped folder, with a stable root of its own. The
    /// copy of _common.ps1 ends with fakes for everything that reaches outside that folder: git, the
    /// SDK, the Start Menu shortcut and the list of running apps. build.ps1 is the real file.
    /// </summary>
    internal sealed class FakeRepo : IDisposable
    {
        public const string OriginalProps = "<Project>\r\n  <PropertyGroup>\r\n    <Version>0.11.0.1</Version>\r\n  </PropertyGroup>\r\n</Project>\r\n";

        private readonly TempFolder _temp = new();

        public FakeRepo()
        {
            Root = Directory.CreateDirectory(Path.Combine(_temp.Path, "stable")).FullName;
            Outside = Directory.CreateDirectory(Path.Combine(_temp.Path, "builds")).FullName;
            var scripts = Directory.CreateDirectory(Path.Combine(Repo, "Scripts")).FullName;
            foreach (var script in new[] { "build.ps1", "build.cmd", "_started-by-explorer.ps1" })
            {
                File.Copy(Path.Combine(Pwsh.ScriptsFolder, script), Path.Combine(scripts, script));
            }

            // The root is put in where the script names its default, so what the script makes of it runs too. The
            // variable gets a name of this test's own: on a PC that has the real one set, the build would go to the
            // real stable root.
            var common = Replaced(File.ReadAllText(Path.Combine(Pwsh.ScriptsFolder, "_common.ps1")), @"= 'E:\StableVersion'", $"= '{Root}'");
            common = Replaced(common, "= 'STABLE_VERSION_ROOT'", $"= '{RootVariable}'");
            // What is saved for the user is stood in for: a test must not write to this PC's own environment variables.
            common = Replaced(common, "[Environment]::GetEnvironmentVariable($Variable, 'User')", "[Environment]::GetEnvironmentVariable(\"saved_$Variable\")");
            File.WriteAllText(Path.Combine(scripts, "_common.ps1"), common + Fakes);
            var project = Directory.CreateDirectory(Path.Combine(Repo, "DiffusionNexus.UI")).FullName;
            File.WriteAllText(Path.Combine(project, "DiffusionNexus.UI.csproj"), "<Project />");
            File.WriteAllText(Path.Combine(Repo, "LICENSE"), "MIT");
            File.WriteAllText(Path.Combine(Repo, "THIRD-PARTY-NOTICES.txt"), "notices");
            File.WriteAllText(Props, OriginalProps);
        }

        /// <summary>The environment variable this repo's scripts read the stable root from.</summary>
        public string RootVariable { get; } = "DNX_TEST_ROOT_" + Guid.NewGuid().ToString("N");

        /// <summary>For a run's "before": the user has this stable root saved.</summary>
        public string SavedRoot(string folder) => $"$env:saved_{RootVariable} = '{folder}'";

        /// <summary>A default this test could not take out would be the real stable root: no build then.</summary>
        private static string Replaced(string text, string old, string replacement)
        {
            Regex.Count(text, Regex.Escape(old)).Should().Be(1, $"_common.ps1 has to say {old}");
            return text.Replace(old, replacement);
        }

        public string Repo => Path.Combine(_temp.Path, "repo");

        private string Log => Path.Combine(_temp.Path, "calls.log");

        private string Props => Path.Combine(Repo, "Directory.Build.props");

        /// <summary>The stable root: what E:\StableVersion is on the real machine.</summary>
        public string Root { get; }

        /// <summary>A folder outside both the repo and the stable root, for one-off builds.</summary>
        public string Outside { get; }

        public string DataDir => Path.Combine(Root, "DiffusionNexus-data");

        public string CurrentLink => Path.Combine(Root, "DiffusionNexus");

        public string? CurrentLinkTarget => new DirectoryInfo(CurrentLink).LinkTarget;

        public string[] Calls => File.Exists(Log) ? File.ReadAllLines(Log) : [];

        public void ForgetCalls() => File.Delete(Log);

        /// <summary>What the last Start Menu entry opens. A text file stands in for the .lnk.</summary>
        public string ShortcutTarget => File.ReadAllText(Entry).Trim();

        private string Entry => Path.Combine(_temp.Path, "entry.txt");

        public string PropsText => File.ReadAllText(Props);

        public string VersionFolder(string version) => Path.Combine(Root, $"DiffusionNexus-{version}");

        public static bool IsMarkedComplete(string folder) =>
            Regex.IsMatch(File.ReadAllText(Path.Combine(folder, MarkerName)), "\"complete\":\\s*true");

        /// <summary>Deletes a version folder as the Explorer does: the outputs link in it goes, never what it leads to.</summary>
        public static void DeleteVersion(string folder)
        {
            Directory.Delete(Path.Combine(folder, "outputs"));
            Directory.Delete(folder, recursive: true);
        }

        /// <summary>Runs <paramref name="command"/> after this repo's _common.ps1.</summary>
        public PwshResult RunCommon(string command, string before = "") =>
            Pwsh.Run($"{before}\n. '{Path.Combine(Repo, "Scripts", "_common.ps1")}'\n{Pwsh.OrFail(command)}");

        /// <summary>Runs a command line as it was printed, in PowerShell, in the repo.</summary>
        public PwshResult Paste(string command, string before = "") =>
            Pwsh.Run($"$env:DIFFUSIONNEXUS_BUILD_PAUSE = 'never'; {before}\nSet-Location -LiteralPath '{Repo}'\n{command}");

        /// <summary>Runs the real build.cmd of this repo in a real cmd.</summary>
        public PwshResult BuildThroughCmd(string arguments) =>
            Cmd.Run($"/c \"\"{Path.Combine(Repo, "Scripts", "build.cmd")}\" {arguments}\"", ("DIFFUSIONNEXUS_BUILD_PAUSE", "never"));

        /// <summary>
        /// Runs the real build.ps1 against this repo. <paramref name="before"/> sets the fakes' switches.
        /// </summary>
        public PwshResult Build(string arguments = "", string before = "", string shell = "pwsh") =>
            Pwsh.Run($"{before}\n{Pwsh.OrFail($"& '{Path.Combine(Repo, "Scripts", "build.ps1")}' {arguments}")}", shell);

        public void Dispose() => _temp.Dispose();

        private string Fakes => $$"""


            # --- test fakes: nothing below reaches outside the test's own folder ---
            if ($env:FAKE_EXAMPLE) { $script:OneOffExample = $env:FAKE_EXAMPLE }
            function Write-FakeCall { param([string]$Line) Add-Content -LiteralPath '{{Log}}' -Value $Line }
            function git {
                $global:LASTEXITCODE = 0
                $rest = @($args | Select-Object -Skip 2)
                Write-FakeCall "git $($rest -join ' ')"
                switch ($rest[0]) {
                    'status' { if ($env:FAKE_DIRTY) { ' M DiffusionNexus.UI/App.axaml.cs' } }
                    'rev-parse' {
                        if ($rest -contains '--short') { 'abc1234' }
                        elseif ($rest -contains '--is-shallow-repository') { 'false' }
                        elseif ($env:FAKE_BRANCH) { $env:FAKE_BRANCH }
                        else { 'develop' }
                    }
                    'rev-list' {
                        if ($rest -contains '--left-right') { "0`t0" }
                        elseif ($env:FAKE_COMMIT_COUNT) { $env:FAKE_COMMIT_COUNT }
                        else { '2483' }
                    }
                    'tag' { if ($env:FAKE_TAGS) { $env:FAKE_TAGS -split ',' } }
                    'log' { if ($env:FAKE_LOG) { $env:FAKE_LOG -split '\|' } }
                }
            }
            function dotnet {
                $global:LASTEXITCODE = 0
                Write-FakeCall "in $((Get-Location).ProviderPath)"
                if ($args[0] -eq '--version') { if ($env:FAKE_SDK_MISSING) { $global:LASTEXITCODE = 155; return '9.0.100 [C:\dotnet\sdk]' }; return '10.0.0-fake' }
                $versions = @($args | Where-Object { "$_" -like '-p:*Version=*' })
                Write-FakeCall ((@("dotnet", $args[0], (Split-Path -Leaf $args[1])) + $versions) -join ' ')
                if ($args[0] -eq 'test' -and $env:FAKE_TEST_WRITES) { Set-Content -LiteralPath $env:FAKE_TEST_WRITES 'the user''s' }
                if ($args[0] -ne 'publish') { return }
                $out = $args[[array]::IndexOf($args, '--output') + 1]
                Write-FakeCall "output $out"
                New-Item -ItemType File -Path (Join-Path $out $AppExeName) -Force | Out-Null
                if ($env:FAKE_PUBLISH_FAILS) { $global:LASTEXITCODE = 1 }
            }
            function Write-StartMenuShortcut {
                param([string]$InstallDir)
                if ($env:FAKE_SHORTCUT_FAILS) { throw 'the Start Menu is read-only' }
                Write-FakeCall "shortcut $InstallDir"
                Set-Content -LiteralPath '{{Entry}}' (Join-Path $InstallDir $AppExeName)
                return 'fake.lnk'
            }
            function Get-ShortcutTarget {
                if ($env:FAKE_SHORTCUT_TARGET) { return $env:FAKE_SHORTCUT_TARGET }
                if (Test-Path -LiteralPath '{{Entry}}') { return (Get-Content -LiteralPath '{{Entry}}' -Raw).Trim() }
                return ''
            }
            if ($env:FAKE_LINK_STAYS) {
                function Remove-DirectoryLink {
                    param([string]$Path)
                    if ((Split-Path -Leaf $Path) -eq $AppName) { throw 'the link is held' }
                    [System.IO.Directory]::Delete($Path, $false)
                }
            }
            if ($env:FAKE_NO_JUNCTION_TO) {
                function New-Item {
                    if ($args -contains 'Junction' -and $args -contains $env:FAKE_NO_JUNCTION_TO) { throw 'the junction is refused' }
                    Microsoft.PowerShell.Management\New-Item @args
                }
            }
            function Get-AppProcess {
                param([string]$InstallDir, [switch]$AnyVersion, [string]$InstallRoot)
                if (-not $env:FAKE_RUNNING_FROM) { return @() }
                # As the real lookup: through a link, the folder the link leads to right now.
                if ($AnyVersion -and -not (Test-PathUnder $env:FAKE_RUNNING_FROM $InstallRoot)) { return @() }
                if (-not $AnyVersion -and -not (Test-SamePath $env:FAKE_RUNNING_FROM (Join-Path (Resolve-FullPath $InstallDir) $AppExeName))) { return @() }
                return @([pscustomobject]@{ ProcessId = 4242; ExecutablePath = $env:FAKE_RUNNING_FROM })
            }
            if ($env:FAKE_LINK_FAILS) { function Set-CurrentLink { throw 'the junction could not be made' } }

            """;
    }

    internal static class Cmd
    {
        public static PwshResult Run(string arguments, params (string Name, string Value)[] environment) =>
            Shell.Run("cmd.exe", arguments, stdin: "", environment);
    }

    internal sealed record PwshResult(int ExitCode, string Output);

    internal static class Pwsh
    {
        public static string ScriptsFolder { get; } = RepoRoot.Combine("Scripts");

        /// <summary>Runs <paramref name="command"/> after dot-sourcing _common.ps1, as build.ps1 does.</summary>
        public static PwshResult RunCommon(string command, string shell = "pwsh") =>
            Run($". '{Path.Combine(ScriptsFolder, "_common.ps1")}'\n{OrFail(command)}", shell);

        /// <summary>
        /// Ends with exit code 99 when <paramref name="command"/>, a single line, ends with PowerShell's own error. Read
        /// from stdin, the next line would run and end with exit code 0.
        /// </summary>
        public static string OrFail(string command) => $"try {{ {command} }} catch {{ \"unhandled: $_\"; exit 99 }}";

        public static PwshResult Run(string script, string shell = "pwsh") =>
            Shell.Run(shell, "-NoProfile -NonInteractive -ExecutionPolicy Bypass -Command -", script + "\nexit $LASTEXITCODE\n");
    }

    internal static class Shell
    {
        private static readonly TimeSpan Timeout = TimeSpan.FromMinutes(2);

        public static PwshResult Run(string fileName, string arguments, string stdin, params (string Name, string Value)[] environment)
        {
            var start = new ProcessStartInfo(fileName, arguments)
            {
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            foreach (var (name, value) in environment)
            {
                start.Environment[name] = value;
            }

            using var process = Process.Start(start)!;
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            process.StandardInput.Write(stdin);
            process.StandardInput.Close();

            // A script that waits - a pause reading a console, a real git asking for a login - would
            // otherwise hang the whole test run with nothing to say which test it was.
            if (!process.WaitForExit(Timeout))
            {
                process.Kill(entireProcessTree: true);
                Task.WaitAll([stdout, stderr], TimeSpan.FromSeconds(10));
                var soFar = stdout.IsCompleted && stderr.IsCompleted ? stdout.Result + stderr.Result : "(not readable)";
                throw new TimeoutException($"{fileName} did not finish within {Timeout.TotalSeconds:0} s and was killed. Output so far:\n{soFar}");
            }

            return new PwshResult(process.ExitCode, stdout.Result + stderr.Result);
        }
    }

    internal sealed class TempFolder : IDisposable
    {
        public string Path { get; } = Directory.CreateDirectory(
            System.IO.Path.Combine(System.IO.Path.GetTempPath(), "DiffusionNexus.BuildScriptTests-" + Guid.NewGuid())).FullName;

        public void Dispose()
        {
            try
            {
                RemoveLinks(new DirectoryInfo(Path));
                Directory.Delete(Path, recursive: true);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // Best-effort cleanup: a lingering handle must not fail the suite.
            }
        }

        /// <summary>A recursive delete refuses a junction, so each one is taken out first - the link, never its target.</summary>
        private static void RemoveLinks(DirectoryInfo folder)
        {
            foreach (var child in folder.EnumerateDirectories())
            {
                if (child.Attributes.HasFlag(FileAttributes.ReparsePoint))
                {
                    child.Delete();
                }
                else
                {
                    RemoveLinks(child);
                }
            }
        }
    }
}
