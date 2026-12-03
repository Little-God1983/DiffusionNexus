using DiffusionNexus.Domain.Models;
using System.Collections.ObjectModel;
using System.Diagnostics;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DiffusionNexus.DataAccess.Repositories.Interfaces;
using DiffusionNexus.DataAccess.UnitOfWork;
using DiffusionNexus.Domain.Entities;
using DiffusionNexus.Domain.Enums;
using DiffusionNexus.Installer.SDK.Catalog;
using DiffusionNexus.UI.Services;
using DiffusionNexus.UI.Services.ConfigurationChecker;
using DiffusionNexus.Domain.Services;
using DiffusionNexus.Domain.Services.UnifiedLogging;
using Microsoft.Extensions.DependencyInjection;
using SdkLogLevel = DiffusionNexus.Installer.SDK.Models.Enums.LogLevel;


namespace DiffusionNexus.UI.ViewModels;

/// <summary>
/// ViewModel for the Installer Manager module.
/// Loads saved installations from the database and displays them as cards.
/// </summary>
public partial class InstallerManagerViewModel : ViewModelBase
{
    private readonly IDialogService _dialogService;
    private readonly IUnitOfWork _unitOfWork;

    /// <summary>
    /// Creates a fresh unit of work (own DbContext) for one destructive operation.
    /// The VM's shared <see cref="_unitOfWork"/> lives for the whole app session, so
    /// its identity map goes stale (rows deleted/edited elsewhere linger) and a failed
    /// save would leave poisoned Deleted-state entries that a later unrelated save
    /// replays. Null in tests that pass only the shared instance.
    /// </summary>
    private readonly Func<IUnitOfWork>? _unitOfWorkFactory;

    private readonly PackageProcessManager _processManager;
    private readonly IDatasetEventAggregator _eventAggregator;
    private readonly ICatalog _catalog;
    private readonly IConfigurationCheckerService _checkerService;
    private readonly IWorkloadInstallService _installService;
    private readonly IEnumerable<IInstallerUpdateService> _updateServices;
    private readonly IUnifiedLogger _unifiedLogger;
    private readonly DiffusionNexus.Inference.Captioning.CaptioningModelManager? _captioningModelManager;
    private readonly ICaptioningService? _captioningService;
    private readonly IActivityLogService? _activityLogService;
    private readonly IDownloadCoordinator? _downloadCoordinator;
    private readonly Services.Diffusion.BaseModelFolderRegistrar? _baseModelFolderRegistrar;
    private readonly Services.Engine.IManagedEngineInstaller? _engineInstaller;
    private readonly IResourceMonitorService? _resourceMonitor;

    /// <summary>
    /// Rewrites the engine's <c>extra_model_paths.yaml</c> from the registered Base Model Folders.
    /// Used right after an engine install, and again before the engine's Workloads dialog runs its
    /// disk check — that check reads the engine's own configuration, so a stale file would make it
    /// report models missing that the user does in fact have.
    /// </summary>
    private readonly Services.Engine.EngineModelPathsSynchronizer? _engineModelPaths;

    /// <summary>
    /// The running Diffusion Nexus Engine. ComfyUI loads custom nodes only at process start, so a
    /// Features install stops a running engine and the next use starts it with the new node packs.
    /// </summary>
    private readonly Services.Engine.IManagedComfyUiEngine? _engine;

    // Says an install is running, so the catalog apply waits (#618). Null in tests.
    private readonly IInstallActivity? _installActivity;

    // Test seam for the Engine's removals (locked or failing files); null uses the real file system.
    private readonly Services.Engine.IRemovalFileSystem? _removalFileSystem;

    /// <summary>
    /// Raised when the unified console panel should be opened (e.g., during an update).
    /// </summary>
    public event EventHandler? UnifiedConsolePanelRequested;

    /// <summary>
    /// Raised when an installer package update state changes (started, completed, failed).
    /// Other components (e.g., Unified Console) subscribe to keep their UI in sync.
    /// </summary>
    public event EventHandler<InstallerUpdateStateEventArgs>? InstallerUpdateStateChanged;

    [ObservableProperty]
    private string _welcomeMessage = "Welcome to the Installer Manager!";

    [ObservableProperty]
    private bool _isLoading;

    /// <summary>
    /// The collection of installer cards displayed in the view.
    /// </summary>
    public ObservableCollection<InstallerPackageCardViewModel> InstallerCards { get; } = [];

    /// <summary>
    /// True when there are no installations to show.
    /// </summary>
    public bool IsEmpty => InstallerCards.Count == 0 && !IsLoading;

    /// <summary>
    /// Whether the Diffusion Nexus Engine tile is shown: whenever the local-diffusion flag is on.
    /// No longer tied to the Canvas switch, because the Image Editor's Inpaint and Outpaint
    /// install into the Engine too.
    /// </summary>
    [ObservableProperty]
    private bool _isEngineTileVisible = Services.Diffusion.DiffusionFeatureFlags.UseLocalDiffusionBackend;

    /// <summary>
    /// True for the duration of <see cref="InstallEngineAsync"/>. Guards against two hazards
    /// flagged in review: (1) <see cref="OnIsEngineTileVisibleChanged"/> reloading the whole
    /// <see cref="InstallerCards"/> list mid-install, which would detach the live card the
    /// install's progress callbacks and final <c>IsEngineInstalled = true</c> are writing to —
    /// the callbacks would then land on an orphaned VM while a freshly-built card shows the
    /// Install button, one click from a second concurrent SDK install into the same folder; and
    /// (2) that reload running <see cref="LoadInstallationsAsync"/> concurrently with itself over
    /// the VM's single shared <c>IUnitOfWork</c> — the same hazard documented in App.axaml.cs as
    /// the reason startup loading was serialized.
    /// </summary>
    private bool _isEngineInstallInFlight;

    partial void OnIsEngineTileVisibleChanged(bool value)
    {
        // Skip the reload while an install is running — see _isEngineInstallInFlight's doc.
        // InstallEngineAsync catches up once it's done, if the switch actually moved meanwhile.
        if (_isEngineInstallInFlight) return;
        _ = LoadInstallationsCommand.ExecuteAsync(null);
    }

    public InstallerManagerViewModel(
        IDialogService dialogService,
        IUnitOfWork unitOfWork,
        PackageProcessManager processManager,
        IDatasetEventAggregator eventAggregator,
        ICatalog catalog,
        IConfigurationCheckerService checkerService,
        IWorkloadInstallService installService,
        IEnumerable<IInstallerUpdateService> updateServices,
        IUnifiedLogger unifiedLogger,
        DiffusionNexus.Inference.Captioning.CaptioningModelManager? captioningModelManager = null,
        ICaptioningService? captioningService = null,
        IActivityLogService? activityLogService = null,
        IDownloadCoordinator? downloadCoordinator = null,
        Services.Diffusion.BaseModelFolderRegistrar? baseModelFolderRegistrar = null,
        Func<IUnitOfWork>? unitOfWorkFactory = null,
        Services.Engine.IManagedEngineInstaller? engineInstaller = null,
        IResourceMonitorService? resourceMonitor = null,
        Services.Engine.EngineModelPathsSynchronizer? engineModelPaths = null,
        Services.Engine.IManagedComfyUiEngine? engine = null,
        IInstallActivity? installActivity = null,
        Services.Engine.IRemovalFileSystem? removalFileSystem = null)
    {
        _dialogService = dialogService;
        _unitOfWork = unitOfWork;
        _unitOfWorkFactory = unitOfWorkFactory;
        _processManager = processManager;
        _eventAggregator = eventAggregator;
        _catalog = catalog;
        _checkerService = checkerService;
        _installService = installService;
        _updateServices = updateServices;
        _unifiedLogger = unifiedLogger;
        _captioningModelManager = captioningModelManager;
        _captioningService = captioningService;
        _activityLogService = activityLogService;
        _downloadCoordinator = downloadCoordinator;
        _baseModelFolderRegistrar = baseModelFolderRegistrar;
        _engineInstaller = engineInstaller;
        _resourceMonitor = resourceMonitor;
        _engineModelPaths = engineModelPaths;
        _engine = engine;
        _installActivity = installActivity;
        _removalFileSystem = removalFileSystem;

        InstallerCards.CollectionChanged += (_, _) => OnPropertyChanged(nameof(IsEmpty));

        // Wire process manager events
        _processManager.OutputReceived += OnProcessOutput;
        _processManager.RunningStateChanged += OnRunningStateChanged;
        _processManager.WebUrlDetected += OnWebUrlDetected;
    }

    /// <summary>
    /// Loads all saved installations from the database.
    /// </summary>
    [RelayCommand]
    private async Task LoadInstallationsAsync()
    {
        try
        {
            IsLoading = true;
            InstallerCards.Clear();

            // Static "Diffusion Nexus Core" entry — the in-process captioning /
            // embedding / future capabilities. Pinned to the top of the list so
            // users find Workloads downloads regardless of how many installations
            // they have. No backing DB row; the Workloads dialog is the only
            // surfaced action.
            InstallerCards.Add(CreateCoreCard());

            var packages = await _unitOfWork.InstallerPackages.GetAllAsync();

            // The app-owned engine is an ordinary ComfyUI row flagged IsAppManaged. It is
            // rendered as the static engine tile and must not also appear as a normal card.
            // The tile itself is gated behind IsEngineTileVisible — while the switch is off
            // it is omitted from the list entirely rather than hidden in the view.
            if (IsEngineTileVisible)
            {
                var enginePackage = packages.FirstOrDefault(p => p.IsAppManaged);
                InstallerCards.Add(CreateEngineCard(enginePackage));
            }

            foreach (var package in packages.Where(p => !p.IsAppManaged))
            {
                InstallerCards.Add(CreateCard(package));
            }

            // Check for updates in the background after loading
            _ = CheckAllCardsForUpdatesAsync();
        }
        catch (Exception ex)
        {
            Serilog.Log.Error(ex, "Failed to load installations from database");
            await _dialogService.ShowMessageAsync("Error", $"Failed to load installations: {ex.Message}");
        }
        finally
        {
            IsLoading = false;
        }
    }

    [RelayCommand]
    private async Task AddExistingInstallationAsync()
    {
        var path = await _dialogService.ShowOpenFolderDialogAsync("Select Installation Folder");
        if (string.IsNullOrEmpty(path)) return;

        var result = await _dialogService.ShowAddExistingInstallationDialogAsync(path);
        if (result.IsCancelled) return;

        var package = new InstallerPackage
        {
            Name = result.Name,
            InstallationPath = result.InstallationPath,
            Type = result.Type,
            ExecutablePath = result.ExecutablePath,
            Version = result.Version,
            Branch = result.Branch,
            Arguments = string.Empty,
            CreatedAt = DateTimeOffset.UtcNow
        };

        try
        {
            await _unitOfWork.InstallerPackages.AddAsync(package);
            await _unitOfWork.SaveChangesAsync();

            // Link or create an ImageGallery for the output folder
            if (!string.IsNullOrWhiteSpace(result.OutputFolderPath))
            {
                await LinkOutputFolderAsync(package, result.OutputFolderPath);
                await _unitOfWork.SaveChangesAsync();

                // Notify other components (Settings dialog, Generation Gallery) about the new gallery
                _eventAggregator.PublishSettingsSaved(new SettingsSavedEventArgs());
            }

            // Register the installation's model folders as Base Model Folders
            // (for ComfyUI this includes every extra_model_paths.yaml root).
            // Non-fatal by design — EnsureRegisteredAsync logs and swallows failures.
            if (_baseModelFolderRegistrar is not null
                && await _baseModelFolderRegistrar.EnsureRegisteredAsync([package]) > 0)
            {
                // Let an open Settings page reload its Base Model Folders list.
                _eventAggregator.PublishSettingsSaved(new SettingsSavedEventArgs());
            }

            var card = CreateCard(package);
            InstallerCards.Add(card);

            _unifiedLogger.Info(LogCategory.Installation, package.Name,
                $"Added existing installation at {package.InstallationPath}.");

            // Notify other surfaces (e.g. Unified Console's docked-instance bar)
            // so they pick up the new package without an app restart.
            _eventAggregator.PublishInstallerPackagesChanged(new InstallerPackagesChangedEventArgs());

            // Run an update check for the newly added card in the background, so
            // the Update button appears without waiting for an app restart.
            _ = CheckCardForUpdatesAsync(card);
        }
        catch (Exception ex)
        {
            Serilog.Log.Error(ex, "Failed to save installation {Name}", package.Name);
            _unifiedLogger.Error(LogCategory.Installation, package.Name,
                $"Failed to add installation: {ex.Message}", ex);
            await _dialogService.ShowMessageAsync("Error", $"Failed to save installation: {ex.Message}");
        }
    }

