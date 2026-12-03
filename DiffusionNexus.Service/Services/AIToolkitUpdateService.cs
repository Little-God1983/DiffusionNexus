using System.Collections.Concurrent;
using DiffusionNexus.Domain.Enums;
using DiffusionNexus.Domain.Services;
using Serilog;

namespace DiffusionNexus.Service.Services;

/// <summary>
/// Update service for AI-Toolkit installations: pull the repo, install what the
/// requirements.txt of the pulled version asks for, then check that the installed
/// packages fit together. The requirements alone decide the versions, so nothing is
/// upgraded beside them (issue #689). Prefers <c>uv</c> from the venv when available
/// and falls back to <c>pip</c> otherwise.
/// </summary>
public sealed class AIToolkitUpdateService : IInstallerUpdateService
{
    private static readonly ILogger Logger = Log.ForContext<AIToolkitUpdateService>();

    /// <summary>
    /// Uninstalled before the requirements are installed, which bring back those they need.
    /// <c>diffusers</c> is pinned to a git commit, and pip keeps the old commit while the version
    /// number stays the same. The others came with a newer transformers: updates up to issue #689
    /// upgraded it first and the requirements then took it back, without them. <c>kernels</c>
    /// keeps the older transformers from loading, <c>httpx2</c> and the packages it needs are unused.
    /// </summary>
    private const string PackagesToUninstall = "diffusers kernels httpx2 httpcore2 truststore";

    private readonly IProcessRunner _processRunner;

    // Collapses concurrent CheckForUpdatesAsync calls for the same path to a single
    // git fetch. UnifiedConsoleViewModel and InstallerManagerViewModel both fan out
    // update checks at startup against the same installations — without this they
    // race on ref updates and one fetch fails with "incorrect old value provided".
    private readonly ConcurrentDictionary<string, Lazy<Task<UpdateCheckResult>>> _inflight =
        new(StringComparer.OrdinalIgnoreCase);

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
        var isUpdateAvailable = behindCount > 0;

        var summary = isUpdateAvailable
            ? $"{behindCount} commit{(behindCount == 1 ? "" : "s")} behind origin/{branch}"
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
    public async Task<UpdateResult> UpdateAsync(
        string installationPath,
        IProgress<string>? progress = null,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(installationPath);

        var repoDir = ResolveRepoDir(installationPath);
        if (repoDir is null)
            return new UpdateResult(false, null, "No git repository found");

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
        var venvDir = Path.Combine(repoDir, "venv");
        if (!hasChanges && !Directory.Exists(venvDir))
        {
            progress?.Report("Already up to date.");
            return new UpdateResult(true, hash, "Already up to date");
        }

        if (!Directory.Exists(venvDir))
        {
            progress?.Report($"venv not found at {venvDir} — skipping package reinstall.");
            Logger.Warning("AI-Toolkit venv not found at {Path}", venvDir);
            return new UpdateResult(true, hash, "Update pulled, but venv missing — packages not reinstalled");
        }

        var pythonExe = ResolveVenvPythonExecutable(venvDir);
        if (pythonExe is null)
        {
            progress?.Report("venv Python not found — skipping package reinstall.");
            return new UpdateResult(true, hash, "Update pulled, but venv Python missing");
        }

        // Prefer the venv-local uv (matches update.bat); fall back to pip when uv is absent.
        var uvExe = ResolveVenvUvExecutable(venvDir);

        var requirementsPath = Path.Combine(repoDir, "requirements.txt");
        if (File.Exists(requirementsPath))
        {
            // 2a — uninstall what the requirements install would leave in the wrong version
            progress?.Report("Uninstalling diffusers and leftovers of earlier updates...");
            var uninstallSuccess = false;
            if (uvExe is not null)
            {
                var uvUninstall = await RunIsolatedAsync(uvExe, $"pip uninstall {PackagesToUninstall}", repoDir, progress, "uv", ct, venvDir);
                uninstallSuccess = uvUninstall.Success;
                if (!uninstallSuccess)
                    progress?.Report("uv pip uninstall failed, falling back to pip...");
            }
            if (!uninstallSuccess)
            {
                // -y suppresses the interactive confirmation prompt that pip uninstall asks for.
                await RunIsolatedAsync(pythonExe, $"-u -m pip uninstall {PackagesToUninstall} -y", repoDir, progress, "pip", ct, venvDir);
            }

            // 2b — requirements.txt
            progress?.Report("Installing requirements...");
            var reqResult = await RunUvOrPipAsync(
                uvExe, pythonExe, repoDir, venvDir, progress, ct,
                uvArgs: $"pip install -r \"{requirementsPath}\"",
                pipArgs: $"-u -m pip install --progress-bar off -r \"{requirementsPath}\"");
            if (!reqResult.Success)
                return new UpdateResult(false, hash, $"requirements install failed: {reqResult.Output}");
        }
        else
        {
            progress?.Report("No requirements.txt found, skipping.");
        }

        // 2c — do the packages fit together?
        progress?.Report("Checking that the packages fit together...");
        var checkResult = await RunUvOrPipAsync(
            uvExe, pythonExe, repoDir, venvDir, progress, ct,
            uvArgs: "pip check",
            pipArgs: "-u -m pip check");
        if (!checkResult.Success)
        {
            Logger.Warning("AI-Toolkit packages in {Dir} do not fit together: {Output}", venvDir, checkResult.AllOutput);
            return new UpdateResult(false, hash,
                "The AI-Toolkit code is up to date, but its Python packages do not fit together, so training may not start:"
                + Environment.NewLine + DescribeMisfits(checkResult.AllOutput));
        }

        progress?.Report($"Update complete. Version: {hash ?? "unknown"}");

        return new UpdateResult(true, hash,
            hasChanges ? "Update completed successfully" : "Already up to date, packages checked");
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
                || line.Contains(" has requirement ", StringComparison.Ordinal))
            .ToList();

        return misfits.Count > 0 ? string.Join(Environment.NewLine, misfits) : checkOutput;
    }

    private Task<CommandResult> RunUvOrPipAsync(
        string? uvExe, string pythonExe, string workingDir, string venvDir,
        IProgress<string>? progress, CancellationToken ct,
        string uvArgs, string pipArgs)
        => uvExe is not null
            ? RunIsolatedAsync(uvExe, uvArgs, workingDir, progress, "uv", ct, venvDir)
            : RunIsolatedAsync(pythonExe, pipArgs, workingDir, progress, "pip", ct, venvDir);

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

    private static string? ResolveVenvPythonExecutable(string venvDir)
    {
        var win = Path.Combine(venvDir, "Scripts", "python.exe");
        if (File.Exists(win)) return win;

        // TODO: Linux Implementation - venv/bin/python on Linux
        var lin = Path.Combine(venvDir, "bin", "python");
        return File.Exists(lin) ? lin : null;
    }

    private static string? ResolveVenvUvExecutable(string venvDir)
    {
        var win = Path.Combine(venvDir, "Scripts", "uv.exe");
        if (File.Exists(win)) return win;

        // TODO: Linux Implementation - venv/bin/uv on Linux
        var lin = Path.Combine(venvDir, "bin", "uv");
        return File.Exists(lin) ? lin : null;
    }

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
        "CONDA_PREFIX", "CONDA_DEFAULT_ENV", "PYENV_ROOT", "PYENV_VERSION"
    };

    private sealed record CommandResult(bool Success, string Output)
    {
        /// <summary>stdout and stderr: a warning on stderr hides stdout in <see cref="Output"/>.</summary>
        public string AllOutput { get; init; } = Output;
    }
}
