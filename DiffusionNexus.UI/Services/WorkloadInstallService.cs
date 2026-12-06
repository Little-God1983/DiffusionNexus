using System.Diagnostics;
using DiffusionNexus.Domain.Services.UnifiedLogging;
using DiffusionNexus.Installer.SDK.Models.Configuration;
using DiffusionNexus.Installer.SDK.Models.Entities;
using DiffusionNexus.Installer.SDK.Services;
using DiffusionNexus.Installer.SDK.Services.Installation.Utilities;
using DiffusionNexus.UI.Services.ConfigurationChecker;
using DiffusionNexus.UI.Services.ConfigurationChecker.Models;
using Serilog;

namespace DiffusionNexus.UI.Services;

/// <summary>
/// Installs missing custom nodes (shallow git clone + venv pip requirements) and
/// downloads missing models for a workload configuration, reusing SDK services
/// (<see cref="IGitService"/>, <see cref="FileDownloader"/>) to match the standalone
/// installer behaviour.
/// </summary>
public sealed class WorkloadInstallService : IWorkloadInstallService
{
    private static readonly ILogger Logger = Log.ForContext<WorkloadInstallService>();

    private readonly IGitService _gitService;
    private readonly HttpClient _httpClient;
    private readonly IUnifiedLogger? _unifiedLogger;

    /// <summary>
    /// Where the SDK downloader's own lines go in the log file (connections used, why a file fell back
    /// to one). The service's logger; tests set their own to read the lines.
    /// </summary>
    internal ILogger DownloadLogger { get; init; } = Logger;

    /// <summary>
    /// Known folder names for the embedded Python in ComfyUI portable installs.
    /// The portable package historically ships <c>python_embeded</c> (typo); newer
    /// builds may use <c>python_embedded</c>. We check both.
    /// </summary>
    private static readonly string[] PortablePythonFolders =
        ["python_embeded", "python_embedded", "python"];

    /// <param name="unifiedLogger">The Unified Console, for the downloader's milestones; optional.</param>
    public WorkloadInstallService(IGitService gitService, HttpClient httpClient, IUnifiedLogger? unifiedLogger = null)
    {
        ArgumentNullException.ThrowIfNull(gitService);
        ArgumentNullException.ThrowIfNull(httpClient);

        _gitService = gitService;
        _httpClient = httpClient;
        _unifiedLogger = unifiedLogger;
    }

    /// <inheritdoc />
    public async Task<string> InstallSelectedAsync(
        InstallationConfiguration configuration,
        string comfyUIRootPath,
        IReadOnlyList<CustomNodeCheckResult> selectedNodes,
        IReadOnlyList<ModelCheckResult> selectedModels,
        int selectedVramGb,
        IProgress<WorkloadInstallProgress>? progress = null,
        IProgress<DownloadProgress>? downloadProgress = null,
        Func<CancellationToken>? skipDownloadTokenProvider = null,
        string? modelsRootOverride = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentException.ThrowIfNullOrWhiteSpace(comfyUIRootPath);

        var installationType = ConfigurationCheckerService.DetectInstallationType(comfyUIRootPath);
        var repositoryPath = ConfigurationCheckerService.GetRepositoryPath(comfyUIRootPath, installationType);

        var nodesCloned = 0;
        var nodesFailed = 0;
        var modelsDownloaded = 0;
        var modelsFailed = 0;

        // ── Clone custom nodes + install pip requirements ──
        if (selectedNodes.Count > 0)
        {
            var customNodesPath = Path.Combine(repositoryPath, "custom_nodes");
            Directory.CreateDirectory(customNodesPath);

            // Build a lookup so we can check InstallRequirements per repo
            var repoLookup = (configuration.GitRepositories ?? [])
                .ToDictionary(r => r.Id);

            // Resolve the Python executable once for all nodes
            var pythonExe = ResolvePythonExecutable(comfyUIRootPath, repositoryPath, installationType);
            if (pythonExe is null)
            {
                Logger.Warning("Could not find Python executable for {Root} - pip requirements will not be installed", comfyUIRootPath);
                progress?.Report(new WorkloadInstallProgress
                {
                    ItemName = "Python",
                    Message = "Python not found - requirements will not be installed"
                });
            }
            else
            {
                Logger.Information("Using Python executable: {Python}", pythonExe);
            }

            foreach (var node in selectedNodes)
            {
                cancellationToken.ThrowIfCancellationRequested();

                progress?.Report(new WorkloadInstallProgress
                {
                    ItemId = node.Id,
                    ItemName = node.Name,
                    Message = $"Cloning {node.Name}..."
                });

                try
                {
                    var cloneOptions = new GitCloneOptions
                    {
                        RepositoryUrl = node.Url,
                        TargetDirectory = customNodesPath,
                        ShallowClone = true
                    };

                    var result = await _gitService.CloneRepositoryAsync(
                        cloneOptions, progress: null, cancellationToken);

                    if (!result.IsSuccess)
                    {
                        nodesFailed++;
                        Logger.Warning("Failed to clone {Name}: {Message}", node.Name, result.Message);
                        progress?.Report(new WorkloadInstallProgress
                        {
                            ItemId = node.Id,
                            ItemName = node.Name,
                            Message = $"Failed to clone {node.Name}: {result.Message}",
                            IsFailed = true
                        });
                        continue;
                    }

                    nodesCloned++;
                    Logger.Information("Cloned {Name} to {Path}", node.Name, result.RepositoryPath);

                    // Determine the cloned folder path
                    var clonedPath = result.RepositoryPath
                        ?? Path.Combine(customNodesPath, PathNormalizer.GetRepositoryName(node.Url));

                    // Install requirements.txt via the venv's pip if the configuration says so
                    var shouldInstallReqs = repoLookup.TryGetValue(node.Id, out var gitRepo)
                        && gitRepo.InstallRequirements;

                    if (shouldInstallReqs && pythonExe is not null)
                    {
                        // TODO: Pass gitRepo?.AdditionalPipPackages once SDK NuGet includes the property
                        await InstallRequirementsAsync(
                            pythonExe, clonedPath, node.Name,
                            additionalPipPackages: null,
                            progress, cancellationToken);
                    }

                    progress?.Report(new WorkloadInstallProgress
                    {
                        ItemId = node.Id,
                        ItemName = node.Name,
                        Message = $"Installed {node.Name}",
                        IsSuccess = true
                    });
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    nodesFailed++;
                    Logger.Error(ex, "Error installing {Name}", node.Name);
                    progress?.Report(new WorkloadInstallProgress
                    {
                        ItemId = node.Id,
                        ItemName = node.Name,
                        Message = $"Error installing {node.Name}: {ex.Message}",
                        IsFailed = true
                    });
                }
            }
        }

        // ── Download models ──
        if (selectedModels.Count > 0)
        {
            var downloader = new FileDownloader(_httpClient);
            var downloadLog = new DownloadLogForwarder(DownloadLogger, _unifiedLogger);

            // Build a lookup for the model entities from the configuration
            var modelLookup = (configuration.ModelDownloads ?? [])
                .ToDictionary(m => m.Id);

            // The Engine downloads into its own models folder; other installs into their yaml's first library.
            var extraBasePath = ResolveModelBaseFolder(repositoryPath, modelsRootOverride);

            foreach (var modelResult in selectedModels)
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (!modelLookup.TryGetValue(modelResult.Id, out var model))
                {
                    Logger.Warning("Model {Name} (ID {Id}) not found in configuration", modelResult.Name, modelResult.Id);
                    modelsFailed++;
                    continue;
                }

                progress?.Report(new WorkloadInstallProgress
                {
                    ItemId = model.Id,
                    ItemName = model.Name,
                    Message = $"Downloading {model.Name}..."
                });

                try
                {
                    var (ok, fail) = await DownloadModelAsync(
                        downloader, configuration, model, repositoryPath,
                        extraBasePath, selectedVramGb, progress,
                        downloadProgress, downloadLog, skipDownloadTokenProvider, cancellationToken);

                    modelsDownloaded += ok;
                    modelsFailed += fail;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    modelsFailed++;
                    Logger.Error(ex, "Error downloading {Name}", model.Name);
                    progress?.Report(new WorkloadInstallProgress
                    {
                        ItemId = model.Id,
                        ItemName = model.Name,
                        Message = $"Error downloading {model.Name}: {ex.Message}",
                        IsFailed = true
                    });
                }
            }
        }