    /// <summary>
    /// Links an existing ImageGallery (by FolderPath) to the package,
    /// or creates a new one if none exists.
    /// If the matching gallery is already linked to another installer, the FK is updated
    /// to point to this package (an ImageGallery can only belong to one installer).
    ///
    /// The match is by folder identity, not by string: stored paths and paths parsed out of
    /// a startup script disagree about the trailing separator
    /// (<c>E:\AI\comfy_output\</c> vs <c>E:\AI\comfy_output</c>). Comparing the raw strings
    /// missed the existing row and added a second one for the same folder, which then
    /// scanned it twice and left the gallery "linked" to whichever row the caller happened
    /// to look at.
    /// </summary>
    private async Task LinkOutputFolderAsync(InstallerPackage package, string outputFolderPath)
    {
        var settings = await _unitOfWork.AppSettings.GetSettingsAsync();
        var appSettingsId = settings?.Id ?? 1;

        // Check if a gallery for this folder already exists
        var allSettings = await _unitOfWork.AppSettings.GetSettingsWithIncludesAsync();
        var existing = allSettings.ImageGalleries
            .FirstOrDefault(g => FolderPathMatch.AreSame(g.FolderPath, outputFolderPath));

        if (existing is not null)
        {
            // Re-link the existing gallery to this package
            existing.InstallerPackageId = package.Id;
        }
        else
        {
            // Create a new gallery
            var gallery = new ImageGallery
            {
                AppSettingsId = appSettingsId,
                FolderPath = outputFolderPath,
                IsEnabled = true,
                Order = allSettings.ImageGalleries.Count,
                InstallerPackageId = package.Id
            };
            await _unitOfWork.AppSettings.AddImageGalleryAsync(gallery);
        }
    }

    [RelayCommand]
    private async Task StartNewInstallationAsync()
    {
        await _dialogService.ShowMessageAsync("Coming Soon", "New installation feature is under development.");
    }

    private InstallerPackageCardViewModel CreateCard(InstallerPackage package)
    {
        var card = new InstallerPackageCardViewModel(package);
        card.LaunchRequested += OnLaunchRequestedAsync;
        card.StopRequested += OnStopRequestedAsync;
        card.RestartRequested += OnRestartRequestedAsync;
        card.RemoveRequested += OnRemoveRequestedAsync;
        card.DeleteFromDiskRequested += OnDeleteFromDiskRequestedAsync;
        card.OpenFolderRequested += OnOpenFolderRequested;
        card.SettingsRequested += OnSettingsRequestedAsync;
        card.ConsoleRequested += OnConsoleRequestedAsync;
        card.MakeDefaultRequested += OnMakeDefaultRequestedAsync;
        card.WorkloadsRequested += OnWorkloadsRequestedAsync;
        card.UpdateRequested += OnUpdateRequestedAsync;

        // Check if the installation folder still exists on disk
        card.IsMissing = !Directory.Exists(package.InstallationPath);

        // Restore running state if the process is still alive
        if (!card.IsMissing && _processManager.IsRunning(card.Id))
        {
            card.IsRunning = true;
            card.DetectedWebUrl = _processManager.GetDetectedUrl(card.Id);
            foreach (var line in _processManager.GetOutput(card.Id))
                card.ConsoleLines.Add(line);
        }

        ContinueUpdateOn(card);
        return card;
    }

    // ── Process event handlers ──

    private void OnProcessOutput(int packageId, ConsoleOutputLine line)
    {
        var card = FindCard(packageId);
        card?.AppendConsoleLine(line);
    }

    private void OnRunningStateChanged(int packageId, bool running)
    {
        Dispatcher.UIThread.Post(() =>
        {
            var card = FindCard(packageId);
            if (card is null) return;

            card.IsRunning = running;
        });
    }

    private void OnWebUrlDetected(int packageId, string url)
    {
        Dispatcher.UIThread.Post(() =>
        {
            var card = FindCard(packageId);
            if (card is not null)
                card.DetectedWebUrl = url;
        });
    }

    private InstallerPackageCardViewModel? FindCard(int packageId)
    {
        foreach (var card in InstallerCards)
        {
            if (card.Id == packageId)
                return card;
        }
        return null;
    }

    // ── Card action handlers ──

    /// <summary>
    /// False, and says why, while an update changes the folder of this package: it would start from half
    /// an environment and hold files the update has to replace. The Unified Console asks here too.
    /// </summary>
    public async Task<bool> MayLaunchAsync(int packageId)
    {
        if (FindCard(packageId) is not { } card
            || _runningUpdates.FirstOrDefault(u => u.IsSameInstallation(card)) is not { } running)
            return true;

        await ShowWaitForUpdateAsync("Cannot Launch", running);
        return false;
    }

    private async Task OnLaunchRequestedAsync(InstallerPackageCardViewModel card)
    {
        if (!await MayLaunchAsync(card.Id)) return;

        if (string.IsNullOrWhiteSpace(card.ExecutablePath))
        {
            await _dialogService.ShowMessageAsync("No Executable", "No executable path configured for this installation.");
            return;
        }

        var fullPath = Path.Combine(card.InstallationPath, card.ExecutablePath);
        if (!File.Exists(fullPath))
        {
            await _dialogService.ShowMessageAsync("Not Found", $"Executable not found: {fullPath}");
            return;
        }

        card.ConsoleLines.Clear();
        _processManager.Launch(card.Id, fullPath, card.InstallationPath, card.Arguments, card.Type);
    }

    private async Task OnStopRequestedAsync(InstallerPackageCardViewModel card)
    {
        await _processManager.StopAsync(card.Id);
    }

    private async Task OnRestartRequestedAsync(InstallerPackageCardViewModel card)
    {
        if (!await MayLaunchAsync(card.Id)) return;

        card.ConsoleLines.Clear();
        card.DetectedWebUrl = null;
        await _processManager.RestartAsync(card.Id);
    }

    /// <summary>
    /// Rents a unit of work for one destructive operation — fresh (owned, must be
    /// disposed) when a factory is available, the shared instance otherwise.
    /// </summary>
    private (IUnitOfWork UnitOfWork, bool Owned) RentUnitOfWork() =>
        _unitOfWorkFactory is null ? (_unitOfWork, false) : (_unitOfWorkFactory(), true);

    /// <summary>
    /// Folders that must survive the removal of <paramref name="excludedPackageId"/> because
    /// another registered installation still uses them: model roots the others discover (their
    /// startup backfill would re-add those rows anyway), their own installation trees, and the
    /// output directories their launch scripts write to.
    ///
    /// That last one is the reason this exists at all. Several ComfyUI installations commonly
    /// share one <c>--output-directory</c> while only one of them holds the gallery row's FK, so
    /// removing that one would otherwise offer to unregister a folder the others keep filling.
    /// Both resolvers touch the file system (extra_model_paths.yaml, startup scripts), so the
    /// whole scan runs off the UI thread.
    /// </summary>
    private static async Task<(List<string> ProtectedRoots, List<string> FoldersUsedByOthers, List<string> OwnOutputFolders)>
        ResolveSurvivingInstallationFoldersAsync(IUnitOfWork unitOfWork, InstallerPackage package)
    {
        var allPackages = await unitOfWork.InstallerPackages.GetAllAsync();
        var otherPackages = allPackages.Where(p => p.Id != package.Id).ToList();

        return await Task.Run(() =>
        {
            var protectedRoots = otherPackages
                .SelectMany(Services.Diffusion.BaseModelFolderRegistrar.ResolveModelRoots)
                .ToList();

            var used = otherPackages
                .Select(p => p.InstallationPath)
                .Where(p => !string.IsNullOrWhiteSpace(p))
                .Concat(otherPackages.SelectMany(InstallationOutputFolderResolver.Resolve))
                .ToList();

            var own = InstallationOutputFolderResolver.Resolve(package).ToList();

            return (protectedRoots, used, own);
        });
    }

    private async Task OnRemoveRequestedAsync(InstallerPackageCardViewModel card)
    {
        if (_processManager.IsRunning(card.Id))
        {
            await _dialogService.ShowMessageAsync("Cannot Remove", "Please stop the running process before removing.");
            return;
        }

        // Only its own update: that one saves the new version to the row at its end.
        if (_runningUpdates.FirstOrDefault(u => u.Card.Id == card.Id) is { } running)
        {
            await ShowWaitForUpdateAsync("Cannot Remove", running);
            return;
        }

        var (unitOfWork, owned) = RentUnitOfWork();
        try
        {
            var entity = await unitOfWork.InstallerPackages.GetByIdAsync(card.Id);
            if (entity is null)
            {
                // Stale card without a DB row — nothing to clean up, just drop it.
                InstallerCards.Remove(card);
                return;
            }

            // Resolve the settings folders tied to this installation so the dialog can
            // offer to remove them too (galleries/base folders by FK, LoRA sources by path),
            // minus everything the surviving installations still use.
            var settings = await unitOfWork.AppSettings.GetSettingsWithIncludesAsync();
            var (protectedRoots, foldersUsedByOthers, ownOutputFolders) =
                await ResolveSurvivingInstallationFoldersAsync(unitOfWork, entity);
            var plan = InstallationSettingsCleanup.Resolve(
                settings, entity, protectedRoots, foldersUsedByOthers, ownOutputFolders);

            var choice = await _dialogService.ShowRemoveInstallationDialogAsync(new RemoveInstallationPrompt(
                card.Name,
                plan.Galleries.Select(g => g.FolderPath).ToList(),
                plan.LoraSources.Select(s => s.FolderPath).ToList(),
                plan.BaseModelFolders.Select(f => f.FolderPath).ToList(),
                plan.SharedGalleryFolders,
                plan.SharedLoraSourceFolders,
                plan.SharedBaseModelFolders));

            if (!choice.Confirmed) return;

            try
            {
                var removedFolders = 0;
                if (choice.RemoveGalleries)
                {
                    foreach (var gallery in plan.Galleries)
                    {
                        unitOfWork.AppSettings.RemoveImageGallery(gallery);
                        removedFolders++;
                    }
                }
                if (choice.RemoveLoraSources)
                {
                    foreach (var source in plan.LoraSources)
                    {
                        unitOfWork.AppSettings.RemoveLoraSource(source);
                        removedFolders++;
                    }
                }
                if (choice.RemoveBaseModelFolders)
                {
                    foreach (var folder in plan.BaseModelFolders)
                    {
                        unitOfWork.AppSettings.RemoveBaseModelFolder(folder);
                        removedFolders++;
                    }
                }

                unitOfWork.InstallerPackages.Remove(entity);
                await unitOfWork.SaveChangesAsync();

                InstallerCards.Remove(card);

                _unifiedLogger.Info(LogCategory.Installation, card.Name,
                    removedFolders > 0
                        ? $"Removed from Installer Manager together with {removedFolders} linked settings folder(s). Files on disk were left untouched."
                        : "Removed from Installer Manager. Files on disk were left untouched.");

                if (removedFolders > 0)
                {
                    // Let the Settings page / galleries / LoRA viewer reload their folder lists.
                    _eventAggregator.PublishSettingsSaved(new SettingsSavedEventArgs());
                }

                _eventAggregator.PublishInstallerPackagesChanged(new InstallerPackagesChangedEventArgs());
            }
            catch (Exception ex)
            {
                Serilog.Log.Error(ex, "Failed to remove installation {Name}", card.Name);
                _unifiedLogger.Error(LogCategory.Installation, card.Name,
                    $"Failed to remove installation: {ex.Message}", ex);
                await _dialogService.ShowMessageAsync("Error", $"Failed to remove installation: {ex.Message}");
            }
        }
        finally
        {
            // Owned = fresh context; disposing on failure also discards any staged
            // deletes so no later unrelated save can replay them.
            if (owned) unitOfWork.Dispose();
        }
    }

