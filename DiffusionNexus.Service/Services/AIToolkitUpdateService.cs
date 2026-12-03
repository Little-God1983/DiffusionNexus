using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using DiffusionNexus.Domain.Enums;
using DiffusionNexus.Domain.Services;
using Serilog;

namespace DiffusionNexus.Service.Services;

/// <summary>
/// Update service for AI-Toolkit installations: pull the repo, install what the
/// requirements.txt of the pulled version asks for, then check that the installed
/// packages fit together. The requirements alone decide the versions, so nothing is
/// upgraded beside them (issue #689). Python headers that the installer left out are put in place. Prefers the toolkit's own <c>uv</c> when available
/// and falls back to <c>pip</c> otherwise. Until the requirements are installed, the packages
/// count as an available update, so an update that stopped halfway can be repeated.
/// </summary>
public sealed class AIToolkitUpdateService : IInstallerUpdateService
{
    private static readonly ILogger Logger = Log.ForContext<AIToolkitUpdateService>();

    /// <summary>
    /// Updates up to issue #689 upgraded transformers first. The requirements then took it back, but
    /// left this package in a version that keeps the older transformers from loading. Uninstalled
    /// before the requirements are installed, which bring it back if they need it. Other packages of
    /// the newer transformers do no harm, and a package the user added may need them.
    /// </summary>
    private const string LeftoverPackage = "kernels";

    /// <summary>The requirements ask for a git commit of it, not for a version.</summary>
    private const string GitPackage = "diffusers";

    /// <summary>Lies in the environment from before its packages are touched until the requirements are installed.</summary>
    internal const string PackagesPendingMarker = "diffusion-nexus-packages-pending.txt";

    private const string DistInfo = ".dist-info";

    private const string PythonHeader = "Python.h";

    private readonly IProcessRunner _processRunner;

    // Collapses concurrent CheckForUpdatesAsync calls for the same path to a single
    // git fetch. UnifiedConsoleViewModel and InstallerManagerViewModel both fan out
    // update checks at startup against the same installations — without this they
    // race on ref updates and one fetch fails with "incorrect old value provided".
    private readonly ConcurrentDictionary<string, Lazy<Task<UpdateCheckResult>>> _inflight =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The repositories that are being updated. One toolkit can be added by two folders.</summary>
    private readonly ConcurrentDictionary<string, bool> _updating = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Creates the service. <paramref name="processRunner"/> is optional and defaults to
    /// the real process launcher, so existing call sites (including DI activation via the
    /// public parameterless path) keep working; tests inject a fake to make git/pip/uv
    /// invocations observable.
    /// </summary>
    public AIToolkitUpdateService(IProcessRunner? processRunner = null)
    {
        _processRunner = processRunner ?? new DefaultProcessRunner();
    }

    /// <inheritdoc />
    public IReadOnlySet<InstallerType> SupportedTypes { get; } =
        new HashSet<InstallerType> { InstallerType.AIToolkit };

    /// <inheritdoc />
    public Task<UpdateCheckResult> CheckForUpdatesAsync(
        string installationPath,
        IProgress<string>? progress = null,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(installationPath);

        var key = Path.GetFullPath(installationPath);
        var lazy = _inflight.GetOrAdd(key, k => new Lazy<Task<UpdateCheckResult>>(
            () => RunAndRemoveAsync(k, progress, ct)));
        return lazy.Value;
    }

    private async Task<UpdateCheckResult> RunAndRemoveAsync(
        string installationPath,
        IProgress<string>? progress,
        CancellationToken ct)
    {
        try
        {
            return await CheckForUpdatesCoreAsync(installationPath, progress, ct);
        }
        finally
        {
            _inflight.TryRemove(installationPath, out _);
        }
    }

    private async Task<UpdateCheckResult> CheckForUpdatesCoreAsync(
        string installationPath,
        IProgress<string>? progress,
        CancellationToken ct)
    {
        var repoDir = ResolveRepoDir(installationPath);
        if (repoDir is null)
        {
            Logger.Warning("No git repository found at {Path} or its subfolders", installationPath);
            return new UpdateCheckResult(false, null, null, "No git repository found");
        }

        if (_updating.ContainsKey(FolderKey(repoDir)))
        {
            // Its unfinished packages are not an update, and a second fetch can make its pull fail.
            Logger.Information("AI-Toolkit in {Dir} is being updated, not checked", repoDir);
            return new UpdateCheckResult(false, null, null, "An update is running");
        }

        Logger.Information("Checking AI-Toolkit for updates in {Dir} (installation: {Path})", repoDir, installationPath);
        progress?.Report("Fetching latest changes...");

        var fetchResult = await RunGitAsync(repoDir, "fetch --all", progress, ct);
        if (!fetchResult.Success)
        {
            Logger.Warning("git fetch failed in {Dir}: {Output}", repoDir, fetchResult.Output);
            return new UpdateCheckResult(false, null, null, $"Fetch failed: {fetchResult.Output}");
        }

        var localHash = await RunGitAsync(repoDir, "rev-parse --short HEAD", progress: null, ct);
        var (branch, _) = await ResolveBranchAsync(repoDir, ct);

        var remoteHash = await RunGitAsync(repoDir, $"rev-parse --short origin/{branch}", progress: null, ct);
        if (!remoteHash.Success)
        {
            Logger.Warning("Remote branch origin/{Branch} not found in {Dir}", branch, repoDir);
            return new UpdateCheckResult(false,
                localHash.Success ? localHash.Output.Trim() : null,
                null,
                $"Remote branch origin/{branch} not found");
        }

        var behindResult = await RunGitAsync(repoDir, $"rev-list --count HEAD..origin/{branch}", progress: null, ct);
        var behindCount = behindResult.Success && int.TryParse(behindResult.Output.Trim(), out var n) ? n : 0;
        var packagesNeedUpdate = await Task.Run(() => PackagesNeedUpdate(repoDir), CancellationToken.None);   // the window checks, too
        var isUpdateAvailable = behindCount > 0 || packagesNeedUpdate;

        var summary = behindCount > 0
            ? $"{behindCount} commit{(behindCount == 1 ? "" : "s")} behind origin/{branch}"
            : packagesNeedUpdate
                ? "The Python packages need an update"
                : "Up to date";

        Logger.Information("AI-Toolkit update check for {Dir}: {Summary}", repoDir, summary);
        progress?.Report(summary);

        return new UpdateCheckResult(
            IsUpdateAvailable: isUpdateAvailable,
            CurrentHash: localHash.Success ? localHash.Output.Trim() : null,
            RemoteHash: remoteHash.Output.Trim(),
            Summary: summary);
    }