        var summary = BuildSummary(nodesCloned, nodesFailed, modelsDownloaded, modelsFailed);
        Logger.Information("Workload install complete: {Summary}", summary);
        return summary;
    }

    /// <inheritdoc />
    public async Task<string> RepairPipDependenciesAsync(
        InstallationConfiguration configuration,
        string comfyUIRootPath,
        IProgress<WorkloadInstallProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentException.ThrowIfNullOrWhiteSpace(comfyUIRootPath);

        var installationType = ConfigurationCheckerService.DetectInstallationType(comfyUIRootPath);
        var repositoryPath = ConfigurationCheckerService.GetRepositoryPath(comfyUIRootPath, installationType);
        var customNodesPath = Path.Combine(repositoryPath, "custom_nodes");

        var pythonExe = ResolvePythonExecutable(comfyUIRootPath, repositoryPath, installationType);
        if (pythonExe is null)
        {
            const string msg = "Python executable not found — cannot repair pip dependencies.";
            Logger.Warning(msg);
            progress?.Report(new WorkloadInstallProgress { ItemName = "Python", Message = msg });
            return msg;
        }

        var gitRepositories = configuration.GitRepositories ?? [];
        if (gitRepositories.Count == 0)
        {
            return "No custom nodes configured for this workload.";
        }

        var repairedCount = 0;
        var skippedCount = 0;
        var failedCount = 0;
        var trioUpgradeNeeded = false;

        foreach (var repo in gitRepositories)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var repoFolderName = PathNormalizer.GetRepositoryName(repo.Url);
            var repoPath = Path.Combine(customNodesPath, repoFolderName);
            var requirementsPath = Path.Combine(repoPath, "requirements.txt");
            var nodeName = string.IsNullOrWhiteSpace(repo.Name) ? repoFolderName : repo.Name;

            if (!Directory.Exists(repoPath) || !File.Exists(requirementsPath))
            {
                skippedCount++;
                continue;
            }

            if (!trioUpgradeNeeded && RequirementsContainsTrioTrigger(requirementsPath))
            {
                trioUpgradeNeeded = true;
            }

            // TODO: Pass repo.AdditionalPipPackages once SDK NuGet includes the property
            var extras = ResolveSupplementaryPackages(
                requirementsPath, additionalPipPackages: null);

            if (extras.Count == 0)
            {
                skippedCount++;
                continue;
            }

            var packageList = string.Join(" ", extras);
            Logger.Information(
                "Repairing {Count} supplementary package(s) for {Name}: {Packages}",
                extras.Count, nodeName, packageList);

            progress?.Report(new WorkloadInstallProgress
            {
                ItemId = repo.Id,
                ItemName = nodeName,
                Message = $"Installing supplementary packages: {packageList}"
            });

            var (success, _) = await RunPipInstallAsync(
                pythonExe, repoPath,
                $"-m pip install {packageList}",
                nodeName, "supplementary packages",
                progress, cancellationToken);

            if (success)
            {
                repairedCount++;
                progress?.Report(new WorkloadInstallProgress
                {
                    ItemId = repo.Id,
                    ItemName = nodeName,
                    Message = $"Repaired {nodeName}",
                    IsSuccess = true
                });
            }
            else
            {
                failedCount++;
                progress?.Report(new WorkloadInstallProgress
                {
                    ItemId = repo.Id,
                    ItemName = nodeName,
                    Message = $"Failed to repair {nodeName}",
                    IsFailed = true
                });
            }
        }

        var trioPinned = false;
        if (trioUpgradeNeeded)
        {
            trioPinned = await EnforceTrioCompatibilityAsync(
                pythonExe, customNodesPath, progress, cancellationToken);
        }

        var parts = new List<string>();
        if (repairedCount > 0) parts.Add($"{repairedCount} node(s) repaired");
        if (skippedCount > 0) parts.Add($"{skippedCount} node(s) up-to-date");
        if (failedCount > 0) parts.Add($"{failedCount} node(s) failed");
        if (trioUpgradeNeeded)
        {
            parts.Add(trioPinned
                ? "kernels/transformers/huggingface_hub pinned to compatible versions"
                : "trio compatibility pin failed");
        }

        var result = parts.Count > 0 ? string.Join(", ", parts) : "Nothing to repair.";
        Logger.Information("Pip dependency repair complete: {Summary}", result);
        return result;
    }

    /// <summary>
    /// Runs <c>pip install</c> with the pinned specs in <see cref="TrioPinnedSpecs"/> to
    /// land the venv on a <c>kernels</c> / <c>transformers</c> / <c>huggingface_hub</c>
    /// combination that survives FP8 inference (Qwen3-VL and friends). pip will downgrade
    /// or upgrade as needed to satisfy the ranges. See <see cref="TrioPinnedSpecs"/> for
    /// the rationale behind each bound.
    /// </summary>
    private static async Task<bool> EnforceTrioCompatibilityAsync(
        string pythonExe,
        string workingDirectory,
        IProgress<WorkloadInstallProgress>? progress,
        CancellationToken cancellationToken)
    {
        var packageList = string.Join(" ", TrioPinnedSpecs);
        Logger.Information(
            "Pinning kernels/transformers/huggingface_hub to compatible versions: pip install {Packages}",
            packageList);

        progress?.Report(new WorkloadInstallProgress
        {
            ItemName = "Dependencies",
            Message = $"Pinning {packageList} to compatible versions..."
        });

        var (success, _) = await RunPipInstallAsync(
            pythonExe, workingDirectory,
            $"-m pip install {packageList}",
            "Dependencies", "trio compatibility pin",
            progress, cancellationToken);

        progress?.Report(new WorkloadInstallProgress
        {
            ItemName = "Dependencies",
            Message = success
                ? $"Pinned {packageList}."
                : $"Failed to pin {packageList}.",
            IsSuccess = success,
            IsFailed = !success
        });

        return success;
    }

    /// <summary>
    /// Returns true if the requirements file contains any package that triggers the
    /// trio upgrade (currently <c>transformers</c> or <c>kernels</c>).
    /// </summary>
    internal static bool RequirementsContainsTrioTrigger(string requirementsPath)
    {
        string[] lines;
        try
        {
            lines = File.ReadAllLines(requirementsPath);
        }
        catch (IOException)
        {
            return false;
        }

        foreach (var rawLine in lines)
        {
            var line = rawLine.Trim();
            if (line.Length == 0 || line[0] == '#')
                continue;

            var packageName = ExtractPackageName(line);
            if (packageName.Length == 0)
                continue;

            if (TrioTriggerPackages.Contains(packageName))
                return true;
        }

        return false;
    }

    #region Python / Requirements

    /// <summary>
    /// Finds the Python executable for the ComfyUI installation.
    /// <list type="bullet">
    ///   <item><b>Portable</b>: <c>{rootPath}/python_embeded/python.exe</c>
    ///     (or the corrected <c>python_embedded</c> folder).</item>
    ///   <item><b>Manual / venv</b>: <c>{repositoryPath}/venv/Scripts/python.exe</c>
    ///     (Windows) or <c>{repositoryPath}/venv/bin/python</c> (Linux).</item>
    /// </list>
    /// </summary>
    internal static string? ResolvePythonExecutable(
        string comfyUIRootPath,
        string repositoryPath,
        ComfyUIInstallationType installationType)
    {
        // Portable: embedded Python lives next to the ComfyUI/ subfolder
        if (installationType == ComfyUIInstallationType.Portable)
        {
            foreach (var folder in PortablePythonFolders)
            {
                var candidate = Path.Combine(comfyUIRootPath, folder, "python.exe");
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
        }

        // Manual / venv on Windows
        var venvScripts = Path.Combine(repositoryPath, "venv", "Scripts", "python.exe");
        if (File.Exists(venvScripts))
        {
            return venvScripts;
        }

        // TODO: Linux Implementation - use venv/bin/python on Linux
        var venvBin = Path.Combine(repositoryPath, "venv", "bin", "python");
        if (File.Exists(venvBin))
        {
            return venvBin;
        }

        return null;
    }

    /// <summary>
    /// Installs <c>requirements.txt</c> for a cloned custom node using the venv's Python,
    /// matching the SDK's <c>CloneAdditionalReposStepHandler.InstallRepositoryRequirementsAsync</c>.
    /// After the main install, resolves supplementary packages via
    /// <see cref="ResolveSupplementaryPackages"/> and installs those too.
    /// </summary>
    private static async Task InstallRequirementsAsync(
        string pythonExe,
        string repoPath,
        string nodeName,
        string? additionalPipPackages,
        IProgress<WorkloadInstallProgress>? progress,
        CancellationToken cancellationToken)
    {
        var requirementsPath = Path.Combine(repoPath, "requirements.txt");
        if (!File.Exists(requirementsPath))
        {
            Logger.Debug("No requirements.txt found for {Name}, skipping pip install", nodeName);
            return;
        }

        progress?.Report(new WorkloadInstallProgress
        {
            ItemName = nodeName,
            Message = $"Installing pip requirements for {nodeName}..."
        });

        Logger.Information("pip install -r requirements.txt for {Name} using {Python}", nodeName, pythonExe);

        // ── Step 1: Install the node's own requirements.txt ──
        var (mainSuccess, _) = await RunPipInstallAsync(
            pythonExe, repoPath,
            $"-m pip install -r \"{requirementsPath}\"",
            nodeName, "requirements",
            progress, cancellationToken);

        if (!mainSuccess)
            return;

        // ── Step 2: Install supplementary packages (known upstream gaps + per-repo overrides) ──
        var extras = ResolveSupplementaryPackages(requirementsPath, additionalPipPackages);
        if (extras.Count > 0)
        {
            var packageList = string.Join(" ", extras);
            Logger.Information(
                "Installing {Count} supplementary pip package(s) for {Name}: {Packages}",
                extras.Count, nodeName, packageList);

            progress?.Report(new WorkloadInstallProgress
            {
                ItemName = nodeName,
                Message = $"Installing supplementary packages for {nodeName}: {packageList}"
            });

            await RunPipInstallAsync(
                pythonExe, repoPath,
                $"-m pip install {packageList}",
                nodeName, "supplementary packages",
                progress, cancellationToken);
        }
    }

    /// <inheritdoc />
    public async Task<LlamaCppWheelOutcome> EnsureLlamaCppWheelAsync(
        string comfyUIRootPath,
        IReadOnlyList<LamaCppWheel> wheels,
        IProgress<WorkloadInstallProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(comfyUIRootPath);
        ArgumentNullException.ThrowIfNull(wheels);
        const string name = "llama-cpp-python";

        var installationType = ConfigurationCheckerService.DetectInstallationType(comfyUIRootPath);
        var repositoryPath = ConfigurationCheckerService.GetRepositoryPath(comfyUIRootPath, installationType);
        var pythonExe = ResolvePythonExecutable(comfyUIRootPath, repositoryPath, installationType);
        if (pythonExe is null)
        {
            Logger.Warning("Could not find Python executable for {Root} - llama-cpp-python will not be installed", comfyUIRootPath);
            progress?.Report(new WorkloadInstallProgress { ItemName = name, Message = "Python not found - llama-cpp-python was not installed", IsFailed = true });
            return LlamaCppWheelOutcome.NoMatchingWheel;
        }

        // A wheel for another CUDA loads but runs on the CPU, and one for another Python does not install,
        // so the venv itself says which one fits, whatever torch the workload declares.
        var venv = ParseVenvProbe(await RunPythonProbeAsync(pythonExe, VenvProbeCode, repositoryPath, cancellationToken));
        var (python, cuda) = (venv.Python, venv.Cuda);
        var wheel = python is null || cuda is null ? null : PickLlamaCppWheel(wheels, cuda, python);
        if (wheel is null)
        {
            Logger.Warning("No prebuilt llama-cpp-python wheel for Python {Python} / CUDA {Cuda} in {Root}", python, cuda, comfyUIRootPath);
            progress?.Report(new WorkloadInstallProgress
            {
                ItemName = name,
                Message = $"The catalog has no prebuilt llama-cpp-python wheel for Python {python ?? "unknown"} / CUDA {cuda ?? "none"}; " +
                          "pip may try to build it from source, which usually fails on Windows.",
                IsFailed = true
            });
            return LlamaCppWheelOutcome.NoMatchingWheel;
        }

        var wanted = WheelVersionFromUrl(wheel.Url);
        var arguments = PipInstallArguments(wheel, venv.LlamaCppVersion, venv.LlamaCppHash);
        if (arguments is null)
        {
            Logger.Information("llama-cpp-python {Version} is already installed in {Root}", wanted, comfyUIRootPath);
            progress?.Report(new WorkloadInstallProgress { ItemName = name, Message = $"llama-cpp-python {wanted} is already installed", IsSuccess = true });
            return LlamaCppWheelOutcome.Installed;
        }

        progress?.Report(new WorkloadInstallProgress
        {
            ItemName = name,
            Message = venv.LlamaCppVersion is null
                ? $"Installing llama-cpp-python {wanted ?? "(wheel)"} ({wheel.Name})..."
                : string.Equals(venv.LlamaCppVersion, wanted, StringComparison.OrdinalIgnoreCase)
                    ? $"Replacing another build of llama-cpp-python {wanted} with the catalog's ({wheel.Name})..."
                    : $"Replacing llama-cpp-python {venv.LlamaCppVersion} with {wanted ?? "(wheel)"} ({wheel.Name})..."
        });
        // Progress stays here: RunPipInstallAsync's own lines are phrased for a node pack's requirements.
        var (success, stderr) = await RunPipInstallAsync(
            pythonExe, repositoryPath, arguments, name,
            $"llama-cpp-python {wanted ?? ""}".TrimEnd(), progress: null, cancellationToken);
        if (success)
        {
            progress?.Report(new WorkloadInstallProgress { ItemName = name, Message = $"llama-cpp-python {wanted} installed ({wheel.Name})", IsSuccess = true });
            return LlamaCppWheelOutcome.Installed;
        }

        // pip's own reason (hash mismatch, unsupported wheel, network) belongs in the Unified Console, not only the log file.
        progress?.Report(new WorkloadInstallProgress { ItemName = name, Message = $"llama-cpp-python was not installed: {PipFailureReason(stderr)}", IsFailed = true });
        return LlamaCppWheelOutcome.Failed;
    }

    /// <summary>The GPU wheel built for exactly this CUDA and Python, or null: a wheel for another CUDA loads but runs on the CPU.</summary>
    internal static LamaCppWheel? PickLlamaCppWheel(IReadOnlyList<LamaCppWheel> wheels, string cudaVersion, string pythonVersion) =>
        wheels.FirstOrDefault(w => w.IsGPU
            && string.Equals(w.CudaVersion, cudaVersion, StringComparison.OrdinalIgnoreCase)
            && string.Equals(w.PythonVersion, pythonVersion, StringComparison.OrdinalIgnoreCase));

    private const string PythonMarker = "DN_PYTHON=";
    private const string CudaMarker = "DN_CUDA=";
    private const string HashMarker = "DN_HASH=";

    // One interpreter start for everything the wheel step needs. Each line prints before the next import,
    // so a venv without torch still reports its Python, and one without llama-cpp-python its CUDA. The
    // package metadata (not `import llama_cpp`, which loads the DLLs) carries the version with its local
    // tag and, in direct_url.json, the hash of the file pip installed.
    private const string VenvProbeCode =
        "import sys; print('" + PythonMarker + "%d.%d' % sys.version_info[:2]); " +
        "import torch; print('" + CudaMarker + "' + str(torch.version.cuda)); " +
        "import importlib.metadata as m, json; d = m.distribution('llama-cpp-python'); print('" + VersionMarker + "' + d.version); " +
        "print('" + HashMarker + "' + str(json.loads(d.read_text('direct_url.json') or '{}').get('archive_info', {}).get('hashes', {}).get('sha256')))";

    /// <summary>What the venv probe found; each part is null when its line did not come (import failed, nothing installed, no recorded file).</summary>
    internal sealed record VenvProbe(string? Python, string? Cuda, string? LlamaCppVersion, string? LlamaCppHash);

    /// <summary>The venv's Python (<c>3.12</c>), torch's CUDA (<c>13.0</c>, null for a CPU torch), and the installed llama-cpp-python's version and file hash.</summary>
    internal static VenvProbe ParseVenvProbe(string? stdout)
    {
        static string? NotNone(string? value) => string.Equals(value, "None", StringComparison.Ordinal) ? null : value;
        return new VenvProbe(ParseMarked(stdout, PythonMarker), NotNone(ParseMarked(stdout, CudaMarker)),
            ParseMarked(stdout, VersionMarker), NotNone(ParseMarked(stdout, HashMarker)));
    }

    /// <summary>
    /// The pip arguments that put the catalog's wheel in place, or null when it is there already. The
    /// catalog's hash against pip's recorded one tells builds of the same version apart (the cu128
    /// wheel is plain 0.3.20, like PyPI's CPU build); pip itself skips a wheel whose version equals the
    /// installed one, so another build of the same version is force-reinstalled without its
    /// dependencies, which that build already brought.
    /// </summary>
    internal static string? PipInstallArguments(LamaCppWheel wheel, string? installedVersion, string? installedHash)
    {
        var wanted = WheelVersionFromUrl(wheel.Url);
        var catalogHash = CatalogHash(wheel);
        var sameVersion = wanted is not null && string.Equals(installedVersion, wanted, StringComparison.OrdinalIgnoreCase);
        if (sameVersion && (catalogHash is null || string.Equals(installedHash, catalogHash, StringComparison.OrdinalIgnoreCase)))
            return null;
        var force = sameVersion ? "--force-reinstall --no-deps " : "";
        return $"-m pip install {force}\"{PipWheelRequirement(wheel)}\"";
    }

    private static string? CatalogHash(LamaCppWheel wheel)
    {
        var hash = wheel.Sha256?.Trim() ?? "";
        if (hash.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
            hash = hash["sha256:".Length..];
        return hash.Length == 0 ? null : hash.ToLowerInvariant();
    }

    /// <summary>pip's <c>ERROR:</c> line, else its last line: the reason a user can act on.</summary>
    internal static string PipFailureReason(string? stderr)
    {
        var lines = (stderr ?? "").Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
        var reason = lines.FirstOrDefault(l => l.StartsWith("ERROR:", StringComparison.Ordinal)) ?? lines.LastOrDefault();
        if (reason is null) return "see the log";
        return reason.Length > 300 ? reason[..300] + "…" : reason;
    }

    /// <summary>
    /// The wheel's URL with the catalog's hash as a <c>#sha256=</c> fragment, which pip verifies: the
    /// wheel comes from a third-party release and is loaded into the ComfyUI process. The catalog
    /// stores hashes as <c>sha256:&lt;hex&gt;</c>.
    /// </summary>
    internal static string PipWheelRequirement(LamaCppWheel wheel) =>
        CatalogHash(wheel) is { } hash ? $"{wheel.Url}#sha256={hash}" : wheel.Url;

    /// <summary>The version in a wheel file name: <c>llama_cpp_python-0.4.2+cu130-cp312-...whl</c> → <c>0.4.2+cu130</c>.</summary>
    internal static string? WheelVersionFromUrl(string wheelUrl)
    {
        if (string.IsNullOrWhiteSpace(wheelUrl)) return null;
        var file = wheelUrl.Split('/', '\\').LastOrDefault() ?? "";
        file = file.Split('?', '#')[0]; // a Hugging Face link ends in ?download=true
        if (!file.EndsWith(".whl", StringComparison.OrdinalIgnoreCase)) return null;
        var parts = file[..^4].Split('-');
        return parts.Length >= 2 && parts[1].Length > 0 ? parts[1] : null;
    }

    private const string VersionMarker = "DN_VERSION=";

    /// <summary>The value after <paramref name="marker"/> in a probe's output, ignoring whatever else the imports printed.</summary>
    private static string? ParseMarked(string? stdout, string marker)
    {
        if (string.IsNullOrEmpty(stdout)) return null;
        foreach (var line in stdout.Split('\n'))
        {
            var trimmed = line.Trim();
            if (trimmed.StartsWith(marker, StringComparison.Ordinal))
            {
                var value = trimmed[marker.Length..].Trim();
                return value.Length > 0 ? value : null;
            }
        }
        return null;
    }

    /// <summary>
    /// Runs a short Python snippet in the venv and returns its stdout, whatever the exit code (a probe
    /// prints what it learned before an import that may fail), or null when Python could not run.
    /// </summary>
    private static async Task<string?> RunPythonProbeAsync(string pythonExe, string code, string workingDirectory, CancellationToken ct)
    {
        // Modules may print start-up lines of their own (llama_cpp logs the DLLs it loads), so probes
        // mark their answers and only the marked lines are read.
        var run = await RunPythonAsync(pythonExe, $"-c \"{code}\"", workingDirectory, ct);
        if (run is null)
            Logger.Debug("Python probe could not run: {Code}", code);
        return run?.StdOut;
    }

    /// <summary>Runs the venv's Python to completion, reading both streams; null when the process could not start.</summary>
    private static async Task<(int ExitCode, string StdOut, string StdErr)?> RunPythonAsync(
        string pythonExe, string arguments, string workingDirectory, CancellationToken ct)
    {
        try
        {
            using var process = new Process();
            process.StartInfo = new ProcessStartInfo
            {
                FileName = pythonExe,
                Arguments = arguments,
                WorkingDirectory = workingDirectory,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            process.Start();

            // Read output asynchronously to avoid deadlock on large output
            var stdoutTask = process.StandardOutput.ReadToEndAsync(ct);
            var stderrTask = process.StandardError.ReadToEndAsync(ct);
            await process.WaitForExitAsync(ct);
            return (process.ExitCode, await stdoutTask, await stderrTask);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Logger.Error(ex, "Failed to run {Python} {Arguments}", pythonExe, arguments);
            return null;
        }
    }

    /// <summary>
    /// Runs a single pip install command and reports progress.
    /// </summary>
    /// <returns>A tuple of (success, stderr output).</returns>
    private static async Task<(bool Success, string StdErr)> RunPipInstallAsync(
        string pythonExe,
        string workingDirectory,
        string arguments,
        string nodeName,
        string description,
        IProgress<WorkloadInstallProgress>? progress,
        CancellationToken cancellationToken)
    {
        var run = await RunPythonAsync(pythonExe, arguments, workingDirectory, cancellationToken);
        if (run is null)
        {
            progress?.Report(new WorkloadInstallProgress
            {
                ItemName = nodeName,
                Message = $"Failed to install {description} for {nodeName}: Python could not be started"
            });
            return (false, "Python could not be started");
        }

        var (exitCode, _, stderrText) = run.Value;
        if (exitCode == 0)
        {
            Logger.Information("{Description} installed for {Name}", description, nodeName);
            progress?.Report(new WorkloadInstallProgress
            {
                ItemName = nodeName,
                Message = $"{description} installed for {nodeName}"
            });
            return (true, stderrText);
        }

        Logger.Warning(
            "pip install {Description} failed for {Name} (exit code {Code}):\n{StdErr}",
            description, nodeName, exitCode, stderrText);

        progress?.Report(new WorkloadInstallProgress
        {
            ItemName = nodeName,
            Message = $"pip install {description} failed for {nodeName} (exit code {exitCode})"
        });

        return (false, stderrText);
    }

    // TODO: Remove once SDK NuGet is updated to include SupplementaryPipPackageResolver.
    // These methods mirror SDK's SupplementaryPipPackageResolver and should be replaced
    // with direct calls to the SDK utility when the NuGet package is published.

    /// <summary>
    /// Known packages whose upstream <c>requirements.txt</c> omits required runtime deps.
    /// Mirrors the SDK's <c>SupplementaryPipPackageResolver.KnownSupplementaryPackages</c>.
    /// <para>
    /// The transformers/kernels/huggingface_hub triangle is repaired via a separate
    /// pinned-version install at the end of <see cref="RepairPipDependenciesAsync"/>
    /// when any installed node references <c>transformers</c> or <c>kernels</c>. See
    /// <see cref="TrioPinnedSpecs"/>.
    /// </para>
    /// </summary>
    internal static readonly Dictionary<string, string[]> SupplementaryPipPackages =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Pinned version ranges for the <c>kernels</c> / <c>transformers</c> /
    /// <c>huggingface_hub</c> triangle. A bare <c>pip install -U</c> sweep is unsafe
    /// because:
    /// <list type="bullet">
    ///   <item><c>kernels</c> 0.11.0 (PR #170, 2025-10-17) introduced a malformed
    ///     <c>user_agent</c> that emits a leading <c>"; "</c>; <c>huggingface_hub</c>
    ///     1.x's <c>_http_user_agent</c> still does not strip empty segments, so the
    ///     resulting <c>"kernels/X; hf_hub/Y; python/Z; "</c> is rejected by
    ///     <c>h11</c>/<c>httpx</c> as <c>LocalProtocolError: Illegal header value</c>
    ///     during FP8 inference (Qwen3-VL etc.).</item>
    ///   <item><c>kernels</c> 0.10.4 is the last release that calls <c>HfApi()</c>
    ///     bare, never exercising the trailing-<c>"; "</c> path.</item>
    ///   <item><c>transformers</c> v5.0–v5.3 pin <c>kernels&gt;=0.10.2,&lt;0.11</c>
    ///     (matching the pre-bug ceiling) and already include Qwen3-VL.
    ///     v5.4+ moved to <c>kernels&gt;=0.12,&lt;0.13</c>, which is back inside the
    ///     bug window.</item>
    ///   <item><c>huggingface_hub</c> 1.5.x–1.12.x satisfies transformers 5.3's
    ///     <c>&gt;=1.3.0</c> floor while staying below 1.13/1.14 versions called out
    ///     as having additional issues.</item>
    /// </list>
    /// Specs are passed verbatim to pip so it can downgrade or upgrade as needed to
    /// land in this window. They must be safe to pass as separate command-line
    /// arguments (no spaces).
    /// </summary>
    internal static readonly string[] TrioPinnedSpecs =
    [
        "kernels<0.11",
        "transformers>=5.0,<5.4",
        "huggingface_hub>=1.5.0,<1.13",
    ];

    /// <summary>
    /// Package names (normalised) that, when present in a node's requirements, trigger
    /// the trio upgrade after the per-node repair loop.
    /// </summary>
    private static readonly HashSet<string> TrioTriggerPackages =
        new(StringComparer.OrdinalIgnoreCase) { "transformers", "kernels" };

    /// <summary>
    /// Scans a <c>requirements.txt</c> file and returns any supplementary packages that
    /// should be installed alongside the declared dependencies, merged with any
    /// per-repository additional packages from the configuration.
    /// </summary>
    internal static List<string> ResolveSupplementaryPackages(
        string requirementsPath, string? additionalPipPackages = null)
    {
        var extras = new List<string>();

        string[] lines;
        try
        {
            lines = File.ReadAllLines(requirementsPath);
        }
        catch (IOException)
        {
            return extras;
        }

        foreach (var rawLine in lines)
        {
            var line = rawLine.Trim();
            if (line.Length == 0 || line[0] == '#')
                continue;

            var packageName = ExtractPackageName(line);
            if (packageName.Length == 0)
                continue;

            if (SupplementaryPipPackages.TryGetValue(packageName, out var supplementary))
            {
                foreach (var pkg in supplementary)
                {
                    if (!extras.Contains(pkg, StringComparer.OrdinalIgnoreCase))
                        extras.Add(pkg);
                }
            }
        }

        // Merge per-repository overrides
        if (!string.IsNullOrWhiteSpace(additionalPipPackages))
        {
            var configured = additionalPipPackages
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

            foreach (var pkg in configured)
            {
                if (!extras.Contains(pkg, StringComparer.OrdinalIgnoreCase))
                    extras.Add(pkg);
            }
        }

        return extras;
    }

    /// <summary>
    /// Extracts the pip package name from a requirements.txt line, stripping version
    /// specifiers, extras markers, and environment markers.
    /// </summary>
    internal static string ExtractPackageName(string requirementLine)
    {
        var commentIdx = requirementLine.IndexOf('#');
        var line = commentIdx >= 0 ? requirementLine[..commentIdx].Trim() : requirementLine.Trim();

        if (line.StartsWith('-'))
            return string.Empty;

        var markerIdx = line.IndexOf(';');
        if (markerIdx >= 0)
            line = line[..markerIdx].Trim();

        var bracketIdx = line.IndexOf('[');
        if (bracketIdx >= 0)
            line = line[..bracketIdx].Trim();

        var specifierChars = new[] { '>', '<', '=', '~', '!' };
        var specIdx = line.IndexOfAny(specifierChars);
        if (specIdx >= 0)
            line = line[..specIdx].Trim();

        return line.Replace('_', '-').ToLowerInvariant();
    }

    #endregion

    #region Model Download

    /// <summary>
    /// Downloads a single model using the same logic as the SDK's ModelDownloadStepHandler:
    /// resolves destination via <see cref="ModelDestinationResolver"/>, selects best VRAM
    /// links via <see cref="VramProfileHelper"/>. Returns one count for the model, however many
    /// files it has (<see cref="TallyModel"/>).
    /// </summary>
    private static async Task<(int Success, int Fail)> DownloadModelAsync(
        FileDownloader downloader,
        InstallationConfiguration configuration,
        ModelDownload model,
        string repositoryPath,
        string? modelBaseFolder,
        int selectedVramGb,
        IProgress<WorkloadInstallProgress>? progress,
        IProgress<DownloadProgress>? downloadProgress,
        IProgress<InstallLogEntry> downloadLog,
        Func<CancellationToken>? skipDownloadTokenProvider,
        CancellationToken cancellationToken)
    {
        var enabledLinks = model.DownloadLinks?.Where(l => l.Enabled).ToList() ?? [];
        var skipToken = skipDownloadTokenProvider?.Invoke() ?? CancellationToken.None;

        if (enabledLinks.Count == 0)
        {
            // Fall back to the model's direct URL
            if (string.IsNullOrWhiteSpace(model.Url))
            {
                progress?.Report(new WorkloadInstallProgress
                {
                    ItemId = model.Id,
                    ItemName = model.Name,
                    Message = $"No download URL for {model.Name}",
                    IsFailed = true
                });
                return (0, 1);
            }

            // Check VRAM profile fit
            if (selectedVramGb > 0 && !VramProfileHelper.VramProfileFitsSelection(model.VramProfile, selectedVramGb))
            {
                progress?.Report(new WorkloadInstallProgress
                {
                    ItemId = model.Id,
                    ItemName = model.Name,
                    Message = $"Skipped {model.Name} (VRAM profile mismatch)"
                });
                return (0, 0);
            }

            var destination = ModelDestinationResolver.Resolve(
                configuration, model, repositoryPath, modelBaseFolder);

            // On the pool: the SDK's read and write loops (up to eight since 2.5.0) would otherwise
            // continue on the caller's thread, which is the window's.
            var result = await Task.Run(() => downloader.DownloadSingleFileAsync(
                model.Url, destination, model.Name,
                verboseLogging: false, logProgress: downloadLog, downloadProgress: downloadProgress,
                cancellationToken, skipToken), cancellationToken);

            if (result.Succeeded)
            {
                TryRenameToConfiguredName(model.Url, destination, model.Name);
            }

            ReportDownloadResult(progress, model.Id, model.Name, result);
            return TallyDownload(result);
        }

        // Select best links via VRAM profile helper
        var linksToDownload = VramProfileHelper.SelectBestMatchingLinks(
            enabledLinks, selectedVramGb, logProgress: null, model.Name);

        if (linksToDownload.Count == 0)
        {
            progress?.Report(new WorkloadInstallProgress
            {
                ItemId = model.Id,
                ItemName = model.Name,
                Message = $"No suitable download links for {model.Name} with {selectedVramGb} GB VRAM"
            });
            return (0, 0);
        }

        int success = 0, fail = 0;
        string? firstError = null;

        foreach (var link in linksToDownload)
        {
            cancellationToken.ThrowIfCancellationRequested();

            // Get a fresh skip token for each file so a previous skip doesn't affect later files
            skipToken = skipDownloadTokenProvider?.Invoke() ?? CancellationToken.None;

            var destination = !string.IsNullOrWhiteSpace(link.Destination)
                ? ResolvePathFromLink(link.Destination, repositoryPath, configuration)
                : ModelDestinationResolver.Resolve(
                    configuration, model, repositoryPath, modelBaseFolder);

            // On the pool, like the single-URL download above.
            var result = await Task.Run(() => downloader.DownloadSingleFileAsync(
                link.Url, destination, model.Name,
                verboseLogging: false, logProgress: downloadLog, downloadProgress: downloadProgress,
                cancellationToken, skipToken), cancellationToken);

            if (result.Succeeded)
            {
                TryRenameToConfiguredName(link.Url, destination, model.Name);
            }

            // The tally keeps only counts, so the first failure's reason is kept for the model's message.
            // Each file's reason and warning are already in the log: the SDK reports them to downloadLog.
            if (result.Outcome == FileDownloadOutcome.Failed && string.IsNullOrWhiteSpace(firstError))
                firstError = result.ErrorMessage;

            var (linkSuccess, linkFail) = TallyDownload(result);
            success += linkSuccess;
            fail += linkFail;
        }

        ReportMultiFileDownloadResult(progress, model.Id, model.Name, success, fail, firstError);
        return TallyModel(success, fail);
    }

    /// <summary>
    /// After a successful download, renames the file from the URL-derived name to the
    /// configured name (<c>{model.Name}{ext}</c>) when they differ.
    /// HuggingFace often uses generic file names like <c>diffusion_pytorch_model.safetensors</c>.
    /// </summary>
    private static void TryRenameToConfiguredName(string downloadUrl, string destinationDir, string modelName)
    {
        try
        {
            var urlFileName = ConfigurationCheckerService.GetFileNameFromUrl(downloadUrl);
            var configuredName = ConfigurationCheckerService.DeriveConfiguredFileName(modelName, urlFileName);

            if (configuredName is null) return;

            var downloadedPath = Path.Combine(destinationDir, urlFileName);
            var configuredPath = Path.Combine(destinationDir, configuredName);

            if (File.Exists(downloadedPath) && !File.Exists(configuredPath))
            {
                File.Move(downloadedPath, configuredPath);
                Logger.Information(
                    "Renamed downloaded model from {UrlName} to {ConfiguredName}",
                    urlFileName, configuredName);
            }
        }
        catch (Exception ex)
        {
            Logger.Warning(ex,
                "Failed to rename downloaded model to configured name for {ModelName}",
                modelName);
        }
    }

    #endregion

    /// <summary>
    /// Where model downloads go: <paramref name="modelsRootOverride"/> when given, else the first
    /// <c>base_path</c> of the install's extra_model_paths.yaml (null: relative to the repository).
    /// </summary>
    internal static string? ResolveModelBaseFolder(string repositoryPath, string? modelsRootOverride) =>
        string.IsNullOrWhiteSpace(modelsRootOverride) ? ResolveExtraModelBasePath(repositoryPath) : modelsRootOverride;

    /// <summary>
    /// Reads the <c>extra_model_paths.yaml</c> from the repository root and returns
    /// the first <c>base_path</c> value as the model base folder, if present.
    /// </summary>
    private static string? ResolveExtraModelBasePath(string repositoryPath)
    {
        var extraPaths = ConfigurationCheckerService.ParseExtraModelPathsYaml(repositoryPath);
        return extraPaths.Count > 0 ? extraPaths[0] : null;
    }

    /// <summary>
    /// Resolves a download link destination path (mirrors SDK's ModelDownloadStepHandler.ResolvePath).
    /// </summary>
    private static string ResolvePathFromLink(
        string path, string repositoryPath, InstallationConfiguration config)
    {
        if (Path.IsPathRooted(path))
        {
            return path;
        }

        var resolved = path
            .Replace("{RepositoryPath}", repositoryPath)
            .Replace("{Repository}", repositoryPath);

        return Path.IsPathRooted(resolved)
            ? resolved
            : Path.Combine(repositoryPath, resolved);
    }

    /// <summary>
    /// Maps one <see cref="FileDownloadResult"/> onto this service's (success, fail) tally.
    /// A user skip counts as neither. SDK 1.2.34 split the old <c>bool</c> return into
    /// distinct outcomes precisely because "the user pressed Skip" and "the download failed"
    /// are different events; the bool reported both as a failure.
    /// </summary>
    internal static (int Success, int Fail) TallyDownload(FileDownloadResult result)
        => result.Outcome switch
        {
            FileDownloadOutcome.Downloaded or FileDownloadOutcome.AlreadyPresent => (1, 0),
            FileDownloadOutcome.SkippedByUser => (0, 0),
            _ => (0, 1)
        };

    /// <summary>
    /// One model's share of the install summary, which counts models: a model of several files is
    /// failed when any file failed, downloaded when at least one arrived, and neither when every file
    /// was skipped. Its own progress message still names the number of files.
    /// </summary>
    internal static (int Success, int Fail) TallyModel(int filesSucceeded, int filesFailed)
        => filesFailed > 0 ? (0, 1)
            : filesSucceeded > 0 ? (1, 0)
            : (0, 0);

    /// <summary>
    /// Truthful progress message for one file, including any size-verification warning
    /// the SDK attached (a warning does not by itself make the download a failure).
    /// </summary>
    internal static string DescribeDownload(string name, FileDownloadResult result)
    {
        var message = result.Outcome switch
        {
            FileDownloadOutcome.Downloaded => $"Downloaded {name}",
            FileDownloadOutcome.AlreadyPresent => $"{name} already present",
            FileDownloadOutcome.SkippedByUser => $"Skipped {name}",
            _ => string.IsNullOrWhiteSpace(result.ErrorMessage)
                ? $"Failed to download {name}"
                : $"Failed to download {name}: {result.ErrorMessage}"
        };

        return string.IsNullOrWhiteSpace(result.Warning)
            ? message
            : $"{message} ({result.Warning})";
    }

    /// <summary>
    /// Message for a model assembled from several links. A failure names the first failed file's
    /// reason, so the user reads why and not only how many.
    /// </summary>
    internal static string DescribeMultiFileDownload(string name, int success, int fail, string? firstError)
        => fail > 0
            ? string.IsNullOrWhiteSpace(firstError)
                ? $"Failed to download {fail} file(s) for {name}"
                : $"Failed to download {fail} file(s) for {name}: {firstError}"
            : success > 0
                ? $"Downloaded {name}"
                : $"Skipped {name}";

    private static void ReportDownloadResult(
        IProgress<WorkloadInstallProgress>? progress, Guid id, string name, FileDownloadResult result)
    {
        progress?.Report(new WorkloadInstallProgress
        {
            ItemId = id,
            ItemName = name,
            Message = DescribeDownload(name, result),
            IsSuccess = result.Succeeded,
            IsFailed = result.Outcome == FileDownloadOutcome.Failed
        });
    }

    /// <summary>
    /// Aggregate report for a model assembled from several links. Keeps the same three-state
    /// honesty as <see cref="ReportDownloadResult"/>: a model whose files the user skipped
    /// wholesale is reported as skipped, not as a successful download.
    /// </summary>
    private static void ReportMultiFileDownloadResult(
        IProgress<WorkloadInstallProgress>? progress, Guid id, string name, int success, int fail, string? firstError)
    {
        progress?.Report(new WorkloadInstallProgress
        {
            ItemId = id,
            ItemName = name,
            Message = DescribeMultiFileDownload(name, success, fail, firstError),
            IsSuccess = fail == 0 && success > 0,
            IsFailed = fail > 0
        });
    }

    private static string BuildSummary(int nodesCloned, int nodesFailed, int modelsDownloaded, int modelsFailed)
    {
        var parts = new List<string>();

        if (nodesCloned > 0) parts.Add($"{nodesCloned} node(s) installed");
        if (nodesFailed > 0) parts.Add($"{nodesFailed} node(s) failed");
        if (modelsDownloaded > 0) parts.Add($"{modelsDownloaded} model(s) downloaded");
        if (modelsFailed > 0) parts.Add($"{modelsFailed} model(s) failed");

        return parts.Count > 0
            ? string.Join(", ", parts)
            : "Nothing to install.";
    }
}