    private Task OnConsoleRequestedAsync(InstallerPackageCardViewModel card)
    {
        UnifiedConsolePanelRequested?.Invoke(this, EventArgs.Empty);
        return Task.CompletedTask;
    }

    private async Task OnSettingsRequestedAsync(InstallerPackageCardViewModel card)
    {
        // Load the package with its linked gallery to get the output folder path
        var entity = await _unitOfWork.InstallerPackages.GetByIdWithGalleryAsync(card.Id);
        if (entity is null) return;

        var currentOutputFolder = entity.ImageGallery?.FolderPath ?? string.Empty;

        var result = await _dialogService.ShowEditInstallationDialogAsync(
            card.Name,
            card.InstallationPath,
            card.Type,
            card.ExecutablePath ?? string.Empty,
            currentOutputFolder);

        if (result.IsCancelled) return;

        try
        {
            entity.Name = result.Name;
            entity.InstallationPath = result.InstallationPath;
            entity.Type = result.Type;
            entity.ExecutablePath = result.ExecutablePath;

            await _unitOfWork.SaveChangesAsync();

            // Update the card VM to reflect changes
            card.Name = result.Name;
            card.InstallationPath = result.InstallationPath;
            card.Type = result.Type;
            card.ExecutablePath = result.ExecutablePath;

            // Update the output folder link if changed
            if (!string.IsNullOrWhiteSpace(result.OutputFolderPath))
            {
                await LinkOutputFolderAsync(entity, result.OutputFolderPath);
                await _unitOfWork.SaveChangesAsync();

                // Notify other components (Settings dialog, Generation Gallery) about the updated gallery
                _eventAggregator.PublishSettingsSaved(new SettingsSavedEventArgs());
            }
        }
        catch (Exception ex)
        {
            Serilog.Log.Error(ex, "Failed to update installation {Name}", card.Name);
            await _dialogService.ShowMessageAsync("Error", $"Failed to update installation: {ex.Message}");
        }
    }

    private async Task OnDeleteFromDiskRequestedAsync(InstallerPackageCardViewModel card)
    {
        if (_processManager.IsRunning(card.Id))
        {
            await _dialogService.ShowMessageAsync("Cannot Delete", "Please stop the running process before deleting.");
            return;
        }

        if (_runningUpdates.FirstOrDefault(u => u.Concerns(card)) is { } running)
        {
            await ShowWaitForUpdateAsync("Cannot Delete", running);
            return;
        }

        var confirmed = await _dialogService.ShowConfirmAsync(
            "Delete from Disk",
            $"Are you sure you want to permanently delete \"{card.Name}\"?\n\n" +
            $"Path: {card.InstallationPath}\n\n" +
            "This will delete the folder on your hard drive including models and generated images. " +
            "Settings folders that live in it (gallery, LoRA sources, base model folders) are removed from the settings as well.\n\n" +
            "⚠ This action CANNOT be undone.");

        if (!confirmed) return;

        var (unitOfWork, owned) = RentUnitOfWork();
        try
        {
            // Remove from database first — including the settings rows tied to this
            // installation: their folders cease to exist, so unlike the plain remove
            // flow there is no choice to offer (dead rows would only linger as ⚠
            // badges and dangling scan/download targets). Folders a surviving
            // installation still uses are the exception: an output directory shared
            // with another install outlives this folder and must keep its row.
            var removedFolders = 0;
            var entity = await unitOfWork.InstallerPackages.GetByIdAsync(card.Id);
            if (entity is not null)
            {
                var settings = await unitOfWork.AppSettings.GetSettingsWithIncludesAsync();
                var (protectedRoots, foldersUsedByOthers, ownOutputFolders) =
                    await ResolveSurvivingInstallationFoldersAsync(unitOfWork, entity);
                var plan = InstallationSettingsCleanup.Resolve(
                    settings, entity, protectedRoots, foldersUsedByOthers, ownOutputFolders);

                foreach (var gallery in plan.Galleries)
                {
                    unitOfWork.AppSettings.RemoveImageGallery(gallery);
                    removedFolders++;
                }
                foreach (var source in plan.LoraSources)
                {
                    unitOfWork.AppSettings.RemoveLoraSource(source);
                    removedFolders++;
                }
                foreach (var folder in plan.BaseModelFolders)
                {
                    unitOfWork.AppSettings.RemoveBaseModelFolder(folder);
                    removedFolders++;
                }

                unitOfWork.InstallerPackages.Remove(entity);
                await unitOfWork.SaveChangesAsync();
            }

            InstallerCards.Remove(card);

            // Delete from disk – clear read-only attributes first (e.g. .git pack files)
            // TODO: Linux Implementation - verify ForceDeleteDirectory works cross-platform
            if (Directory.Exists(card.InstallationPath))
            {
                await Task.Run(() => ForceDeleteDirectory(card.InstallationPath));
                Serilog.Log.Information("Deleted installation folder: {Path}", card.InstallationPath);
            }

            _unifiedLogger.Info(LogCategory.Installation, card.Name,
                removedFolders > 0
                    ? $"Deleted installation, removed folder {card.InstallationPath} and {removedFolders} linked settings folder(s)."
                    : $"Deleted installation and removed folder {card.InstallationPath}.");

            if (removedFolders > 0)
            {
                _eventAggregator.PublishSettingsSaved(new SettingsSavedEventArgs());
            }

            _eventAggregator.PublishInstallerPackagesChanged(new InstallerPackagesChangedEventArgs());
        }
        catch (Exception ex)
        {
            Serilog.Log.Error(ex, "Failed to delete installation {Name} from disk", card.Name);
            _unifiedLogger.Error(LogCategory.Installation, card.Name,
                $"Failed to delete from disk: {ex.Message}", ex);
            await _dialogService.ShowMessageAsync("Error", $"Failed to delete: {ex.Message}\n\nSome files may have been partially removed.");
        }
        finally
        {
            if (owned) unitOfWork.Dispose();
        }
    }

    private async Task OnMakeDefaultRequestedAsync(InstallerPackageCardViewModel card)
    {
        try
        {
            // Clear existing default for this installer type
            await _unitOfWork.InstallerPackages.ClearDefaultByTypeAsync(card.Type);

            // Set the selected package as default
            var entity = await _unitOfWork.InstallerPackages.GetByIdAsync(card.Id);
            if (entity is null) return;

            entity.IsDefault = true;
            await _unitOfWork.SaveChangesAsync();

            // Update all cards of the same type
            foreach (var c in InstallerCards)
            {
                if (c.Type == card.Type)
                    c.IsDefault = c.Id == card.Id;
            }
        }
        catch (Exception ex)
        {
            Serilog.Log.Error(ex, "Failed to set default installation {Name}", card.Name);
            await _dialogService.ShowMessageAsync("Error", $"Failed to set default: {ex.Message}");
        }
    }

    private async Task OnWorkloadsRequestedAsync(InstallerPackageCardViewModel card)
    {
        // Diffusion Nexus Core has no ComfyUI-style workloads (custom nodes /
        // model bundles), so the heavy ConfigurationChecker pipeline does not
        // apply — running it against an empty install path is what made the
        // dialog appear stuck. Show a focused captioning-models view instead.
        if (card.IsCore)
        {
            await ShowCoreCaptioningOverviewAsync();
            return;
        }

        if (card.IsEngine)
        {
            await OpenEngineFeaturesAsync();
            return;
        }

        await ShowWorkloadsDialogAsync(card.InstallationPath);
    }

    /// <summary>
    /// Test seam: shows the Features dialog. Null in production, where a real
    /// <see cref="Views.Dialogs.EngineFeaturesDialog"/> is opened over the main window.
    /// </summary>
    internal Func<EngineFeaturesViewModel, Task>? EngineFeaturesDialogPresenter { get; set; }

    /// <summary>
    /// Opens the Engine's Features dialog, optionally with <paramref name="preselect"/> ticked. Called
    /// from the Engine tile and from the editor's "Install Inpaint &amp; Outpaint" link.
    /// </summary>
    public async Task OpenEngineFeaturesAsync(Services.Engine.EngineFeature? preselect = null)
    {
        // Its yaml sync and installs would write into the folder being deleted.
        if (_engineUninstallRunning)
        {
            const string refused = "Features dialog not opened: the Diffusion Nexus Engine is being uninstalled.";
            Serilog.Log.Information(refused);
            _unifiedLogger.Info(LogCategory.Installation, EngineLogSource, refused);
            await _dialogService.ShowMessageAsync("Diffusion Nexus Engine",
                "The Diffusion Nexus Engine is being uninstalled, so its features can't be opened.");
            return;
        }

        var card = InstallerCards.FirstOrDefault(c => c.IsEngine);
        if (card is null || !card.IsEngineInstalled || string.IsNullOrWhiteSpace(card.InstallationPath))
        {
            Serilog.Log.Information("Engine Features dialog refused: the Diffusion Nexus Engine is not installed");
            _unifiedLogger.Info(LogCategory.Installation, "Diffusion Nexus Engine",
                "Features dialog not opened: the engine is not installed.");
            await _dialogService.ShowMessageAsync("Diffusion Nexus Engine",
                "Install the engine first — features are installed into it.");
            return;
        }

        // The disk check behind this dialog resolves its search paths from the engine's own
        // extra_model_paths.yaml, so sync it before checking and again after installing.
        if (_engineModelPaths is not null)
            DiffusionNexus.UI.Services.Engine.EngineModelFoldersChanged.RequestRestartIfWritten(await _engineModelPaths.SyncAsync(card.InstallationPath), _engine, _unifiedLogger);

        try
        {
            var vm = new EngineFeaturesViewModel(
                _catalog, _checkerService, _installService, card.InstallationPath,
                _resourceMonitor, _unifiedLogger, preselect, installActivity: _installActivity,
                dialogs: _dialogService, remover: CreateEngineRemover());
            await vm.LoadCommand.ExecuteAsync(null);

            Serilog.Log.Information("Opening the Engine Features dialog for {Path}", card.InstallationPath);
            _unifiedLogger.Info(LogCategory.Installation, "Diffusion Nexus Engine",
                $"Opening the Features dialog for {card.InstallationPath}.");
            if (EngineFeaturesDialogPresenter is not null)
            {
                await EngineFeaturesDialogPresenter(vm);
            }
            else
            {
                var dialog = new Views.Dialogs.EngineFeaturesDialog { DataContext = vm };
                var parentWindow = (Avalonia.Application.Current?.ApplicationLifetime
                    as Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime)?.MainWindow;
                if (parentWindow is not null)
                    await dialog.ShowDialog(parentWindow);
            }

            if (vm.DidInstall)
            {
                if (_engineModelPaths is not null)
                    DiffusionNexus.UI.Services.Engine.EngineModelFoldersChanged.RequestRestartIfWritten(await _engineModelPaths.SyncAsync(card.InstallationPath), _engine, _unifiedLogger);

                if (vm.DidInstallNodePacks)
                {
                    RestartEngineOnNextUseForNewNodePacks();
                }
                else if (_engine?.BaseUrl is not null)
                {
                    const string kept =
                        "Keeping the Diffusion Nexus Engine running: only models were installed, and it finds new model files without a restart.";
                    Serilog.Log.Information(kept);
                    _unifiedLogger.Info(LogCategory.InstanceManagement, "Diffusion Nexus Engine", kept);
                }

                // Lets an open Inpaint/Outpaint panel and Settings' Engine status re-check.
                _eventAggregator.PublishEngineChanged(new EngineChangedEventArgs());
            }

            if (vm.DidRemove && !vm.DidInstall)
            {
                // Lets an open Inpaint/Outpaint panel and Settings' Engine status re-check.
                _eventAggregator.PublishEngineChanged(new EngineChangedEventArgs());
            }
        }
        catch (Exception ex)
        {
            Serilog.Log.Error(ex, "Failed to open the Engine Features dialog for {Path}", card.InstallationPath);
            _unifiedLogger.Error(LogCategory.Installation, "Diffusion Nexus Engine",
                "Failed to open the Features dialog", ex);
            await _dialogService.ShowMessageAsync("Error", $"Failed to load Engine features: {ex.Message}");
        }
    }