    /// <inheritdoc />
    public Task<UpdateResult> UpdateAsync(
        string installationPath,
        IProgress<string>? progress = null,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(installationPath);

        // The window calls this: copying headers and deleting package folders must not hold it. The token
        // is not given to Task.Run, because a cancelled update is a failed result and no exception.
        return Task.Run(() => UpdateCoreAsync(installationPath, progress, ct), CancellationToken.None);
    }

    private async Task<UpdateResult> UpdateCoreAsync(
        string installationPath,
        IProgress<string>? progress,
        CancellationToken ct)
    {
        var repoDir = ResolveRepoDir(installationPath);
        if (repoDir is null)
            return new UpdateResult(false, null, "No git repository found");

        _updating[FolderKey(repoDir)] = true;
        try
        {
            return await UpdateRepositoryAsync(repoDir, progress, ct);
        }
        finally
        {
            _updating.TryRemove(FolderKey(repoDir), out _);
        }
    }

    private static string FolderKey(string folder) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));

    private async Task<UpdateResult> UpdateRepositoryAsync(string repoDir, IProgress<string>? progress, CancellationToken ct)
    {
        // ── Step 1: Pull ──
        progress?.Report("Pulling latest changes from git...");
        Logger.Information("Updating AI-Toolkit at {Path}", repoDir);

        var preHash = await RunGitAsync(repoDir, "rev-parse --short HEAD", progress: null, ct);
        var pullResult = await PullDirectoryAsync(repoDir, progress, ct);
        if (!pullResult.Success)
            return new UpdateResult(false, null, $"Pull failed: {pullResult.Output}");

        var postHash = await RunGitAsync(repoDir, "rev-parse --short HEAD", progress: null, ct);
        var hash = postHash.Success ? postHash.Output.Trim() : null;

        var hasChanges = preHash.Success && postHash.Success &&
            !string.Equals(preHash.Output.Trim(), postHash.Output.Trim(), StringComparison.Ordinal);

        // ── Step 2: Bring the Python packages to what the pulled version asks for ──
        // Also without new commits: an earlier update may have left the packages broken or have
        // failed between the pull and the packages.
        var venvDir = ResolveVenvDir(repoDir);
        if (venvDir is null)
        {
            if (!hasChanges)
            {
                progress?.Report("Already up to date.");
                return new UpdateResult(true, hash, "Already up to date");
            }

            Logger.Warning("No Python environment in {Path}", repoDir);
            return PackagesNotUpdated(hash, $"no Python environment (.venv or venv) was found in {repoDir}") with
            {
                // Another update finds no new code and no environment, so it must not be offered.
                IsUpToDate = true
            };
        }

        // From here on the packages count as unfinished, also after a crash or a restart.
        var requirementsPath = Path.Combine(repoDir, "requirements.txt");
        var hasRequirements = File.Exists(requirementsPath);
        SetPackagesPending(venvDir, pending: hasRequirements);

        var tool = await ResolvePackageToolAsync(repoDir, venvDir, ct);
        if (tool is null && !hasRequirements)
        {
            progress?.Report("No requirements.txt found, the packages stay as they are.");
            return new UpdateResult(true, hash, hasChanges ? "Update completed successfully" : "Already up to date");
        }

        if (tool is null)
        {
            Logger.Warning("Neither uv nor pip for {Path}", venvDir);
            return PackagesNotUpdated(hash, $"{venvDir} has no pip, and uv was not found either");
        }

        // Before the requirements: a package that has to be built needs the headers too.
        var headersProblem = await AddMissingPythonHeadersAsync(repoDir, venvDir, progress, ct);

        if (hasRequirements)
        {
            // 2a — uninstall what the requirements install would leave in the wrong version.
            // uv swaps a changed git commit by itself; pip keeps the old commit of diffusers while
            // the version number stays the same.
            progress?.Report("Removing leftovers of earlier updates...");
            await RepairIncompletePackagesAsync(tool, repoDir, venvDir, progress, ct);
            RemoveIncompletePackages(venvDir, repoDir);
            // Nothing starts without it, so it does not go when the download would bring back the same one.
            string[] outdated = tool.IsUv || IsGitPackageTheOneAskedFor(repoDir, venvDir)
                ? [LeftoverPackage]
                : [GitPackage, LeftoverPackage];
            var uninstallResult = await RunPackageToolAsync(tool,
                $"uninstall {string.Join(' ', outdated)}{(tool.IsUv ? "" : " -y")}",
                repoDir, venvDir, progress, ct);
            if (!uninstallResult.Success)
                return PackagesNotUpdated(hash, $"old packages could not be removed: {uninstallResult.Output}");

            // 2b — requirements.txt
            progress?.Report("Installing requirements...");
            var reqResult = await RunPackageToolAsync(tool,
                $"install {(tool.IsUv ? "" : "--progress-bar off ")}-r \"{requirementsPath}\"",
                repoDir, venvDir, progress, ct);
            if (!reqResult.Success)
                return new UpdateResult(false, hash, $"requirements install failed: {reqResult.Output}{AsLine(headersProblem)}");
        }
        else
        {
            progress?.Report("No requirements.txt found, skipping.");
        }

        RemoveIncompletePackages(venvDir, installedFrom: null);
        // Without requirements nothing was repaired.
        var broken = hasRequirements ? FindIncompletePackages(venvDir).Where(package => !package.HasComplete).ToList() : [];

        // The packages are what the toolkit asks for. Pressing again would not change what the check
        // finds (such as a package the user added), so it must not keep the update available. It can
        // repair a package, such as when a running trainer held it or the internet was gone.
        SetPackagesPending(venvDir, pending: broken.Any(package => package.CanBeRepaired));

        // 2c — do the packages fit together? "check" does not see that the code of one is gone.
        progress?.Report("Checking that the packages fit together...");
        var checkResult = await RunPackageToolAsync(tool, "check", repoDir, venvDir, progress, ct);
        if (!checkResult.Success || broken.Count > 0)
        {
            var problems = new List<string>();
            if (broken.Count > 0)
            {
                var names = string.Join(", ", broken);
                Logger.Warning("AI-Toolkit packages in {Dir} are still half deleted: {Packages}", venvDir, names);
                problems.Add($"These Python packages are half deleted and could not be repaired: {names}. "
                    + "Close everything that uses the toolkit, then update it again.");
            }

            if (!checkResult.Success)
            {
                Logger.Warning("AI-Toolkit packages in {Dir} do not fit together: {Output}", venvDir, checkResult.AllOutput);
                problems.Add("Its Python packages do not fit together:" + Environment.NewLine + DescribeMisfits(checkResult.AllOutput));
            }

            return new UpdateResult(false, hash,
                "The AI-Toolkit code is up to date, but training may not start."
                + Environment.NewLine + string.Join(Environment.NewLine, problems) + AsLine(headersProblem))
            {
                IsUpToDate = !PackagesNeedUpdate(repoDir)
            };
        }

        progress?.Report($"Update complete. Version: {hash ?? "unknown"}");

        return new UpdateResult(true, hash,
            (hasChanges ? "Update completed successfully" : "Already up to date, packages in order") + AsLine(headersProblem));
    }

    private static string AsLine(string? problem) => problem is null ? "" : Environment.NewLine + problem;

    /// <summary>
    /// An environment that the installer made from its embedded Python looks for Python.h in its own
    /// folder, where nothing put it. Triton then compiles nothing, and training Moss Image with
    /// "8bit convrot" stops before the first step. Copies the headers of the Python the environment was
    /// made from. Does nothing when they are there, or when they would lie outside the environment, as
    /// for every normal one. Returns what went wrong with the copy, which must not fail the update.
    /// </summary>
    private async Task<string?> AddMissingPythonHeadersAsync(
        string repoDir, string venvDir, IProgress<string>? progress, CancellationToken ct)
    {
        // As JSON, so that a folder name with special letters survives the console's code page.
        var answer = await RunIsolatedAsync(VenvPython(venvDir),
            "-c \"import json,sysconfig;print(json.dumps(sysconfig.get_paths()['include']))\"",
            repoDir, progress: null, null, ct, venvDir);
        try
        {
            if (!answer.Success || JsonSerializer.Deserialize<string>(answer.Output) is not { } include)
                return null;

            var target = Path.GetFullPath(include);
            if (!target.StartsWith(Path.GetFullPath(venvDir) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                || File.Exists(Path.Combine(target, PythonHeader)))
                return null;

            var home = File.ReadLines(Path.Combine(venvDir, "pyvenv.cfg"))
                .Select(line => line.Split('=', 2, StringSplitOptions.TrimEntries))
                .FirstOrDefault(parts => parts is ["home", _])?[1];
            if (home is null || !File.Exists(Path.Combine(home, "include", PythonHeader)))
            {
                Logger.Information("No Python headers for {Dir} in {Home}", venvDir, home);
                return null;
            }

            progress?.Report("Adding the missing Python headers...");
            CopyHeaders(Path.Combine(home, "include"), target);
            Logger.Information("Copied the Python headers of {Home} to {Target}", home, target);
            return null;
        }
        catch (JsonException ex)
        {
            Logger.Warning(ex, "{Dir} does not say where it looks for the Python headers", venvDir);
            return null;
        }
        catch (Exception ex)
        {
            Logger.Warning(ex, "Could not copy the Python headers to {Dir}", venvDir);
            var problem = "The missing Python headers could not be added, so training Moss Image with \"8bit convrot\" may not start: "
                + ex.Message;
            progress?.Report(problem);
            return problem;
        }
    }

    /// <summary>Copies Python.h last: it stands for all of them, so a copy that stopped halfway is done again.</summary>
    private static void CopyHeaders(string source, string target)
    {
        var files = Directory.GetFiles(source, "*", SearchOption.AllDirectories)
            .Select(file => Path.GetRelativePath(source, file))
            .OrderBy(file => file.Equals(PythonHeader, StringComparison.OrdinalIgnoreCase));
        foreach (var file in files)
        {
            var copy = Path.Combine(target, file);
            Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
            File.Copy(Path.Combine(source, file), copy, overwrite: true);
        }
    }

    /// <summary>
    /// Picks the lines that name a misfit out of the output of <c>uv pip check</c> or
    /// <c>pip check</c>, which also holds counts and warnings. The whole output when there are none.
    /// </summary>
    private static string DescribeMisfits(string checkOutput)
    {
        var misfits = checkOutput
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(line => line.Contains(" requires ", StringComparison.Ordinal)
                || line.Contains(" has requirement ", StringComparison.Ordinal)
                || line.Contains(" is not supported on this platform", StringComparison.Ordinal)
                || line.Contains(" was built for a different platform", StringComparison.Ordinal)
                // uv: one package installed twice, then a line "- <path>" for each
                || line.Contains(" has multiple installed distributions", StringComparison.Ordinal)
                || line.StartsWith("- ", StringComparison.Ordinal))
            .ToList();

        return misfits.Count > 0 ? string.Join(Environment.NewLine, misfits) : checkOutput;
    }

    private static UpdateResult PackagesNotUpdated(string? hash, string reason)
        => new(false, hash, $"The AI-Toolkit code is up to date, but its Python packages were not updated: {reason}");

    private Task<CommandResult> RunPackageToolAsync(
        PackageTool tool, string pipArguments, string workingDir, string venvDir,
        IProgress<string>? progress, CancellationToken ct)
        => RunIsolatedAsync(
            tool.Exe, (tool.IsUv ? "pip " : "-u -m pip ") + pipArguments,
            workingDir, progress, tool.IsUv ? "uv" : "pip", ct, venvDir);

    /// <summary>
    /// The uv in the environment (put there by the installer) or in the toolkit's own <c>.uv</c>
    /// folder, else the pip of the environment, else the uv of the PC. Null when there is none.
    /// </summary>
    private async Task<PackageTool?> ResolvePackageToolAsync(string repoDir, string venvDir, CancellationToken ct)
    {
        foreach (var uv in new[] { Path.Combine(venvDir, "Scripts", "uv.exe"), Path.Combine(repoDir, ".uv", "uv.exe") })
        {
            if (File.Exists(uv))
                return new PackageTool(uv, IsUv: true);
        }

        var pythonExe = VenvPython(venvDir);
        if ((await RunIsolatedAsync(pythonExe, "-m pip --version", repoDir, progress: null, null, ct, venvDir)).Success)
            return new PackageTool(pythonExe, IsUv: false);

        // An environment made by uv may come without pip.
        return (await RunIsolatedAsync("uv", "--version", repoDir, progress: null, null, ct, venvDir)).Success
            ? new PackageTool("uv", IsUv: true)
            : null;
    }

    // ── Packages that still need an update ──

    /// <summary>
    /// True when an update did not finish the packages, or when an update from before issue #689
    /// left its leftover. Only looks at files, so every update check can afford it.
    /// </summary>
    private static bool PackagesNeedUpdate(string repoDir)
    {
        var venvDir = ResolveVenvDir(repoDir);
        if (venvDir is null)
            return false;

        // Without requirements an update would not touch the leftover, and the button would never go.
        return File.Exists(Path.Combine(venvDir, PackagesPendingMarker))
            || (File.Exists(Path.Combine(repoDir, "requirements.txt")) && HasLeftoverThatTransformersRulesOut(venvDir));
    }

    private static void SetPackagesPending(string venvDir, bool pending)
    {
        var marker = Path.Combine(venvDir, PackagesPendingMarker);
        try
        {
            if (pending)
                File.WriteAllText(marker, "Diffusion Nexus has not finished updating the packages of this environment.");
            else
                File.Delete(marker);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Logger.Warning(ex, "Could not {Action} {Marker}", pending ? "write" : "delete", marker);
        }
    }

    /// <summary>
    /// Removes package infos without a RECORD. A file that was held during an update leaves one behind;
    /// neither uv nor pip can uninstall it, uv takes it for installed when its version is the one asked
    /// for, and "check" reports the package as installed twice. Removed only beside a complete info of the
    /// same package, or, together with the package's folder, when the requirements in
    /// <paramref name="installedFrom"/> are installed right after and bring the package back (or it is the
    /// leftover, which nobody needs). What cannot be removed stays whole: the next step then says what is wrong.
    /// </summary>
    private static void RemoveIncompletePackages(string venvDir, string? installedFrom)
    {
        try
        {
            var broughtBack = installedFrom is null ? [] : PackagesThatAreBroughtBack(installedFrom);
            foreach (var package in FindIncompletePackages(venvDir))
            {
                if (package.HasComplete)
                {
                    // The folder belongs to the complete one.
                    foreach (var info in package.Infos)
                        TryRemove(venvDir, [info.FullName]);
                    continue;
                }

                if (!broughtBack.Contains(package.Name) || package.PyTorchIndex is not null)
                    continue;

                var code = Path.Combine(package.Infos[0].Parent!.FullName, package.Name);
                var folders = package.Infos.Select(info => info.FullName);
                TryRemove(venvDir, [.. Directory.Exists(code) ? folders.Prepend(code) : folders]);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Logger.Warning(ex, "Could not look for incomplete packages in {Dir}", venvDir);
        }
    }

    /// <summary>
    /// Installs every half deleted package again that the requirements do not bring back, such as a
    /// dependency of another package, in exactly its version and without its own dependencies (issue
    /// #691). Neither uv nor pip deletes anything before the download is there. It comes before the
    /// requirements: uv stops at an info without METADATA, and pip when they ask for another version.
    /// What is still broken after the requirements is in the result.
    /// </summary>
    private async Task RepairIncompletePackagesAsync(
        PackageTool tool, string repoDir, string venvDir, IProgress<string>? progress, CancellationToken ct)
    {
        var broughtBack = PackagesThatAreBroughtBack(repoDir);
        foreach (var package in FindIncompletePackages(venvDir))
        {
            if (package is not { HasComplete: false, CanBeRepaired: true }
                || (package.PyTorchIndex is null && broughtBack.Contains(package.Name)))
                continue;

            progress?.Report($"Repairing {package.Name} {package.Version}, left half deleted by an earlier update...");
            var result = await RunPackageToolAsync(tool,
                (tool.IsUv ? $"install --no-deps --reinstall-package {package.Name} " : "install --progress-bar off --no-deps --ignore-installed ")
                + (package.PyTorchIndex is { } index ? $"--index-url {index} " : "")
                + $"{package.Name}=={package.Version}",
                repoDir, venvDir, progress, ct);
            if (!result.Success)
            {
                Logger.Warning("Could not repair {Package} {Version}: {Output}", package.Name, package.Version, result.Output);
                MarkIncomplete(venvDir, package.Name);
            }
        }
    }

    /// <summary>
    /// Takes the RECORD out of the package's infos after a repair that failed. uv copies the info first,
    /// and can then stop at a file that is held. The RECORD would hide from this update and all later
    /// ones that code is missing.
    /// </summary>
    private static void MarkIncomplete(string venvDir, string package)
    {
        try
        {
            foreach (var info in FindPackageInfos(venvDir).Where(infos => infos.Key == package).SelectMany(infos => infos))
                File.Delete(Path.Combine(info.FullName, "RECORD"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Logger.Warning(ex, "Could not mark {Package} in {Dir} as incomplete", package, venvDir);
        }
    }

    /// <summary>The names of the packages that are installed right after, or that nobody needs.</summary>
    private static HashSet<string> PackagesThatAreBroughtBack(string repoDir)
        => [LeftoverPackage, GitPackage, .. ReadRequirementLines(repoDir)
            .Select(line => NormalizeName(Regex.Match(line, @"^\s*[A-Za-z0-9][A-Za-z0-9._-]*").Value.Trim()))];

    /// <summary>The packages with an info that has no RECORD.</summary>
    private static List<IncompletePackage> FindIncompletePackages(string venvDir)
    {
        var packages = new List<IncompletePackage>();
        try
        {
            foreach (var infos in FindPackageInfos(venvDir).OrderBy(infos => infos.Key, StringComparer.Ordinal))
            {
                // The newest first: the older ones are from updates before.
                var incomplete = infos.Where(info => !File.Exists(Path.Combine(info.FullName, "RECORD")))
                    .OrderByDescending(info => info.LastWriteTimeUtc)
                    .ToList();
                if (incomplete.Count > 0)
                {
                    packages.Add(new IncompletePackage(infos.Key, incomplete,
                        HasComplete: infos.Except(incomplete).Any(info => File.Exists(Path.Combine(info.FullName, "METADATA")))));
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Logger.Warning(ex, "Could not look for incomplete packages in {Dir}", venvDir);
        }

        return packages;
    }

    /// <summary>The infos of all packages, by the package's normalized name.</summary>
    private static IEnumerable<IGrouping<string, DirectoryInfo>> FindPackageInfos(string venvDir)
    {
        var sitePackages = new DirectoryInfo(Path.Combine(venvDir, "Lib", "site-packages"));
        return (sitePackages.Exists ? sitePackages.GetDirectories("*" + DistInfo) : [])
            .Where(info => DistInfoName.IsMatch(info.Name))
            .GroupBy(info => NormalizeName(DistInfoName.Match(info.Name).Groups["name"].Value));
    }

    /// <summary>
    /// The folder of a package info, such as <c>Huggingface.Hub-0.36.2.dist-info</c>. One that starts with
    /// "~" is what pip moved away, and pip and uv ignore that themselves.
    /// </summary>
    private static readonly Regex DistInfoName = new(
        @"^(?<name>[A-Za-z0-9][A-Za-z0-9._-]*)-(?<version>[A-Za-z0-9.!+_]+)\.dist-info$", RegexOptions.Compiled);

    /// <summary>The build in a version such as <c>2.8.0+cu128</c>, for which PyTorch has an index of its own.</summary>
    private static readonly Regex PyTorchBuild = new(@"\+(cu\d+|cpu|xpu|rocm[\d.]+)$", RegexOptions.Compiled);

    /// <summary>A package and its infos that have no RECORD, the newest first.</summary>
    private sealed record IncompletePackage(string Name, IReadOnlyList<DirectoryInfo> Infos, bool HasComplete)
    {
        public string Version { get; } = DistInfoName.Match(Infos[0].Name).Groups["version"].Value;

        /// <summary>
        /// Where a CUDA build comes from. PyPI would bring back one that does not use the graphics card,
        /// so it is only ever repaired from here, also when the requirements name the package.
        /// </summary>
        public string? PyTorchIndex => PyTorchBuild.Match(Version) is { Success: true } build
            ? "https://download.pytorch.org/whl/" + (Version.Contains(".dev") ? "nightly/" : "") + build.Groups[1].Value
            : null;

        /// <summary>With a direct_url.json it came from git or a file: PyPI may have another one of that version.</summary>
        public bool CanBeRepaired { get; } = !File.Exists(Path.Combine(Infos[0].FullName, "direct_url.json"));

        public override string ToString()
            => $"{Name} {Version}" + (CanBeRepaired ? "" : " (not from PyPI, install it again yourself)");
    }

    private static string NormalizeName(string package) => Regex.Replace(package, "[-_.]+", "_").ToLowerInvariant();

    /// <summary>What the requirements ask for, without comments. The toolkit's requirements.txt names a file beside it.</summary>
    private static IEnumerable<string> ReadRequirementLines(string repoDir)
        => Directory.EnumerateFiles(repoDir, "requirements*.txt")
            .SelectMany(File.ReadLines)
            .Where(line => !line.TrimStart().StartsWith('#'));

    /// <summary>
    /// Removes all of the folders or none. They are moved out of the packages first: that works as a
    /// whole or not at all, so a held file leaves nothing half deleted there. An info without its code
    /// would count as installed, and code without its info nobody would remove any more.
    /// </summary>
    private static void TryRemove(string venvDir, IReadOnlyList<string> folders)
    {
        var removed = Path.Combine(venvDir, $"diffusion-nexus-removed-{Guid.NewGuid():N}");
        var moved = new List<string>();
        try
        {
            Directory.CreateDirectory(removed);
            foreach (var folder in folders)
            {
                Directory.Move(folder, Path.Combine(removed, Path.GetFileName(folder)));
                moved.Add(folder);
            }

            Logger.Information("Removed {Folders}, left behind by an earlier update", folders);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Logger.Warning(ex, "Could not remove {Folders}", folders);

            // When this fails too, the caller logs it and the folder stays where it is now.
            foreach (var folder in moved)
                Directory.Move(Path.Combine(removed, Path.GetFileName(folder)), folder);
        }

        try
        {
            Directory.Delete(removed, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Logger.Warning(ex, "Could not delete {Folder}", removed);
        }
    }

    /// <summary>
    /// Whether the installed kernels is newer than the installed transformers allows. transformers
    /// names that bound in its METADATA, but only for an optional extra, so "pip check" passes over it.
    /// </summary>
    private static bool HasLeftoverThatTransformersRulesOut(string venvDir)
    {
        try
        {
            var leftover = FindPackageInfo(venvDir, LeftoverPackage);
            var transformers = FindPackageInfo(venvDir, "transformers");
            if (leftover is null || transformers is null)
                return false;

            var bound = File.ReadLines(Path.Combine(transformers.FullName, "METADATA"))
                .Select(line => LeftoverBound.Match(line))
                .FirstOrDefault(match => match.Success);
            if (bound is null)
                return false;

            var comparison = ParseVersion(leftover.Name[(LeftoverPackage.Length + 1)..])
                .CompareTo(ParseVersion(bound.Groups["version"].Value));
            return bound.Groups["orEqual"].Length > 0 ? comparison > 0 : comparison >= 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Logger.Debug(ex, "Could not read the packages of {Dir}", venvDir);
            return false;
        }
    }

    /// <summary>
    /// Whether the installed diffusers is the commit that the requirements name. False when that cannot
    /// be told, such as for a branch.
    /// </summary>
    private static bool IsGitPackageTheOneAskedFor(string repoDir, string venvDir)
    {
        try
        {
            if (FindPackageInfo(venvDir, GitPackage) is not { } info)
                return false;

            // uv and pip write down there what a package was installed from.
            var source = JsonNode.Parse(File.ReadAllText(Path.Combine(info.FullName, "direct_url.json")));
            var commit = (string?)source?["vcs_info"]?["commit_id"];
            return !string.IsNullOrEmpty(commit)
                && ReadRequirementLines(repoDir)
                    .Any(line => line.Contains(GitPackage, StringComparison.OrdinalIgnoreCase)
                        && line.Contains("@" + commit, StringComparison.OrdinalIgnoreCase));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        {
            Logger.Debug(ex, "Could not tell which {Package} is in {Dir}", GitPackage, venvDir);
            return false;
        }
    }

    /// <summary>The info of an installed package. A complete one counts before one that a held file left half deleted.</summary>
    private static DirectoryInfo? FindPackageInfo(string venvDir, string package)
    {
        var sitePackages = new DirectoryInfo(Path.Combine(venvDir, "Lib", "site-packages"));
        return !sitePackages.Exists
            ? null
            : sitePackages.EnumerateDirectories($"{package}-*{DistInfo}")
                .OrderByDescending(info => File.Exists(Path.Combine(info.FullName, "RECORD"))
                    && File.Exists(Path.Combine(info.FullName, "METADATA")))
                .FirstOrDefault();
    }

    /// <summary>The upper bound in a line such as <c>Requires-Dist: kernels&lt;0.13,&gt;=0.12.0; extra == "kernels"</c>.</summary>
    private static readonly Regex LeftoverBound = new(
        $@"^Requires-Dist: {LeftoverPackage}\b[^;]*?<(?<orEqual>=?)\s*(?<version>\d+(\.\d+)*)", RegexOptions.Compiled);

    /// <summary>The leading numbers of a version as major.minor.patch, so 0.9 equals 0.9.0.</summary>
    private static Version ParseVersion(string text)
    {
        var parts = Regex.Match(text, @"^\d+(\.\d+)*").Value.Split('.')
            .Select(part => int.TryParse(part, out var number) ? number : 0)
            .Concat([0, 0, 0])
            .ToArray();
        return new Version(parts[0], parts[1], parts[2]);
    }

    /// <summary>
    /// Resolves the AI-Toolkit git repo directory. The update.bat <c>cd</c>s into
    /// <c>./AI-Toolkit</c> first, so check that subfolder before the root.
    /// </summary>
    private static string? ResolveRepoDir(string installationPath)
    {
        foreach (var candidate in new[]
        {
            Path.Combine(installationPath, "AI-Toolkit"),
            Path.Combine(installationPath, "ai-toolkit"),
            installationPath
        })
        {
            if (Directory.Exists(Path.Combine(candidate, ".git")))
            {
                Logger.Debug("Found .git at {Path}", candidate);
                return candidate;
            }
        }

        try
        {
            foreach (var dir in Directory.EnumerateDirectories(installationPath))
            {
                if (Directory.Exists(Path.Combine(dir, ".git")))
                {
                    Logger.Debug("Found .git in subfolder: {Path}", dir);
                    return dir;
                }
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }

        Logger.Debug("No .git found at {Path} or any immediate subfolder", installationPath);
        return null;
    }

    /// <summary>
    /// The environment the toolkit itself uses: <c>.venv</c> (made by its run_windows.bat) before
    /// <c>venv</c>, whichever holds a Python first.
    /// </summary>
    public static string? ResolveVenvDir(string repoDir)
        => new[] { ".venv", "venv" }
            .Select(name => Path.Combine(repoDir, name))
            .FirstOrDefault(dir => File.Exists(VenvPython(dir)));

    private static string VenvPython(string venvDir) => Path.Combine(venvDir, "Scripts", "python.exe");

    /// <summary>
    /// Detects the current branch for a git directory. If in detached HEAD state,
    /// resolves the default remote branch (origin/HEAD → origin/main → origin/master).
    /// </summary>
    private async Task<(string Branch, bool IsDetached)> ResolveBranchAsync(
        string dir, CancellationToken ct)
    {
        var branchResult = await RunGitAsync(dir, "rev-parse --abbrev-ref HEAD", progress: null, ct);
        var attached = GitBranchParser.ParseAttachedBranch(branchResult.Success, branchResult.Output);

        if (attached is not null)
            return (attached, IsDetached: false);

        var symbolicRef = await RunGitAsync(dir, "symbolic-ref refs/remotes/origin/HEAD --short", progress: null, ct);
        var branch = GitBranchParser.ParseSymbolicRefBranch(symbolicRef.Success, symbolicRef.Output);

        if (branch is null)
        {
            foreach (var candidate in new[] { "main", "master" })
            {
                var check = await RunGitAsync(dir, $"rev-parse --verify origin/{candidate}", progress: null, ct);
                if (check.Success) { branch = candidate; break; }
            }
        }

        branch ??= "main";
        return (branch, IsDetached: true);
    }

    /// <summary>
    /// Pulls updates for a git directory, handling detached HEAD by checking out
    /// the resolved branch first.
    /// </summary>
    private async Task<CommandResult> PullDirectoryAsync(
        string dir, IProgress<string>? progress, CancellationToken ct)
    {
        var fetchResult = await RunGitAsync(dir, "fetch --all", progress, ct);
        if (!fetchResult.Success)
        {
            Logger.Warning("git fetch failed in {Dir}: {Output}", dir, fetchResult.Output);
            return fetchResult;
        }

        var (branch, isDetached) = await ResolveBranchAsync(dir, ct);

        if (isDetached)
        {
            Logger.Information("AI-Toolkit is in detached HEAD state, checking out branch {Branch}", branch);
            progress?.Report($"Detached HEAD detected, checking out {branch}...");

            var checkoutResult = await RunGitAsync(dir, $"checkout {branch}", progress, ct);
            if (!checkoutResult.Success)
            {
                Logger.Error("Checkout of {Branch} failed: {Output}", branch, checkoutResult.Output);
                return checkoutResult;
            }
        }

        var pullResult = await RunGitAsync(dir, $"pull --ff-only origin {branch}", progress, ct);
        if (!pullResult.Success)
            Logger.Error("AI-Toolkit pull failed: {Output}", pullResult.Output);

        return pullResult;
    }

    private Task<CommandResult> RunGitAsync(
        string workingDir, string arguments, IProgress<string>? progress, CancellationToken ct)
        => RunIsolatedAsync("git", arguments, workingDir, progress, "git", ct, venvDir: null);

    /// <summary>
    /// Runs an external process via the injected <see cref="IProcessRunner"/> with the
    /// AI-Toolkit isolation profile applied (see <see cref="BuildEnvironment"/>): ambient
    /// Python configuration is cleared so the venv-local interpreter / uv aren't
    /// redirected to a global install, and — when <paramref name="venvDir"/> is supplied —
    /// the venv is "activated" (VIRTUAL_ENV + PATH). Output is streamed live to
    /// <paramref name="progress"/> and the runner kills the whole process tree on
    /// cancellation. On cancellation the abort is reported and surfaced as a failed result
    /// (not rethrown), matching the pre-seam behaviour.
    /// </summary>
    private async Task<CommandResult> RunIsolatedAsync(
        string fileName,
        string arguments,
        string workingDir,
        IProgress<string>? progress,
        string? logPrefix,
        CancellationToken ct,
        string? venvDir)
    {
        var prefix = string.IsNullOrEmpty(logPrefix) ? string.Empty : $"[{logPrefix}] ";

        try
        {
            var result = await _processRunner.RunAsync(
                fileName, arguments, workingDir,
                BuildEnvironment(venvDir),
                line => progress?.Report(prefix + line),
                ct);

            var output = result.StandardOutput.TrimEnd();
            var error = result.StandardError.TrimEnd();

            Logger.Debug("{Exe} {Args} in {Dir} → exit {Code}, stdout: {Out}, stderr: {Err}",
                fileName, arguments, workingDir, result.ExitCode, output, error);

            return result.ExitCode == 0
                ? new CommandResult(true, output)
                : new CommandResult(false, string.IsNullOrEmpty(error) ? output : error)
                {
                    AllOutput = $"{output}{Environment.NewLine}{error}".Trim()
                };
        }
        catch (OperationCanceledException)
        {
            progress?.Report($"{prefix}Aborted by user.");
            return new CommandResult(false, "Cancelled by user");
        }
        catch (Exception ex)
        {
            Logger.Error(ex, "Failed to run {Exe} {Args} in {Dir}", fileName, arguments, workingDir);
            return new CommandResult(false, ex.Message);
        }
    }

    /// <summary>
    /// Builds the environment overrides for a process. Mirrors the SET-empty lines at the
    /// top of update.bat: clears ambient Python configuration (null value = remove the
    /// variable), forces unbuffered streaming, and — when <paramref name="venvDir"/> is
    /// supplied — activates the venv by setting <c>VIRTUAL_ENV</c> and prepending its
    /// <c>Scripts</c>/<c>bin</c> directory to <c>PATH</c> (required for <c>uv pip</c>, which
    /// otherwise refuses to install without a venv).
    /// </summary>
    private static IReadOnlyDictionary<string, string?> BuildEnvironment(string? venvDir)
    {
        var env = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);

        // Remove ambient Python config so the venv-local interpreter wins.
        foreach (var key in IsolatedEnvironmentKeys)
            env[key] = null;

        // Live streaming for pip / uv (otherwise output arrives in one blob at exit).
        env["PYTHONUNBUFFERED"] = "1";
        env["PYTHONIOENCODING"] = "utf-8";
        env["GIT_PROGRESS_DELAY"] = "0";
        env["GIT_LFS_SKIP_SMUDGE"] = "1";

        if (!string.IsNullOrEmpty(venvDir))
        {
            // Equivalent to "CALL venv\Scripts\activate.bat": set VIRTUAL_ENV so uv
            // targets this venv, and prepend the binary dir to PATH so any bare
            // "pip"/"python" lookups resolve there too.
            var binDir = OperatingSystem.IsWindows()
                ? Path.Combine(venvDir, "Scripts")
                : Path.Combine(venvDir, "bin");

            env["VIRTUAL_ENV"] = venvDir;

            // uv goes by UV_PYTHON and UV_SYSTEM_PYTHON before it looks at VIRTUAL_ENV. One of them
            // set on the PC would have it change the packages of that Python instead.
            env["UV_PYTHON"] = VenvPython(venvDir);

            // Not only removed: "user = true" in the pip.ini of the PC would count then, and pip refuses
            // to install anything into an environment with it.
            env["PIP_USER"] = "0";

            var existingPath = Environment.GetEnvironmentVariable("PATH");
            env["PATH"] = string.IsNullOrEmpty(existingPath)
                ? binDir
                : binDir + Path.PathSeparator + existingPath;
        }

        return env;
    }

    private static readonly string[] IsolatedEnvironmentKeys =
    {
        "PYTHONPATH", "PYTHONHOME", "PYTHON", "PYTHONSTARTUP", "PYTHONUSERBASE",
        "PIP_CONFIG_FILE", "PIP_REQUIRE_VIRTUALENV", "VIRTUAL_ENV",
        "CONDA_PREFIX", "CONDA_DEFAULT_ENV", "PYENV_ROOT", "PYENV_VERSION",
        // These send the packages to another Python or folder.
        "PIP_PYTHON", "PIP_TARGET", "PIP_PREFIX", "PIP_ROOT", "PIP_USER",
        "UV_PYTHON", "UV_SYSTEM_PYTHON", "UV_TARGET", "UV_PREFIX"
    };

    private sealed record PackageTool(string Exe, bool IsUv);

    private sealed record CommandResult(bool Success, string Output)
    {
        /// <summary>stdout and stderr: a warning on stderr hides stdout in <see cref="Output"/>.</summary>
        public string AllOutput { get; init; } = Output;
    }
}