    /// <summary>
    /// ComfyUI loads custom nodes only at process start, so an Engine that was already running
    /// during a Features install would never see the new node packs. It is not stopped now — an
    /// Inpaint, Outpaint or Canvas job may be running on it — but asked to restart: the next
    /// Generate or Canvas use starts it fresh. Asked even when the Engine reports no URL: that is also
    /// the case mid cold-start, when Python may already have scanned custom_nodes. A request made
    /// while it is not running at all is used up by the next cold start.
    /// </summary>
    private void RestartEngineOnNextUseForNewNodePacks()
    {
        if (_engine is null)
            return;

        const string message =
            "The Diffusion Nexus Engine restarts on its next use so it loads the newly installed node packs.";
        Serilog.Log.Information(message);
        _unifiedLogger.Info(LogCategory.InstanceManagement, "Diffusion Nexus Engine", message);
        _engine.RequestRestart();
    }

    /// <summary>
    /// Opens the workloads dialog against a ComfyUI root, listing every ComfyUI workload.
    /// </summary>
    private async Task ShowWorkloadsDialogAsync(string comfyUiRoot)
    {
        try
        {
            var vm = new WorkloadsViewModel(
                _catalog, _checkerService, _installService,
                comfyUiRoot, resourceMonitor: _resourceMonitor, installActivity: _installActivity);
            await vm.LoadWorkloadsCommand.ExecuteAsync(null);

            var dialog = new Views.Dialogs.WorkloadsDialog { DataContext = vm };

            var parentWindow = (Avalonia.Application.Current?.ApplicationLifetime
                as Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime)?.MainWindow;

            if (parentWindow is not null)
                await dialog.ShowDialog(parentWindow);
        }
        catch (Exception ex)
        {
            Serilog.Log.Error(ex, "Failed to open workloads dialog for {Path}", comfyUiRoot);
            await _dialogService.ShowMessageAsync("Error", $"Failed to load workloads: {ex.Message}");
        }
    }

    /// <summary>
    /// Opens the Diffusion Nexus Core captioning models dialog. Uses the same
    /// dark-themed DataGrid layout as the ComfyUI workloads dialog so the two
    /// surfaces feel consistent, but pulls its data from
    /// <see cref="DiffusionNexus.Inference.Captioning.CaptioningModelManager"/>
    /// — which now scans every registered ComfyUI installation (including
    /// paths declared in <c>extra_model_paths.yaml</c>) for matching GGUF and
    /// mmproj files. No ComfyUI configuration checker runs here, so the
    /// dialog can never appear "stuck" against an empty install path.
    /// </summary>
    private async Task ShowCoreCaptioningOverviewAsync()
    {
        try
        {
            // Prefer the DI-managed manager (which has the ComfyUI path
            // discovery wired in). When tests construct the viewmodel without
            // it, fall back to a standalone manager so the action still works.
            var manager = _captioningModelManager
                ?? new DiffusionNexus.Inference.Captioning.CaptioningModelManager();
            var service = _captioningService
                ?? new DiffusionNexus.Inference.Captioning.CaptioningService(manager);

            var parentWindow = (Avalonia.Application.Current?.ApplicationLifetime
                as Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime)?.MainWindow;

            // Options picker callback: opens the combined VRAM + destination +
            // disk-space dialog and returns both the tier and the target
            // directory the user chose (or null on cancel). The destinations
            // list is built from the manager's known search paths — Core
            // default first, then any registered ComfyUI install roots and
            // their extra_model_paths.yaml entries.
            Func<DiffusionNexus.Domain.Enums.CaptioningModelType, int[], Task<CaptioningDownloadChoice?>> optionsPicker =
                async (modelType, tiers) =>
            {
                // Non-tiered models pass an empty tier array — the options
                // dialog hides its VRAM picker and only asks for a destination.
                // Don't bail out here, that was the bug that made LLaVA /
                // Qwen 2.5 / Qwen 3 vanilla Download buttons silently do
                // nothing.
                tiers ??= Array.Empty<int>();

                var destinations = manager.GetDownloadDestinations();
                var optionsVm = new CaptioningDownloadOptionsViewModel(manager, modelType, tiers, destinations);

                var optionsDialog = new Views.Dialogs.CaptioningDownloadOptionsDialog
                {
                    DataContext = optionsVm
                };

                if (parentWindow is not null)
                {
                    await optionsDialog.ShowDialog(parentWindow);
                }
                else
                {
                    optionsDialog.Show();
                    await Task.Yield();
                }

                if (optionsDialog.SelectedVramGb is null || optionsDialog.SelectedDestination is null)
                {
                    return null;
                }

                return new CaptioningDownloadChoice(
                    optionsDialog.SelectedVramGb.Value,
                    optionsDialog.SelectedDestination);
            };

            var captioningVm = new CaptioningModelsDialogViewModel(manager, service, _downloadCoordinator, optionsPicker);

            // Host both the guided pipelines (e.g. Anime-To-Real) and the captioning models under
            // the static Diffusion Nexus Core instance, in a tabbed dialog. The pipeline tab is
            // backed by the app-side pipeline asset installer (HF token + Civitai modelId aware).
            var coreVm = new CoreWorkloadsViewModel(
                captioningVm,
                App.Services?.GetService<Services.Pipelines.IPipelineManifestProvider>(),
                App.Services?.GetService<Services.Pipelines.IPipelineAssetInstaller>(),
                App.Services?.GetService<Services.Diffusion.IModelFolderCatalog>());
            await coreVm.LoadCommand.ExecuteAsync(null);

            var dialog = new Views.Dialogs.CoreWorkloadsDialog
            {
                DataContext = coreVm
            };

            if (parentWindow is not null)
            {
                await dialog.ShowDialog(parentWindow);
            }
            else
            {
                dialog.Show();
            }
        }
        catch (Exception ex)
        {
            Serilog.Log.Error(ex, "Failed to open the workloads dialog of the Legacy Engine Core");
            await _dialogService.ShowMessageAsync(LegacyEngineCore.TileName,
                $"Could not open captioning models view: {ex.Message}");
        }
    }

    /// <summary>
    /// Builds the singleton "Diffusion Nexus Core" card pinned to the top of
    /// the manager. Wires only the Workloads handler — the other actions
    /// (Launch/Stop/Update/etc.) are unsupported on Core and the corresponding
    /// buttons are hidden in the view.
    /// </summary>
    private InstallerPackageCardViewModel CreateCoreCard()
    {
        var card = InstallerPackageCardViewModel.CreateCoreCard();
        card.WorkloadsRequested += OnWorkloadsRequestedAsync;
        return card;
    }

    /// <summary>
    /// Builds the static "Diffusion Nexus Engine" tile. Wires install, Features, Open Folder and Uninstall Engine. Visibility is controlled by
    /// <see cref="IsEngineTileVisible"/>.
    /// </summary>
    private InstallerPackageCardViewModel CreateEngineCard(InstallerPackage? enginePackage)
    {
        var card = InstallerPackageCardViewModel.CreateEngineCard(enginePackage);
        card.EngineInstallRequested += OnEngineInstallRequestedAsync;
        card.WorkloadsRequested += OnWorkloadsRequestedAsync;
        card.OpenFolderRequested += OnOpenFolderRequested;
        card.EngineUninstallRequested += UninstallEngineAsync;
        ContinueUpdateOn(card);
        return card;
    }

    private Task OnEngineInstallRequestedAsync(InstallerPackageCardViewModel card) => InstallEngineAsync();

    // One uninstall at a time: a second click while the first asks or deletes does nothing.
    private bool _engineUninstallRunning;

    private Services.Engine.EngineRemover CreateEngineRemover() =>
        new(_engine as Services.Engine.IManagedEngineControl, _installActivity, _unifiedLogger, _removalFileSystem);

    /// <summary>
    /// Uninstall Engine: refuses while busy, shows what goes (and the models in the user's own folders,
    /// with the choice to delete those too), stops the Engine, deletes its folder, then forgets it:
    /// settings folders inside it (by path), its row, and the Engine as ComfyUI Server.
    /// </summary>
    internal async Task UninstallEngineAsync(InstallerPackageCardViewModel card)
    {
        if (_engineUninstallRunning) return;
        _engineUninstallRunning = true;
        IDisposable? uninstallActivity = null;

        // Ends the tile's "Uninstalling..." state and releases the install-activity handle (both twice is fine).
        void EndUninstall()
        {
            uninstallActivity?.Dispose();
            card.EndEngineUninstall();
        }

        try
        {
            var remover = CreateEngineRemover();
            if (remover.BusyReason() is { } busy)
            {
                _unifiedLogger.Info(LogCategory.Installation, EngineLogSource,
                    $"Uninstall refused: the Engine is busy ({busy}). Nothing was changed.");
                await _dialogService.ShowMessageAsync(Services.Engine.EngineRemovalMessages.UninstallTitle,
                    Services.Engine.EngineRemovalMessages.Busy(busy));
                return;
            }

            var root = card.InstallationPath;

            // A corrupted row (blank, relative, a drive) is never sized, checked or deleted: the app only forgets it.
            var safeRoot = Services.Engine.EngineRemovalPlanner.IsSafeEngineRoot(root);
            var folder = safeRoot
                ? await Task.Run(() => Services.Engine.ManagedEngineLocator.Probe(root))
                : Services.Engine.EngineFolderState.Missing;
            // A folder that does not look like an Engine (a user-picked folder, a corrupted row) is never
            // deleted either: it is treated like an unsafe root.
            var notAnEngine = safeRoot && folder != Services.Engine.EngineFolderState.Missing
                && !await Task.Run(() => Services.Engine.ManagedEngineLocator.LooksLikeEngine(root));
            if (notAnEngine)
            {
                safeRoot = false;
                folder = Services.Engine.EngineFolderState.Missing;
            }
            IReadOnlyList<Services.Engine.PlannedFile> outside = [];
            Services.Engine.ModelFileTotal? unclaimed = null;
            long folderBytes = 0;
            // An Engine folder that is itself a junction or symlink loses only the link: nothing behind it is
            // sized or counted, the question says so and the user is told again after.
            var rootLink = safeRoot && folder != Services.Engine.EngineFolderState.Missing ? EngineRootLink(root) : (false, null);
            if (notAnEngine)
            {
                _unifiedLogger.Warn(LogCategory.Installation, EngineLogSource,
                    $"Uninstall: the recorded Engine folder {root} does not look like a Diffusion Nexus Engine " +
                    "(no main.py, venv, custom_nodes, comfy or ComfyUI). Nothing on disk will be touched; the app only forgets the Engine.");
            }
            else if (!safeRoot)
            {
                _unifiedLogger.Warn(LogCategory.Installation, EngineLogSource,
                    $"Uninstall: the recorded Engine folder \"{root}\" is not a folder the app can safely delete " +
                    "(blank, not a full path, or a drive). Nothing on disk will be touched; the app only forgets the Engine.");
            }
            // The nested layout (the user picked a folder; the Engine is its ComfyUI clone and venv in it):
            // only those parts and the install log go, then the folder itself only if nothing else is in it.
            var nested = safeRoot && folder != Services.Engine.EngineFolderState.Missing && !rootLink.IsLink
                && await Task.Run(() => Services.Engine.ManagedEngineLocator.IsNestedLayout(root));
            IReadOnlyList<string> engineDirectories = [root];
            IReadOnlyList<string> engineFiles = [];
            if (nested)
            {
                engineDirectories = Services.Engine.ManagedEngineLocator.NestedEngineFolders(root).Where(Directory.Exists).ToList();
                engineFiles = Services.Engine.ManagedEngineLocator.NestedEngineFiles(root).Where(File.Exists).ToList();
            }

            if (safeRoot && folder != Services.Engine.EngineFolderState.Missing)
            {
                (outside, unclaimed) = await PlanFeatureModelsAsync(root, folder);
                if (rootLink.IsLink)
                    unclaimed = null;
                else
                    folderBytes = await Task.Run(() =>
                        engineDirectories.Sum(Services.Engine.EngineRemovalPlanner.FolderSize) +
                        engineFiles.Sum(f => new FileInfo(f).Length));
            }

            _unifiedLogger.Info(LogCategory.Installation, EngineLogSource,
                $"Uninstall planned: {(nested ? $"the Engine's parts of {root} ({string.Join(", ", engineDirectories.Concat(engineFiles))})" : root)} " +
                $"({(rootLink.IsLink ? $"a link to {rootLink.Target ?? "another folder"}; only the link is removed" : Services.Engine.EngineRemovalMessages.FormatSize(folderBytes))}, {(notAnEngine ? "not an Engine folder" : safeRoot ? folder : "unsafe folder")}); " +
                $"{outside.Count} model(s) of its features sit in your own folders" +
                (unclaimed is { Count: > 0 }
                    ? $"; {unclaimed.Count} model file(s) ({Services.Engine.EngineRemovalMessages.FormatSize(unclaimed.Bytes)}) in its models folder no feature uses."
                    : "."));

            var hasOutside = outside.Count > 0;
            var message = notAnEngine
                ? Services.Engine.EngineRemovalMessages.UninstallNotAnEngine(root)
                : !safeRoot
                ? Services.Engine.EngineRemovalMessages.UninstallUnsafeFolder(root)
                : folder == Services.Engine.EngineFolderState.Missing
                    ? Services.Engine.EngineRemovalMessages.UninstallMissingFolder(root)
                    : rootLink.IsLink
                        ? Services.Engine.EngineRemovalMessages.UninstallLink(root, rootLink.Target, outside)
                        : Services.Engine.EngineRemovalMessages.Uninstall(root, folderBytes, outside, unclaimed,
                            nested ? engineDirectories.Concat(engineFiles).ToList() : null);
            var choice = Services.Engine.EngineRemovalMessages.ToChoice(
                await _dialogService.ShowOptionsAsync(Services.Engine.EngineRemovalMessages.UninstallTitle, message,
                    Services.Engine.EngineRemovalMessages.UninstallOptions(hasOutside)),
                hasOutside);
            if (choice == Services.Engine.RemovalChoice.Cancel)
            {
                _unifiedLogger.Info(LogCategory.Installation, EngineLogSource, "Uninstall cancelled. Nothing was changed.");
                return;
            }

            _unifiedLogger.Info(LogCategory.Installation, EngineLogSource, !safeRoot
                ? "Forgetting the Engine without touching its recorded folder."
                : choice == Services.Engine.RemovalChoice.Everything
                    ? "Uninstalling the Engine and the listed models in your own folders."
                    : "Uninstalling the Engine; your own model folders stay as they are.");

            // From here to the forget step the tile shows the uninstall and offers no Features, Install or
            // Uninstall, and the Features dialog refuses to open. An install that started while the question
            // was open still refuses the uninstall: checked right before the handle is taken, with no await
            // between, so the remover can skip the installs (its own handle would read as one).
            card.BeginEngineUninstall();
            if (remover.BusyReason() is { } busyNow)
            {
                EndUninstall();
                _unifiedLogger.Info(LogCategory.Installation, EngineLogSource,
                    $"Uninstall refused: the Engine is busy ({busyNow}). Nothing was changed.");
                await _dialogService.ShowMessageAsync(Services.Engine.EngineRemovalMessages.UninstallTitle,
                    Services.Engine.EngineRemovalMessages.Busy(busyNow));
                return;
            }
            uninstallActivity = _installActivity?.Begin("Diffusion Nexus Engine uninstall");

            // An unsafe root never reaches the remover: nothing is stopped, held or deleted.
            var result = new Services.Engine.EngineRemovalResult(null, []);
            if (safeRoot)
            {
                var missing = folder == Services.Engine.EngineFolderState.Missing;
                IReadOnlyList<string> files = (missing ? [] : engineFiles)
                    .Concat(choice == Services.Engine.RemovalChoice.Everything ? outside.Select(f => f.Path) : [])
                    .ToList();
                IReadOnlyList<string> directories = missing ? [] : engineDirectories;
                result = await remover.RemoveAsync(directories, files, engineRoot: root, installActivityHeldByCaller: true);
            }

            // A failure inside what the uninstall deletes as the Engine (not a model in the user's own folder).
            bool IsEnginePart(string path) => (nested ? engineDirectories.Concat(engineFiles) : [root]).Any(part => FolderPathMatch.Contains(part, path));

            // Nested layout: the folder itself goes only when nothing but the Engine was in it.
            var leftInRoot = 0;
            var rootDeleted = !nested;
            if (nested && !result.WasBusy && !result.Failed.Any(f => IsEnginePart(f.Path)))
            {
                try
                {
                    leftInRoot = Directory.Exists(root) ? Directory.EnumerateFileSystemEntries(root).Count() : 0;
                    if (leftInRoot == 0 && Directory.Exists(root)) Directory.Delete(root, recursive: false);
                    rootDeleted = leftInRoot == 0;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    _unifiedLogger.Warn(LogCategory.Installation, EngineLogSource, $"The emptied Engine folder {root} could not be deleted: {ex.Message}");
                }
                _unifiedLogger.Info(LogCategory.Installation, EngineLogSource, rootDeleted
                    ? $"Deleted the emptied Engine folder {root}."
                    : $"Left in {root}: {leftInRoot} other item(s) that are not part of the Engine.");
            }

            if (result.WasBusy)
            {
                EndUninstall();
                await _dialogService.ShowMessageAsync(Services.Engine.EngineRemovalMessages.UninstallTitle,
                    Services.Engine.EngineRemovalMessages.Busy(result.BusyReason!));
                return;
            }

            // Anything of the Engine folder left: keep the row so Uninstall stays on the tile for another try.
            // A file outside it (a model in the user's own folder) that could not go does not keep the row.
            if (result.Failed.Any(f => IsEnginePart(f.Path)))
            {
                _unifiedLogger.Warn(LogCategory.Installation, EngineLogSource,
                    "The Engine was not fully uninstalled; it stays registered so Uninstall Engine can be tried again.");
                EndUninstall();
                card.ApplyEngineFolder(await Task.Run(() => Services.Engine.ManagedEngineLocator.Probe(root)));
                _eventAggregator.PublishEngineChanged(new EngineChangedEventArgs());
                await _dialogService.ShowMessageAsync(Services.Engine.EngineRemovalMessages.UninstallTitle,
                    Services.Engine.EngineRemovalMessages.Failures(
                        "The Diffusion Nexus Engine was not fully uninstalled. Close the programs that use these files, then choose Uninstall Engine again.",
                        result.Failed));
                return;
            }

            // Settings folders are forgotten only inside what was deleted.
            IReadOnlyList<string> swept = notAnEngine ? []
                : nested ? [.. Services.Engine.ManagedEngineLocator.NestedEngineFolders(root), .. rootDeleted ? new[] { root } : []]
                : [root];
            await ForgetEngineAsync(swept);

            var index = InstallerCards.IndexOf(card);
            if (index >= 0) InstallerCards[index] = CreateEngineCard(null);
            EndUninstall();
            _eventAggregator.PublishInstallerPackagesChanged(new InstallerPackagesChangedEventArgs());
            _eventAggregator.PublishEngineChanged(new EngineChangedEventArgs());

            var done = "The Diffusion Nexus Engine was uninstalled.";
            if (rootLink.IsLink)
            {
                done = Services.Engine.EngineRemovalMessages.UninstalledLinkOnly(root, rootLink.Target);
                _unifiedLogger.Info(LogCategory.Installation, EngineLogSource, done);
            }

            if (leftInRoot > 0)
                done += "\n\n" + Services.Engine.EngineRemovalMessages.LeftInFolder(root, leftInRoot);

            if (result.Failed.Count > 0)
                await _dialogService.ShowMessageAsync(Services.Engine.EngineRemovalMessages.UninstallTitle,
                    Services.Engine.EngineRemovalMessages.Failures(done, result.Failed));
            else if (rootLink.IsLink || leftInRoot > 0)
                await _dialogService.ShowMessageAsync(Services.Engine.EngineRemovalMessages.UninstallTitle, done);
        }
        catch (Exception ex)
        {
            Serilog.Log.Error(ex, "Engine uninstall failed");
            _unifiedLogger.Error(LogCategory.Installation, EngineLogSource, $"Uninstall failed: {ex.Message}", ex);
            EndUninstall();
            await ShowEngineFolderAsItIsAsync(card);
            await _dialogService.ShowMessageAsync("Error", $"Uninstalling the Engine failed: {ex.Message}");
        }
        finally
        {
            EndUninstall();
            _engineUninstallRunning = false;
        }
    }

    /// <summary>
    /// The models of the Engine's present features that sit in the user's own folders, and the model
    /// files in the Engine's models folder that no feature declares. A check that fails (corrupt catalog,
    /// checker error) falls through to no outside models and unknown (null) unclaimed ones: the uninstall
    /// still runs. The unclaimed ones are also unknown when the catalog lacks a feature's workload.
    /// </summary>
    private async Task<(IReadOnlyList<Services.Engine.PlannedFile> Outside, Services.Engine.ModelFileTotal? Unclaimed)> PlanFeatureModelsAsync(
        string root, Services.Engine.EngineFolderState folder)
    {
        if (folder != Services.Engine.EngineFolderState.Installed) return ([], null);
        try
        {
            // The disk check is synchronous file I/O over every feature and folder: off the UI thread.
            var checks = await Task.Run(() => Services.Engine.EngineFeatureChecks.LoadAsync(_catalog, _checkerService, root, CancellationToken.None));

            // A feature the catalog does not describe has unknown files: counting the model files no
            // feature uses would count its files too, so that count is left unknown.
            var unknown = checks.Where(c => !c.IsComplete).Select(c => c.DisplayName).ToList();
            if (unknown.Count > 0)
                _unifiedLogger.Warn(LogCategory.Installation, EngineLogSource,
                    $"The catalog has no description of {string.Join(", ", unknown)}; the model files no Engine feature uses are not counted.");

            return await Task.Run(() => (
                Services.Engine.EngineRemovalPlanner.PlanUninstallOutsideModels(root, checks),
                unknown.Count > 0
                    ? null
                    : Services.Engine.EngineRemovalPlanner.PlanUninstallUnclaimedModels(root, checks)));
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "Engine uninstall: feature check failed");
            _unifiedLogger.Warn(LogCategory.Installation, EngineLogSource,
                $"Could not check which models the Engine's features use: {ex.Message}; uninstalling the Engine folder only.");
            return ([], null);
        }
    }

    /// <summary>
    /// Whether the Engine folder is itself a junction or symlink, and the folder it points to (null when
    /// that cannot be read). Unreadable attributes count as no link: the remover checks again.
    /// </summary>
    private static (bool IsLink, string? Target) EngineRootLink(string root)
    {
        try
        {
            var info = new DirectoryInfo(Path.TrimEndingDirectorySeparator(root));
            if (!info.Attributes.HasFlag(FileAttributes.ReparsePoint)) return (false, null);
            try { return (true, info.ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? info.LinkTarget); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return (true, null); }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return (false, null);
        }
    }

    /// <summary>
    /// After an uninstall that failed partway (the folder may already be gone), shows the tile what the
    /// disk holds now. Best effort: a failure here must not hide the original error.
    /// </summary>
    private async Task ShowEngineFolderAsItIsAsync(InstallerPackageCardViewModel card)
    {
        try
        {
            var path = card.InstallationPath;
            card.ApplyEngineFolder(await Task.Run(() => Services.Engine.ManagedEngineLocator.Probe(path)));
            _eventAggregator.PublishEngineChanged(new EngineChangedEventArgs());
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "Engine uninstall: could not re-check the Engine folder");
        }
    }

    /// <summary>
    /// Drops what pointed at the Engine: settings folders whose path lies inside it (by path: an old
    /// startup backfill linked the user's own libraries to the Engine row), the app-managed row(s), and
    /// the Engine as ComfyUI Server (switched to the custom URL, which keeps its saved address). Only the
    /// <paramref name="sweptFolders"/> are swept: the whole Engine folder in the direct layout, only the
    /// deleted ComfyUI clone and venv in the nested one (the folder itself only when it was deleted), none
    /// for a folder that did not look like an Engine. A folder that is not a safe Engine folder (blank,
    /// relative, a drive) never sweeps anything.
    /// </summary>
    private async Task ForgetEngineAsync(IReadOnlyList<string> sweptFolders)
    {
        var (unitOfWork, owned) = RentUnitOfWork();
        try
        {
            var settings = await unitOfWork.AppSettings.GetSettingsWithIncludesAsync();
            var removed = 0;
            var swept = sweptFolders.Where(Services.Engine.EngineRemovalPlanner.IsSafeEngineRoot).ToList();
            bool Inside(string? path) => swept.Any(folder => FolderPathMatch.Contains(folder, path));
            foreach (var row in settings.BaseModelFolders.Where(f => Inside(f.FolderPath)).ToList())
            { unitOfWork.AppSettings.RemoveBaseModelFolder(row); removed++; }
            foreach (var row in settings.ImageGalleries.Where(g => Inside(g.FolderPath)).ToList())
            { unitOfWork.AppSettings.RemoveImageGallery(row); removed++; }
            foreach (var row in settings.LoraSources.Where(s => Inside(s.FolderPath)).ToList())
            { unitOfWork.AppSettings.RemoveLoraSource(row); removed++; }

            var switched = settings.ComfyUiServerMode == ComfyUiServerMode.Engine;
            if (switched) settings.ComfyUiServerMode = ComfyUiServerMode.CustomUrl;

            foreach (var package in (await unitOfWork.InstallerPackages.GetAllAsync()).Where(p => p.IsAppManaged).ToList())
                unitOfWork.InstallerPackages.Remove(package);

            await unitOfWork.SaveChangesAsync();

            _unifiedLogger.Info(LogCategory.Installation, EngineLogSource,
                $"Engine uninstalled: forgot {removed} settings folder(s) inside it" +
                (switched ? "; ComfyUI Server switched to the custom URL." : "."));
            if (removed > 0 || switched)
                _eventAggregator.PublishSettingsSaved(new SettingsSavedEventArgs());
        }
        finally
        {
            if (owned) unitOfWork.Dispose();
        }
    }

    private const string EngineLogSource = "Diffusion Nexus Engine";

    // Counts Engine installs, so progress posted by a finished install never writes the next one's tile.
    private int _engineInstallGeneration;

    // An Engine install-log line into the Unified Console. Errors the SDK reports (Error, Critical)
    // count as errors there; everything else is Info. Not Warning: the SDK reports every stderr line
    // as Warning, and git and pip write ordinary progress there, so a clean install would count
    // dozens of warnings. Not Debug: the console hides it by default, and the "Executing: ..."
    // command is what names a step that hangs.
    private void LogEngineInstallEntry(DiffusionNexus.Installer.SDK.Services.InstallLogEntry entry)
    {
        if (entry.Level is SdkLogLevel.Error or SdkLogLevel.Critical)
            _unifiedLogger.Error(LogCategory.Installation, EngineLogSource, entry.Message);
        else
            _unifiedLogger.Info(LogCategory.Installation, EngineLogSource, entry.Message);
    }

    // Commands (Debug) and verbose detail (Trace) stay in the console; the rest may show on the tile.
    private static bool ShowsOnEngineTile(SdkLogLevel level) =>
        level is not (SdkLogLevel.Debug or SdkLogLevel.Trace);

    // One step after a successful Engine install. The engine is installed and its row saved by then,
    // so a step that throws is logged as a warning, never reported as a failed install, and the
    // steps after it still run.
    private async Task RunEngineFollowUpAsync(string what, Func<Task> step)
    {
        try
        {
            await step();
        }
        catch (Exception ex)
        {
            LogEngineFollowUpFailure(what, ex);
        }
    }

    private void RunEngineFollowUp(string what, Action step)
    {
        try
        {
            step();
        }
        catch (Exception ex)
        {
            LogEngineFollowUpFailure(what, ex);
        }
    }

    private void LogEngineFollowUpFailure(string what, Exception ex)
    {
        Serilog.Log.Warning(ex, "Diffusion Nexus Engine installed, but could not {What}", what);
        _unifiedLogger.Warn(LogCategory.Installation, EngineLogSource,
            $"Engine installed, but could not {what}: {ex.Message}");
    }

    private static readonly char[] LineBreaks = ['\n', '\r'];

    // One line of a log message for the tile: the newest, i.e. the last non-blank piece between line
    // breaks. A traceback ends with the error, batched output with the latest step, and git and pip
    // redraw progress in place with carriage returns. Scans backwards: batched pip output can be
    // large, and this runs on the UI thread for every entry. Null when the message is blank.
    private static string? ActivityLine(string? message)
    {
        if (string.IsNullOrEmpty(message)) return null;
        var end = message.Length;
        while (end > 0)
        {
            var start = message.LastIndexOfAny(LineBreaks, end - 1) + 1;
            var piece = message.AsSpan(start, end - start).Trim();
            if (!piece.IsEmpty) return piece.ToString();
            end = start - 1;
        }
        return null;
    }

    /// <summary>
    /// Installs the base engine: asks for a target folder, runs the SDK install with all content
    /// excluded, and on success records it as an app-managed ComfyUI installation. Progress goes
    /// to the Unified Console so a stalled install shows its last successful step.
    /// </summary>
    public async Task InstallEngineAsync()
    {
        var card = InstallerCards.FirstOrDefault(c => c.IsEngine);
        if (card is null || _engineInstaller is null) return;

        // Guards re-entrancy: a second Install click routed through a stale card reference (or a
        // freshly-built one, if the reload guard in OnIsEngineTileVisibleChanged were ever
        // bypassed) must never start a second SDK install writing into the same folder while one
        // is already running. Set before the folder dialog so it also covers the window while
        // that's up, and cleared unconditionally in the outer finally below — every exit path
        // from here on, cancelled pick, thrown exception, or a completed install, reaches it.
        if (_isEngineInstallInFlight) return;
        _isEngineInstallInFlight = true;
        var visibilityAtStart = IsEngineTileVisible;
        // Begun when the install itself starts (not during the folder pick); ended by both finallys below.
        IDisposable? engineRunning = null;

        // Outer try/finally guarantees the in-flight flag is cleared on every exit from here
        // on, including an exception from the folder picker itself — ShowOpenFolderDialogAsync
        // sat outside any try/finally before this fix, so a throw there left the flag stuck for
        // the rest of the session: every later Install click became a silent no-op, and the
        // Canvas visibility toggle stopped reloading the card list (OnIsEngineTileVisibleChanged
        // also honors this flag).
        try
        {
            var folder = await _dialogService.ShowOpenFolderDialogAsync(
                $"Choose where to install the Diffusion Nexus Engine (default: {Services.Engine.ManagedEngineLocator.DefaultInstallRoot})");

            if (string.IsNullOrWhiteSpace(folder))
            {
                return;
            }

            UnifiedConsolePanelRequested?.Invoke(this, EventArgs.Empty);

            // Progress<T> posts its callbacks, so a report queued as the SDK returned can land after the
            // install ended, or during the next one: it still reaches the console, but only the install
            // that sent it, while it runs, writes the tile.
            var generation = ++_engineInstallGeneration;
            bool WritesTile() => generation == _engineInstallGeneration && card.IsEngineInstalling;

            // The full log goes to the Unified Console (opened above), errors as errors. On
            // the tile, raw lines replaced the step and pip's package lists flooded it (#609): the tile
            // keeps the step and shows one line of the latest output, so a long step still looks alive.
            // A blank line (pip and git write some to stderr) keeps the line that is there.
            var logProgress = new Progress<DiffusionNexus.Installer.SDK.Services.InstallLogEntry>(entry =>
            {
                LogEngineInstallEntry(entry);
                if (WritesTile() && ShowsOnEngineTile(entry.Level) && ActivityLine(entry.Message) is { } line)
                    card.EngineActivity = line;
            });

            var lastStep = -1;
            var stepProgress = new Progress<DiffusionNexus.Installer.SDK.Services.InstallationProgress>(p =>
            {
                if (!WritesTile()) return;
                // The previous step's last line says nothing about this one.
                if (p.StepIndex != lastStep) card.EngineActivity = null;
                lastStep = p.StepIndex;
                card.EngineProgressPercent = p.ProgressPercentage;
                card.EngineStatusMessage = $"[{p.StepIndex + 1}/{p.TotalSteps}] {p.Message}";
            });

            // Shown once the tile has ended the install: a failure dialog must not open over a tile
            // that still says "Installing...".
            string? failureToReport = null;
            string? failureMessage = null;
            string? installedPath = null;

            try
            {
                // Inside the try: whatever throws from here on, the finally ends the install on the
                // tile, so it can never stay on "Installing..." with Install hidden.
                card.BeginEngineInstall(folder);
                engineRunning = _installActivity?.Begin("Diffusion Nexus Engine");
                _unifiedLogger.Info(LogCategory.Installation, EngineLogSource,
                    $"Starting base engine install into {folder}.");

                var sharedRoots = await ResolveSharedModelRootsAsync();

                var outcome = await _engineInstaller.InstallBaseEngineAsync(
                    new Services.Engine.EngineInstallRequest(folder, sharedRoots),
                    logProgress, stepProgress, CancellationToken.None);

                if (outcome.IsSuccess)
                {
                    // Reuse the existing app-managed row instead of always appending. A stale row
                    // (folder gone) is exactly what put the tile back in front of the user with an
                    // Install button in the first place — unconditionally adding a second IsAppManaged
                    // row here would leave the stale one as the older, first-returned row for both
                    // this tile's own load path and the Canvas engine-root resolver in App.axaml.cs
                    // (both do a plain FirstOrDefault(p => p.IsAppManaged)), so the successful
                    // reinstall would still look and behave like a dead install. Updating the row in
                    // place (rather than removing + re-adding) also preserves its Id, so any settings
                    // that ever get FK-linked to it (galleries, base model folders — see the ordinary
                    // Remove flow above for what that can include) stay attached instead of being
                    // orphaned by a delete.
                    var appManagedRows = (await _unitOfWork.InstallerPackages.GetAllAsync())
                        .Where(p => p.IsAppManaged)
                        .ToList();

                    var package = appManagedRows.FirstOrDefault();
                    if (package is null)
                    {
                        package = new InstallerPackage
                        {
                            Name = "Diffusion Nexus Engine",
                            InstallationPath = outcome.RepositoryPath ?? folder,
                            Type = InstallerType.ComfyUI,
                            ExecutablePath = null,
                            Arguments = string.Empty,
                            IsAppManaged = true,
                            CreatedAt = DateTimeOffset.UtcNow
                        };
                        await _unitOfWork.InstallerPackages.AddAsync(package);
                    }
                    else
                    {
                        package.Name = "Diffusion Nexus Engine";
                        package.InstallationPath = outcome.RepositoryPath ?? folder;
                        package.Type = InstallerType.ComfyUI;
                        package.ExecutablePath = null;
                        package.Arguments = string.Empty;
                        package.IsAppManaged = true;
                        package.CreatedAt = DateTimeOffset.UtcNow;
                        _unitOfWork.InstallerPackages.Update(package);

                        // Defensive: a pre-fix build could already have left more than one
                        // app-managed row behind. Converge on exactly one going forward.
                        foreach (var duplicate in appManagedRows.Skip(1))
                            _unitOfWork.InstallerPackages.Remove(duplicate);
                    }

                    await _unitOfWork.SaveChangesAsync();

                    installedPath = package.InstallationPath;
                    _unifiedLogger.Info(LogCategory.Installation, EngineLogSource,
                        $"Engine installed at {package.InstallationPath}.");

                    // The SDK's installer can only declare one shared library (its ModelBaseFolder
                    // option holds a single path), so rewrite the engine's extra_model_paths.yaml
                    // with every registered folder now that the install is on disk.
                    if (_engineModelPaths is not null)
                    {
                        await RunEngineFollowUpAsync("wire the shared model folders", async () =>
                        {
                            var sync = await _engineModelPaths.SyncAsync(package.InstallationPath);
                            DiffusionNexus.UI.Services.Engine.EngineModelFoldersChanged.RequestRestartIfWritten(sync, _engine, _unifiedLogger);
                            _unifiedLogger.Info(LogCategory.Installation, EngineLogSource,
                                sync.Roots.Count > 0
                                    ? $"Engine reads {sync.Roots.Count} model folder(s): {string.Join(" | ", sync.Roots)}"
                                    : $"No shared model folders were wired into the engine ({sync.SkipReason ?? "none registered"}); " +
                                      "it will only use its own models folder.");
                        });
                    }

                    // Its models folder, where feature downloads land, is a Base Model Folder from the
                    // start: Settings shows it and the app's model features read it without a restart.
                    if (_baseModelFolderRegistrar is not null)
                    {
                        var registeredPackage = package;
                        await RunEngineFollowUpAsync("register the Engine's models folder", async () =>
                        {
                            var modelsFolder = Services.Engine.ManagedEngineLocator.ModelsFolder(registeredPackage.InstallationPath);
                            Directory.CreateDirectory(modelsFolder);
                            if (await _baseModelFolderRegistrar.EnsureRegisteredAsync([registeredPackage]) > 0)
                            {
                                _unifiedLogger.Info(LogCategory.Installation, EngineLogSource,
                                    $"Registered the Engine's models folder as a Base Model Folder: {modelsFolder}");
                                _eventAggregator.PublishSettingsSaved(new SettingsSavedEventArgs());
                            }
                            else
                            {
                                _unifiedLogger.Info(LogCategory.Installation, EngineLogSource,
                                    "The Engine's models folder was already registered.");
                            }
                        });
                    }

                    RunEngineFollowUp("announce the new installation",
                        () => _eventAggregator.PublishInstallerPackagesChanged(new InstallerPackagesChangedEventArgs()));
                    // Settings' Engine status line and the editor's readiness lines re-check on this.
                    RunEngineFollowUp("tell Settings and the editor",
                        () => _eventAggregator.PublishEngineChanged(new EngineChangedEventArgs()));
                }
                else if (outcome.IsCancelled)
                {
                    _unifiedLogger.Info(LogCategory.Installation, EngineLogSource,
                        "Engine install cancelled by the user. Nothing was registered.");
                }
                else
                {
                    _unifiedLogger.Error(LogCategory.Installation, EngineLogSource,
                        $"Engine install failed: {outcome.Message}");
                    failureToReport = outcome.Message;
                }
            }
            catch (Exception ex)
            {
                Serilog.Log.Error(ex, "Diffusion Nexus Engine install failed");
                _unifiedLogger.Error(LogCategory.Installation, EngineLogSource,
                    $"Engine install failed: {ex.Message}", ex);
                failureMessage = ex.Message;
            }
            finally
            {
                // Nothing installed: the row's folder may have changed (the install may have written
                // into it), so read it again the way a reload would, off the UI thread (a sleeping
                // drive must not freeze the window), and before the tile ends the install: Install
                // comes back then, and a click must meet the folder as it is now.
                if (installedPath is null && card.HasEngineRow)
                {
                    try
                    {
                        var rowFolder = card.InstallationPath;
                        card.ApplyEngineFolder(await Task.Run(() => Services.Engine.ManagedEngineLocator.Probe(rowFolder)));
                    }
                    catch (Exception ex)
                    {
                        Serilog.Log.Warning(ex, "Could not read the Engine folder again after a failed install");
                    }
                }

                card.EndEngineInstall(installedPath);
                engineRunning?.Dispose();
            }

            // The install is over by now, so a dialog that cannot open is logged, never thrown.
            try
            {
                if (failureToReport is not null)
                {
                    // A genuine failure (not a cancel) is worth reporting — offer the existing
                    // feedback dialog instead of leaving the user with a dead end.
                    var report = await _dialogService.ShowConfirmAsync("Engine install failed",
                        $"{failureToReport}\n\nSend a report so this can be fixed?");
                    if (report)
                        await _dialogService.ShowFeedbackDialogAsync();
                }
                else if (failureMessage is not null)
                {
                    await _dialogService.ShowMessageAsync("Engine install failed", failureMessage);
                }
            }
            catch (Exception ex)
            {
                Serilog.Log.Error(ex, "Could not show the Engine install failure");
                _unifiedLogger.Error(LogCategory.Installation, EngineLogSource,
                    $"Could not show the install failure: {ex.Message}", ex);
            }

            // Asked once the tile shows the finished install, like the failure dialog above.
            if (installedPath is not null)
                await RunEngineFollowUpAsync("offer the Engine as the Server", OfferEngineAsServerAsync);
        }
        finally
        {
            _isEngineInstallInFlight = false;
            engineRunning?.Dispose();

            // The visibility switch may have moved while we were installing — its own reload was
            // suppressed in OnIsEngineTileVisibleChanged to avoid detaching `card` mid-install.
            // Catch up now, after the tile has shown how the install ended, whatever threw.
            if (IsEngineTileVisible != visibilityAtStart)
                _ = LoadInstallationsCommand.ExecuteAsync(null);
        }
    }

    internal const string EngineOfferTitle = "Use the Diffusion Nexus Engine?";

    internal const string EngineOfferMessage =
        "The Diffusion Nexus Engine is installed. Use it from now on?\n\n" +
        "Inpaint, Outpaint (also with Vision) and Batch Upscale will run on it instead of your own ComfyUI. " +
        "Each one needs its feature installed on the Engine first: Installer Manager → Diffusion Nexus Engine → Features.\n\n" +
        "You can change this any time in Settings → ComfyUI Server.";

    internal const string KeepMyComfyUiOption = "Keep my ComfyUI";
    internal const string UseTheEngineOption = "Use the Engine";

    /// <summary>
    /// After a successful Engine install, asks whether the Server setting should move to the Engine
    /// (#612). Not asked when it already is the Engine: a fresh database starts there, and no settings
    /// row reads as the Engine too. "Use the Engine" saves the setting and publishes
    /// <see cref="SettingsSavedEventArgs"/>, as a save in Settings does, so open panels re-check.
    /// </summary>
    private async Task OfferEngineAsServerAsync()
    {
        var (unitOfWork, owned) = RentUnitOfWork();
        try
        {
            // One read: the row the answer is saved to. The dialog is modal, so nothing in the app writes
            // the settings while it is open.
            var settings = await unitOfWork.AppSettings.GetSettingsAsync();
            if (settings is null || settings.ComfyUiServerMode == ComfyUiServerMode.Engine) return;

            // The dialog's last option is the primary one. Closing it keeps the setting.
            var choice = await _dialogService.ShowOptionsAsync(
                EngineOfferTitle, EngineOfferMessage, KeepMyComfyUiOption, UseTheEngineOption);
            if (choice != 1)
            {
                _unifiedLogger.Info(LogCategory.Installation, EngineLogSource,
                    "Kept your own ComfyUI as the Server. Change it any time in Settings → ComfyUI Server.");
                return;
            }

            settings.ComfyUiServerMode = ComfyUiServerMode.Engine;
            await unitOfWork.SaveChangesAsync();

            _unifiedLogger.Info(LogCategory.Installation, EngineLogSource,
                "Server set to the Diffusion Nexus Engine: Inpaint, Outpaint (also with Vision) and Batch Upscale run on it now.");
            _eventAggregator.PublishSettingsSaved(new SettingsSavedEventArgs());
        }
        finally
        {
            if (owned) unitOfWork.Dispose();
        }
    }

    /// <summary>
    /// Model libraries the engine should read instead of duplicating. Uses the registered base
    /// model folders when available; an empty list simply means the engine keeps models locally.
    /// The starred default folder (if any) is ordered first, since the SDK installer feeds
    /// <c>SharedModelRoots.FirstOrDefault()</c> into the engine's model base folder.
    /// </summary>
    private async Task<IReadOnlyList<string>> ResolveSharedModelRootsAsync()
    {
        try
        {
            var settings = await _unitOfWork.AppSettings.GetSettingsWithIncludesAsync();
            return settings?.BaseModelFolders
                .Where(f => f.IsEnabled && !string.IsNullOrWhiteSpace(f.FolderPath))
                .OrderByDescending(f => f.IsDefault)
                .ThenBy(f => f.Order)
                .Select(f => f.FolderPath)
                .ToList() ?? [];
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "Could not resolve shared model roots for the engine install.");
            return [];
        }
    }

    private void OnOpenFolderRequested(InstallerPackageCardViewModel card)
    {
        if (!Directory.Exists(card.InstallationPath))
        {
            Serilog.Log.Warning("Installation folder not found: {Path}", card.InstallationPath);
            return;
        }

        try
        {
            // TODO: Linux Implementation - use xdg-open on Linux
            Process.Start(new ProcessStartInfo
            {
                FileName = card.InstallationPath,
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            Serilog.Log.Error(ex, "Failed to open folder {Path}", card.InstallationPath);
        }
    }

    internal async Task OnUpdateRequestedAsync(InstallerPackageCardViewModel card)
    {
        var service = _updateServices.FirstOrDefault(s => s.SupportedTypes.Contains(card.Type));
        if (service is null)
        {
            await _dialogService.ShowMessageAsync("Not Supported", "Update is not supported for this installer type.");
            return;
        }

        // Two updates must never work on one environment at once. Asked before anything else, because the
        // steps before the update itself can take a while. By folder too: a toolkit can be added by its
        // own folder and by the one around it.
        if (_runningUpdates.FirstOrDefault(u => u.Concerns(card)) is { } running)
        {
            _unifiedLogger.Info(LogCategory.Installation, card.Name,
                $"Update not started: {running.Card.Name} is already being updated.");
            await _dialogService.ShowMessageAsync("Update already running",
                $"{running.Card.Name} is already being updated. Follow it in the Unified Console.");
            return;
        }

        var update = new RunningUpdate(card);
        _runningUpdates.Add(update);
        try
        {
            await RunUpdateAsync(service, update);
        }
        finally
        {
            _runningUpdates.Remove(update);
        }
    }

    private Task ShowWaitForUpdateAsync(string title, RunningUpdate running) =>
        _dialogService.ShowMessageAsync(title,
            $"{running.Card.Name} is being updated. Try again when that is done. Follow it in the Unified Console.");

    // The updates that were asked for and are not over yet. UI thread only.
    private readonly List<RunningUpdate> _runningUpdates = [];

    /// <summary>One update, with the card that shows it now: a reloaded list has new cards.</summary>
    private sealed class RunningUpdate(InstallerPackageCardViewModel card)
    {
        public InstallerPackageCardViewModel Card { get; set; } = card;

        /// <summary>The folder it changes, also when the path of the package is edited meanwhile.</summary>
        public string Folder { get; } = card.InstallationPath;

        public bool Concerns(InstallerPackageCardViewModel other) =>
            other.Id == Card.Id
            || FolderPathMatch.Contains(Folder, other.InstallationPath)
            || FolderPathMatch.Contains(other.InstallationPath, Folder);

        /// <summary>
        /// Whether the other one starts from the files this update changes. Another app in a folder
        /// around or inside it does not: it has an environment of its own.
        /// </summary>
        public bool IsSameInstallation(InstallerPackageCardViewModel other) =>
            Concerns(other) && (other.Type == Card.Type || FolderPathMatch.AreSame(Folder, other.InstallationPath));
    }

    // A card made while its package is updated shows that update from now on, and its end.
    private void ContinueUpdateOn(InstallerPackageCardViewModel card)
    {
        if (_runningUpdates.FirstOrDefault(u => u.Card.Id == card.Id) is not { } update) return;

        card.IsUpdateAvailable = update.Card.IsUpdateAvailable;
        card.UpdateStatusMessage = update.Card.UpdateStatusMessage;
        card.IsUpdating = update.Card.IsUpdating;
        update.Card = card;
    }

    private async Task RunUpdateAsync(IInstallerUpdateService service, RunningUpdate update)
    {
        // The Engine is not updated under itself: the console's Stop asks first while a generation
        // runs on it, which an update here could not. Checked before the confirmation below, so an
        // update that cannot run asks nothing first.
        if (update.Card.IsEngine && EngineInUse())
        {
            await ShowEngineBusyForUpdateAsync();
            return;
        }

        // Some updates are not a plain move forward (ComfyUI on the Manager's stable channel
        // switches BACK to the newest release and may set the database aside). The badge may
        // also be stale, so ask the service now and get the user's agreement to its exact text.
        if (!await ConfirmUpdateIfNeededAsync(service, update.Card))
            return;

        // No start of the Engine from the folder this update changes, whoever asks (the Canvas, a
        // feature). Granted only with nothing running or booting from it; released as soon as the
        // update itself ends, not when its result dialog closes.
        using var maintenance = new ReleaseOnce(update.Card.IsEngine && _engine is not null ? await _engine.TryBeginMaintenanceAsync() : null);
        if (update.Card.IsEngine && _engine is not null && !maintenance.Holds)
        {
            await ShowEngineBusyForUpdateAsync();
            return;
        }

        // Auto-stop the running instance before updating, also one that was started from another entry
        // of the same installation: it holds the same files.
        var runningCards = InstallerCards
            .Where(c => c.Id != update.Card.Id && !c.IsEngine && update.IsSameInstallation(c))
            .Prepend(update.Card)
            .Where(c => c.IsRunning)
            .ToList();
        foreach (var card in runningCards)
        {
            _unifiedLogger.Info(LogCategory.Installation, card.Name, "Stopping running instance before update...");
            await _processManager.StopAsync(card.Id);
        }

        // Brief wait to let the process exit cleanly
        if (runningCards.Count > 0)
            await Task.Delay(1000);

        // Open the unified console panel so the user can follow progress
        UnifiedConsolePanelRequested?.Invoke(this, EventArgs.Empty);

        update.Card.IsUpdating = true;
        update.Card.UpdateStatusMessage = "Starting update...";
        _unifiedLogger.Info(LogCategory.Installation, update.Card.Name, "Starting update...");

        // Notify subscribers (e.g., Unified Console tabs) that update has started
        InstallerUpdateStateChanged?.Invoke(this, new InstallerUpdateStateEventArgs(
            update.Card.Id, IsUpdating: true, IsUpdateAvailable: update.Card.IsUpdateAvailable, UpdateSummary: null));

        var progress = new Progress<string>(msg =>
        {
            update.Card.UpdateStatusMessage = msg;
            _unifiedLogger.Info(LogCategory.Installation, update.Card.Name, msg);
        });

        // Right before the try whose finally ends it: nothing between Begin and the try can throw, so the
        // catalog apply is never held by an update that is not running (#618 review).
        var updateRunning = _installActivity?.Begin(update.Card.Name);
        try
        {
            UpdateResult result;
            try
            {
                result = await service.UpdateAsync(update.Folder, progress);
            }
            finally
            {
                maintenance.Dispose();
            }

            if (result.IsUpToDate)
                update.Card.IsUpdateAvailable = false;

            await SaveUpdatedVersionAsync(update, result);

            if (result.Success)
            {
                _unifiedLogger.Info(LogCategory.Installation, update.Card.Name,
                    $"Update complete: {result.Message}");

                // Notify subscribers BEFORE the dialog so the Unified Console tabs
                // update immediately instead of waiting for the user to dismiss it.
                InstallerUpdateStateChanged?.Invoke(this, new InstallerUpdateStateEventArgs(
                    update.Card.Id, IsUpdating: false, IsUpdateAvailable: false, UpdateSummary: "Up to date"));

                await _dialogService.ShowMessageAsync("Update Complete", result.Message);
            }
            else
            {
                _unifiedLogger.Error(LogCategory.Installation, update.Card.Name,
                    $"Update failed: {result.Message}");

                // Notify subscribers BEFORE the dialog
                InstallerUpdateStateChanged?.Invoke(this, new InstallerUpdateStateEventArgs(
                    update.Card.Id, IsUpdating: false, IsUpdateAvailable: update.Card.IsUpdateAvailable, UpdateSummary: null));

                await _dialogService.ShowMessageAsync("Update Failed", result.Message);
            }
        }
        catch (Exception ex)
        {
            Serilog.Log.Error(ex, "Failed to update installation {Name}", update.Card.Name);
            _unifiedLogger.Error(LogCategory.Installation, update.Card.Name,
                $"Update error: {ex.Message}", ex);

            // Notify subscribers BEFORE the dialog
            InstallerUpdateStateChanged?.Invoke(this, new InstallerUpdateStateEventArgs(
                update.Card.Id, IsUpdating: false, IsUpdateAvailable: update.Card.IsUpdateAvailable, UpdateSummary: null));

            await _dialogService.ShowMessageAsync("Error", $"Update failed: {ex.Message}");
        }
        finally
        {
            update.Card.IsUpdating = false;
            update.Card.UpdateStatusMessage = null;
            updateRunning?.Dispose();

            // Safety net: always ensure subscribers know updating has stopped,
            // even if an earlier notification was missed.
            InstallerUpdateStateChanged?.Invoke(this, new InstallerUpdateStateEventArgs(
                update.Card.Id, IsUpdating: false, IsUpdateAvailable: update.Card.IsUpdateAvailable, UpdateSummary: null));
        }
    }

    /// <summary>
    /// Persists the new version, also when the update failed after the code had moved (#689). When that
    /// fails it is only logged: the user has to see how the update itself ended.
    /// </summary>
    private async Task SaveUpdatedVersionAsync(RunningUpdate update, UpdateResult result)
    {
        if (result.NewHash is null) return;

        try
        {
            var entity = await _unitOfWork.InstallerPackages.GetByIdAsync(update.Card.Id);
            if (entity is null) return;

            // Update the card's version display
            var branch = string.IsNullOrWhiteSpace(entity.Branch) ? null : entity.Branch;
            update.Card.VersionDisplay = branch is not null ? $"{branch}@{result.NewHash}" : result.NewHash;

            entity.Version = result.NewHash;
            if (result.IsUpToDate)
                entity.IsUpdateAvailable = false;
            await _unitOfWork.SaveChangesAsync();
        }
        catch (Exception ex)
        {
            Serilog.Log.Error(ex, "Failed to save the new version of {Name}", update.Card.Name);
            _unifiedLogger.Warn(LogCategory.Installation, update.Card.Name,
                $"The new version {result.NewHash} could not be saved: {ex.Message}");
        }
    }

    // Running, or booting a start (no URL yet): an engine whose host can tell says so; otherwise its URL.
    private bool EngineInUse() => _engine is Services.Engine.IManagedEngineControl control
        ? control.IsRunning || control.IsStarting
        : _engine?.BaseUrl is not null;

    private Task ShowEngineBusyForUpdateAsync() => _dialogService.ShowMessageAsync(
        "Diffusion Nexus Engine is in use",
        "Stop the Engine before updating it: use Stop on its tile in the Unified Console. If it is starting, wait until it has started.");

    // Disposes what it holds once, however often it is disposed: the update releases the Engine's
    // maintenance hold as soon as it ends, and the method's end releases it on every other path.
    private sealed class ReleaseOnce(IDisposable? held) : IDisposable
    {
        private IDisposable? _held = held;

        public bool Holds => _held is not null;

        public void Dispose() => Interlocked.Exchange(ref _held, null)?.Dispose();
    }

    /// <summary>
    /// Triggers an update for a package by its database ID.
    /// Called by the Unified Console to ensure the same update logic is used regardless of entry point.
    /// </summary>
    public async Task UpdatePackageByIdAsync(int packageId)
    {
        var card = FindCard(packageId);
        if (card is null)
        {
            Serilog.Log.Warning("UpdatePackageByIdAsync: No card found for package {Id}", packageId);
            return;
        }

        await OnUpdateRequestedAsync(card);
    }

    /// <summary>
    /// Checks all installer cards for available updates in parallel.
    /// Each check has a per-instance timeout to avoid blocking the others.
    /// </summary>
    private async Task CheckAllCardsForUpdatesAsync()
    {
        var tasks = InstallerCards.Select(card => CheckCardForUpdatesAsync(card));
        await Task.WhenAll(tasks);
    }

    /// <summary>
    /// Returns false when the update needs confirmation and the user declined. A failed or
    /// timed-out pre-check does not block the update: the service applies its own guards.
    /// </summary>
    private async Task<bool> ConfirmUpdateIfNeededAsync(IInstallerUpdateService service, InstallerPackageCardViewModel card)
    {
        UpdateCheckResult check;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            check = await service.CheckForUpdatesAsync(card.InstallationPath, ct: cts.Token);
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "Pre-update check failed for {Name}; continuing without confirmation", card.Name);
            return true;
        }

        if (check.ConfirmationMessage is null)
            return true;

        _unifiedLogger.Info(LogCategory.Installation, card.Name, "Update needs confirmation: " + check.Summary);
        var confirmed = await _dialogService.ShowConfirmAsync("Confirm update", check.ConfirmationMessage);
        _unifiedLogger.Info(LogCategory.Installation, card.Name,
            confirmed ? "User confirmed the switch." : "User declined the switch; nothing was changed.");
        return confirmed;
    }

    private async Task CheckCardForUpdatesAsync(InstallerPackageCardViewModel card)
    {
        var service = _updateServices.FirstOrDefault(s => s.SupportedTypes.Contains(card.Type));

        // The running update says itself what is left to update when it ends.
        if (service is null || card.IsUpdating) return;

        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var result = await service.CheckForUpdatesAsync(card.InstallationPath, ct: cts.Token);

            Dispatcher.UIThread.Post(() =>
            {
                if (!card.IsUpdating)
                    card.IsUpdateAvailable = result.IsUpdateAvailable;
            });

            if (result.IsUpdateAvailable)
            {
                Serilog.Log.Information("Update available for {Name}: {Summary}",
                    card.Name, result.Summary);
            }
        }
        catch (OperationCanceledException)
        {
            Serilog.Log.Warning("Update check timed out for {Name} at {Path}",
                card.Name, card.InstallationPath);
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "Update check failed for {Name} at {Path}",
                card.Name, card.InstallationPath);
        }
    }

    /// <summary>
    /// Recursively deletes a directory, clearing read-only attributes on files first
    /// so that Git pack/index files (and similar) don't cause <see cref="UnauthorizedAccessException"/>.
    /// </summary>
    private static void ForceDeleteDirectory(string path)
    {
        var dirInfo = new DirectoryInfo(path);

        foreach (var file in dirInfo.EnumerateFiles("*", SearchOption.AllDirectories))
        {
            file.Attributes = FileAttributes.Normal;
        }

        dirInfo.Delete(recursive: true);
    }
}

/// <summary>
/// Event data for <see cref="InstallerManagerViewModel.InstallerUpdateStateChanged"/>.
/// </summary>
public sealed record InstallerUpdateStateEventArgs(
    int PackageId,
    bool IsUpdating,
    bool IsUpdateAvailable,
    string? UpdateSummary);
