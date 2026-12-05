using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Data.Core.Plugins;
using Avalonia.Markup.Xaml;
using DiffusionNexus.DataAccess;
using DiffusionNexus.DataAccess.Data;
using DiffusionNexus.DataAccess.Recovery;
using DiffusionNexus.DataAccess.UnitOfWork;
using DiffusionNexus.Domain.Services;
using DiffusionNexus.Infrastructure;
using DiffusionNexus.Infrastructure.Services;
using DiffusionNexus.Installer.SDK.Catalog;
using DiffusionNexus.Installer.SDK.Catalog.Updates;
using DiffusionNexus.Installer.SDK.Services;
using DiffusionNexus.Installer.SDK.Services.Installation;
using DiffusionNexus.Installer.SDK.Shared.Services;
using DiffusionNexus.Installer.SDK.Shared.Services.Feedback;
using DiffusionNexus.Service.Services;
using DiffusionNexus.Service.Services.DatasetQuality;
using DiffusionNexus.Service.Services.DatasetQuality.ImageAnalysis;
using DiffusionNexus.Service.Services.Sync;
using DiffusionNexus.UI.Converters;
using DiffusionNexus.UI.Controls;
using DiffusionNexus.UI.Services;
using DiffusionNexus.UI.Services.Catalog;
using DiffusionNexus.UI.Services.ConfigurationChecker;
using DiffusionNexus.UI.Services.SpellCheck;
using DiffusionNexus.UI.ViewModels;
using DiffusionNexus.UI.Views;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using ComfyUiUrl = DiffusionNexus.UI.Services.Diffusion.ComfyUiUrl;

namespace DiffusionNexus.UI;

public partial class App : Application
{
    /// <summary>
    /// Service provider for dependency injection.
    /// </summary>
    public static IServiceProvider? Services { get; private set; }

    /// <summary>
    /// Service scope for the application lifetime.
    /// </summary>
    private static IServiceScope? _appScope;

    public override void Initialize()
    {
        Serilog.Log.Information("App.Initialize() starting...");
        AvaloniaXamlLoader.Load(this);
        Serilog.Log.Information("App.Initialize() XAML loaded");
        
        // Set up global exception handlers
        AppDomain.CurrentDomain.UnhandledException += (sender, args) =>
        {
            var ex = args.ExceptionObject as Exception;
            Serilog.Log.Fatal(ex, "UNHANDLED DOMAIN EXCEPTION (IsTerminating={IsTerminating})", args.IsTerminating);
            FileLogger.LogError($"UNHANDLED DOMAIN EXCEPTION: {ex?.Message}", ex);

            // Only flush+close when the process is actually terminating; otherwise the
            // static logger becomes a silent sink and all subsequent logs are lost.
            if (args.IsTerminating)
            {
                Serilog.Log.CloseAndFlush();
            }
        };

        // Surface exceptions that are thrown but later caught/swallowed. Helps diagnose
        // silent failures (e.g. native AVE, OOM in worker code paths) where nothing
        // otherwise reaches the log. Kept at Verbose to avoid noise during normal flow.
        AppDomain.CurrentDomain.FirstChanceException += (sender, args) =>
        {
            // Avoid recursion if Serilog itself throws while writing.
            if (args.Exception is OutOfMemoryException ||
                args.Exception is StackOverflowException ||
                args.Exception is AccessViolationException)
            {
                Serilog.Log.Fatal(args.Exception, "FIRST-CHANCE FATAL EXCEPTION ({Type})", args.Exception.GetType().Name);
            }
            else
            {
                Serilog.Log.Verbose(args.Exception, "FirstChanceException: {Type}", args.Exception.GetType().Name);
            }
        };

        TaskScheduler.UnobservedTaskException += (sender, args) =>
        {
            Serilog.Log.Error(args.Exception, "UNOBSERVED TASK EXCEPTION");
            FileLogger.LogError($"UNOBSERVED TASK EXCEPTION: {args.Exception?.Message}", args.Exception);
            args.SetObserved(); // Prevent the process from terminating
        };
        Serilog.Log.Information("App.Initialize() completed");
    }

    public override void OnFrameworkInitializationCompleted()
    {
        Serilog.Log.Information("OnFrameworkInitializationCompleted starting...");
        
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            try
            {
                // Avoid duplicate validations from both Avalonia and the CommunityToolkit
                Serilog.Log.Information("Disabling data annotation validation...");
                DisableAvaloniaDataAnnotationValidation();

                // Auto-height dialogs stay on the owner's screen as their content grows (issue #630).
                Behaviors.DialogPlacement.Register();

                // Configure services
                Serilog.Log.Information("Configuring services...");
                var services = new ServiceCollection();
                ConfigureServices(services);
                var rootProvider = services.BuildServiceProvider();

                // Create a scope for the application lifetime
                _appScope = rootProvider.CreateScope();
                Services = _appScope.ServiceProvider;

                // Create main window view model
                Serilog.Log.Information("Creating main window view model...");
                var mainViewModel = new DiffusionNexusMainWindowViewModel
                {
                    HiddenFeatures = Services!.GetRequiredService<HiddenFeatures>()
                };
                mainViewModel.StartupOverlay = new StartupOverlayViewModel(
                    Services!.GetRequiredService<DiffusionNexus.UI.Services.Startup.StartupProgressService>());

                // Initialize status bar with activity log service. This only constructs
                // the in-memory status-bar / unified-console view models (no DB access);
                // DB-backed instance loading is wired later in CompleteStartupAsync.
                Serilog.Log.Information("Initializing status bar...");
                mainViewModel.InitializeStatusBar();

                // Create and assign the main window before showing it. Module resolution
                // (deferred to CompleteStartupAsync) requires IDialogService, which needs MainWindow.
                Serilog.Log.Information("Creating main window...");
                var mainWindow = new DiffusionNexusMainWindow
                {
                    DataContext = mainViewModel
                };
                desktop.MainWindow = mainWindow;
                Serilog.Log.Information("Main window assigned to desktop.MainWindow");

                // Cleanup on shutdown — registered before Show() so it is wired before
                // anything can close the app.
                desktop.ShutdownRequested += (_, _) =>
                {
                    // Dispose the instance process manager (unwires events)
                    (Services?.GetService<IInstanceProcessManager>() as IDisposable)?.Dispose();
                    // Release native diffusion contexts (unloads ~12 GB of model weights)
                    var localBackend = Services?.GetService<DiffusionNexus.UI.Services.Diffusion.LocalDiffusionBackendProvider>();
                    if (localBackend is not null)
                    {
                        try { localBackend.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
                        catch (Exception ex) { Serilog.Log.Warning(ex, "Local diffusion backend dispose failed."); }
                    }
                    // Kill all managed child processes before scope disposal
                    Services?.GetService<PackageProcessManager>()?.Dispose();
                    // Stop the app-owned ComfyUI engine, if it was ever started, so it never
                    // outlives the app.
                    var managedEngine = Services?.GetService<Services.Engine.ManagedComfyUiEngine>();
                    if (managedEngine is not null)
                    {
                        try { managedEngine.StopAsync().GetAwaiter().GetResult(); }
                        catch (Exception ex) { Serilog.Log.Warning(ex, "Managed ComfyUI engine stop failed."); }
                    }
                    _appScope?.Dispose();
                };

                // Show FIRST: the window becomes visible and interactive immediately;
                // databases, service warm-up and module registration follow asynchronously
                // (CompleteStartupAsync). A lightweight overlay covers the module host until then.
                mainWindow.Show();
                Serilog.Log.Information("Main window Show() called");

                _ = CompleteStartupAsync(mainViewModel);
            }
            catch (Exception ex)
            {
                Serilog.Log.Fatal(ex, "Failed during OnFrameworkInitializationCompleted");
                throw;
            }
        }

        Serilog.Log.Information("Calling base.OnFrameworkInitializationCompleted...");
        base.OnFrameworkInitializationCompleted();
        Serilog.Log.Information("OnFrameworkInitializationCompleted finished");
    }

    /// <summary>
    /// Deferred startup: everything that used to run before Show() but doesn't
    /// need to. Database init runs on a pool thread; the UI-affine service warm-up
    /// and module registration (which inflates XAML views) resume on the UI thread
    /// afterwards. On completion (success or failure) the main window's startup
    /// overlay is dismissed via <see cref="DiffusionNexusMainWindowViewModel.IsStartupComplete"/>.
    /// <para>Each phase reports to the <see cref="DiffusionNexus.UI.Services.Startup.StartupProgressService"/>
    /// ready-check list. The <c>finally</c> block enforces the hard requirement that the
    /// UI is responsive the moment the overlay vanishes: it drains the dispatcher with a
    /// Background-priority sentinel, sets <see cref="DiffusionNexusMainWindowViewModel.IsStartupComplete"/>,
    /// then releases deferred background work (autocomplete trie) via
    /// <see cref="DiffusionNexus.UI.Services.Startup.StartupProgressService.SignalUiReady"/>.</para>
    /// </summary>
    private async Task CompleteStartupAsync(DiffusionNexusMainWindowViewModel mainViewModel)
    {
        var startupProgress = Services!.GetRequiredService<DiffusionNexus.UI.Services.Startup.StartupProgressService>();
        try
        {
            startupProgress.Begin("database");
            // Database initialization is pure logging + EF work — safe off the UI thread.
            await Task.Run(() =>
            {
                Serilog.Log.Information("Initializing app database...");
                InitializeDatabase();
            });
            startupProgress.Complete("database");

            // Not part of the ready check: the first catalog load can unpack the embedded seed or wait
            // on the installer's apply lock, and nothing on screen needs it before its async reads.
            StartCatalogInBackground();

            // Everything below resumes on the Avalonia UI thread (its SynchronizationContext
            // was captured at the await above), which these steps require: they touch
            // converter singletons, spell-check wiring and — via RegisterModulesAsync — inflate
            // XAML views. Do NOT add ConfigureAwait(false) in this method.
            Serilog.Log.Information("Initializing thumbnail service...");
            InitializeThumbnailService();

            Serilog.Log.Information("Initializing spell check services...");
            InitializeSpellCheckServices();

            // Force-resolve the InstanceProcessManager singleton so its constructor
            // wires PackageProcessManager output -> IUnifiedLogger. Without this, process
            // stdout/stderr never reaches the Unified Console.
            Serilog.Log.Information("Initializing instance process manager...");
            _ = Services!.GetRequiredService<IInstanceProcessManager>();

            // Wire the Civitai base-model catalog into the Unified Console (age report +
            // per-refresh logging), then kick off a background load.
            Serilog.Log.Information("Initializing Civitai base-model catalog...");
            InitializeCivitaiBaseModelCatalog();

            // Wire DB-backed instance management now that the databases exist. Moved here
            // from InitializeStatusBar because it triggers LoadInstancesAsync, which reads
            // the core database's InstallerPackages table (see Step 4 of the perf plan).
            Serilog.Log.Information("Initializing instance management...");
            mainViewModel.InitializeInstanceManagement();

            // Start the app-level backup scheduler now that the database is ready. It arms the
            // auto-backup timer and runs a due-check in the background, independent of any module
            // being open (this replaces the timer that used to live in the LoRA Dataset Helper).
            Serilog.Log.Information("Starting backup scheduler...");
            Services!.GetService<IBackupScheduler>()?.Start();

            Serilog.Log.Information("Registering modules...");
            await RegisterModulesAsync(mainViewModel, startupProgress);

            // Diffusion Engine: the heavy native warm-up happens inside module
            // construction; this check confirms the backend singleton resolves.
            if (DiffusionNexus.UI.Services.Diffusion.DiffusionFeatureFlags.UseLocalDiffusionBackend)
            {
                startupProgress.Begin("diffusion-engine");
                try
                {
                    _ = Services!.GetRequiredService<DiffusionNexus.UI.Services.Diffusion.LocalDiffusionBackendProvider>();
                    startupProgress.Complete("diffusion-engine");
                }
                catch (Exception ex)
                {
                    Serilog.Log.Error(ex, "Diffusion engine warm-up failed");
                    startupProgress.Fail("diffusion-engine", ex.Message);
                }

                // Ensure the local-diffusion outputs folder is visible in the Generation Gallery.
                // Fire-and-forget: failure to register must not block startup (registrar logs internally).
                _ = Task.Run(async () =>
                {
                    try
                    {
                        using var scope = Services!.CreateScope();
                        var registrar = scope.ServiceProvider.GetRequiredService<DiffusionNexus.UI.Services.Diffusion.OutputsFolderRegistrar>();
                        await registrar.EnsureRegisteredAsync();
                    }
                    catch (Exception ex)
                    {
                        Serilog.Log.Warning(ex, "OutputsFolderRegistrar failed during startup.");
                    }

                    // Backfill Base Model Folders for already-registered installations so
                    // existing users see their model roots without re-adding anything.
                    try
                    {
                        using var scope = Services!.CreateScope();
                        var folderRegistrar = scope.ServiceProvider.GetRequiredService<DiffusionNexus.UI.Services.Diffusion.BaseModelFolderRegistrar>();
                        var uow = scope.ServiceProvider.GetRequiredService<DiffusionNexus.DataAccess.UnitOfWork.IUnitOfWork>();
                        var packages = await uow.InstallerPackages.GetAllAsync();
                        var added = await folderRegistrar.EnsureRegisteredAsync(packages);

                        // Drop the per-category rows the pre-fix registrar created — it fed
                        // model SEARCH paths into the root registry, so one
                        // extra_model_paths.yaml became twenty rows. Only app-registered rows
                        // nested inside a current root are removed; see
                        // RedundantBaseModelFolders for the full set of guards.
                        var pruned = await folderRegistrar.PruneRedundantFoldersAsync(packages);

                        // The Settings page preloads its data before this backfill runs.
                        // Announce the change so an already-loaded Settings VM reloads its
                        // Base Model Folders list (same mechanism the gallery link uses).
                        if (added > 0 || pruned > 0)
                        {
                            Services!.GetService<IDatasetEventAggregator>()
                                ?.PublishSettingsSaved(new SettingsSavedEventArgs());
                        }

                        // Now that the folder list is settled, wire all of it into the app-owned
                        // engine. Runs here as well as before each engine start so an engine
                        // installed by an older build — which could only ever see the first folder
                        // — is corrected without the user reinstalling it.
                        var modelPathsSync = await scope.ServiceProvider
                            .GetRequiredService<Services.Engine.EngineModelPathsSynchronizer>()
                            .SyncAsync();
                        DiffusionNexus.UI.Services.Engine.EngineModelFoldersChanged.RequestRestartIfWritten(
                            modelPathsSync,
                            Services!.GetService<Services.Engine.IManagedComfyUiEngine>(),
                            Services!.GetService<DiffusionNexus.Domain.Services.UnifiedLogging.IUnifiedLogger>());
                    }
                    catch (Exception ex)
                    {
                        Serilog.Log.Warning(ex, "BaseModelFolderRegistrar backfill failed during startup.");
                    }
                });
            }
            else
            {
                // DiffusionFeatureFlags.UseLocalDiffusionBackend is currently hardcoded to `true`
                // (see its TODO(v2-backend-dropdown) doc comment — it's slated to become a runtime
                // AppSettings option once the backend dropdown ships). While it's a const, the
                // compiler proves this branch unreachable and reports CS0162; the branch itself is
                // intentional — it's what keeps the "diffusion-engine" ready-check from hanging when
                // the flag is flipped to `false` locally — so it's suppressed here rather than
                // deleted.
#pragma warning disable CS0162 // Unreachable code detected
                startupProgress.Complete("diffusion-engine");
#pragma warning restore CS0162
            }
        }
        catch (Exception ex)
        {
            Serilog.Log.Fatal(ex, "Deferred startup initialization failed");
            foreach (var check in startupProgress.Checks)
            {
                if (check.State is DiffusionNexus.UI.Services.Startup.StartupCheckState.Pending
                                or DiffusionNexus.UI.Services.Startup.StartupCheckState.Running
                    && check.GatesReadiness)
                {
                    startupProgress.Fail(check.Id, ex.Message);
                }
            }
            Services?.GetService<IActivityLogService>()
                ?.LogError("Startup", "Startup initialization failed — some features may be unavailable", ex);
        }
        finally
        {
            // HARD REQUIREMENT (user): the UI must be responsive when the overlay
            // vanishes. All core checks are terminal here; drain everything at-and-
            // above Background priority before dismissing, then release deferred
            // background work (autocomplete trie) via SignalUiReady.
            await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(
                static () => { }, Avalonia.Threading.DispatcherPriority.Background);
            mainViewModel.IsStartupComplete = true;
            startupProgress.SignalUiReady();
            Serilog.Log.Information("Startup ready - overlay dismissed");
        }
    }

    /// <summary>
    /// Initializes the ThumbnailOrchestrator and wires it to the converters.
    /// </summary>
    private static void InitializeThumbnailService()
    {
        var orchestrator = Services!.GetRequiredService<IThumbnailOrchestrator>();
        PathToBitmapConverter.ThumbnailOrchestrator = orchestrator;
    }

    /// <summary>
    /// Initializes the spell check and autocomplete services for SpellCheckTextBox controls.
    /// </summary>
    private static void InitializeSpellCheckServices()
    {
        var spellCheck = Services!.GetRequiredService<ISpellCheckService>();
        var autoComplete = Services!.GetRequiredService<IAutoCompleteService>();
        SpellCheckTextBox.Initialize(spellCheck, autoComplete);
    }

    /// <summary>
    /// Wires the Civitai base-model catalog to the Unified Console:
    /// reports the on-disk definition's age at startup and logs every refresh
    /// attempt (cache hit, live fetch + result, fallback to bundled snapshot).
    /// </summary>
    private static void InitializeCivitaiBaseModelCatalog()
    {
        const string source = "CivitaiBaseModelCatalog";
        var catalog = Services!.GetRequiredService<Civitai.ICivitaiBaseModelCatalog>();
        var logger = Services!.GetService<DiffusionNexus.Domain.Services.UnifiedLogging.IUnifiedLogger>();

        // a) Subscribe BEFORE any fetch so the first refresh is captured.
        catalog.StatusChanged += (_, e) =>
        {
            try
            {
                var category = DiffusionNexus.Domain.Services.UnifiedLogging.LogCategory.Network;
                var detail = e.CacheTimestampUtc.HasValue
                    ? $"Cache file: {catalog.CacheFilePath}\nLast written (UTC): {e.CacheTimestampUtc:O}"
                    : $"Cache file: {catalog.CacheFilePath}\nNo cache on disk yet.";

                switch (e.Kind)
                {
                    case Civitai.CivitaiBaseModelCatalogEventKind.FetchStarted:
                        logger?.Info(category, source, e.Message ?? "Fetching base model list...", detail);
                        break;
                    case Civitai.CivitaiBaseModelCatalogEventKind.FetchSucceeded:
                        logger?.Info(category, source, e.Message ?? $"Fetched {e.Count} base models.", detail);
                        break;
                    case Civitai.CivitaiBaseModelCatalogEventKind.UsedDiskCache:
                        logger?.Info(category, source, e.Message ?? $"Loaded {e.Count} base models from disk cache.", detail);
                        break;
                    case Civitai.CivitaiBaseModelCatalogEventKind.UsedBundledFallback:
                        logger?.Warn(category, source, e.Message ?? $"Using bundled fallback ({e.Count} base models).", detail);
                        break;
                    case Civitai.CivitaiBaseModelCatalogEventKind.SourceYieldedNoModels:
                        // Warn, not Info: the refresh may still "succeed" off an older file,
                        // so this is the only signal that the list is going stale.
                        logger?.Warn(category, source, e.Message ?? "A base model source returned nothing parseable.", detail);
                        break;
                    case Civitai.CivitaiBaseModelCatalogEventKind.FetchFailed:
                        logger?.Warn(category, source, e.Message ?? "Base model fetch failed.", detail);
                        if (e.Exception is not null)
                        {
                            logger?.Error(category, source, e.Message ?? "Base model fetch failed.", e.Exception);
                        }
                        break;
                }
            }
            catch (Exception ex)
            {
                Serilog.Log.Warning(ex, "Failed to forward CivitaiBaseModelCatalog status to UnifiedLogger.");
            }
        };

        // b) Report the current definition age on startup, before any fetch runs.
        var ts = catalog.CacheTimestampUtc;
        if (ts.HasValue)
        {
            var age = DateTime.UtcNow - ts.Value;
            var ageText = FormatAge(age);
            logger?.Info(
                DiffusionNexus.Domain.Services.UnifiedLogging.LogCategory.Network,
                source,
                $"Civitai base model definition is {ageText} old (last refreshed {ts.Value:yyyy-MM-dd HH:mm} UTC).",
                $"Cache file: {catalog.CacheFilePath}");
        }
        else
        {
            logger?.Info(
                DiffusionNexus.Domain.Services.UnifiedLogging.LogCategory.Network,
                source,
                "Civitai base model definition has not been cached yet — will fetch from GitHub on first use.",
                $"Cache file: {catalog.CacheFilePath}");
        }

        // Kick off a background load so the FetchStarted/Succeeded events fire even
        // before the user opens the LoRA detail panel.
        _ = Task.Run(async () =>
        {
            try { await catalog.GetBaseModelsAsync().ConfigureAwait(false); }
            catch (Exception ex) { Serilog.Log.Warning(ex, "Initial Civitai base model load failed."); }
        });
    }

    private static string FormatAge(TimeSpan age)
    {
        if (age.TotalDays >= 1) return $"{(int)age.TotalDays}d {age.Hours}h";
        if (age.TotalHours >= 1) return $"{(int)age.TotalHours}h {age.Minutes}m";
        if (age.TotalMinutes >= 1) return $"{(int)age.TotalMinutes}m";
        return $"{(int)age.TotalSeconds}s";
    }

    private static void InitializeDatabase()
    {
        Serilog.Log.Information("InitializeDatabase: Creating scope...");
        using var scope = Services!.GetRequiredService<IServiceScopeFactory>().CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<DiffusionNexusCoreDbContext>();

        // Log the database folder path to the activity log so users can find their DB file.
        var dbDirectory = DiffusionNexusCoreDbContext.GetDatabaseDirectory();
        var activityLog = Services!.GetService<IActivityLogService>();
        activityLog?.LogInfo("Database", $"Database loaded from: {dbDirectory}");

        // The migration/repair choreography (stale-history cleanup, pending-migration gating,
        // schema repair, WAL, and the partial-migration recovery catches) lives in the testable
        // DataAccess service; App keeps only the call sequence and Serilog wiring (issue #436).
        var recovery = new DatabaseRecoveryService(new SerilogDatabaseRecoveryLogger());
        recovery.InitializeAndRepair(dbContext);
    }

    /// <summary>
    /// The Installer SDK 2.x JSON catalog's startup work, fire-and-forget on the thread pool: channel,
    /// Unified Console report, then the background update check (<see cref="CatalogStartup.RunAsync"/>).
    /// Never fails startup.
    /// </summary>
    private static void StartCatalogInBackground()
    {
        _ = Task.Run(async () =>
        {
            try
            {
                Serilog.Log.Information("Starting the workload catalog in the background...");
                await CatalogStartup.RunAsync(
                    Services!.GetRequiredService<ICatalog>(),
                    Services!.GetRequiredService<ICatalogUpdateCoordinator>(),
                    Services!.GetService<IActivityLogService>());
            }
            catch (Exception ex)
            {
                // CatalogStartup never throws; this guards the service resolution around it.
                Serilog.Log.Error(ex, "StartCatalogInBackground: Failed to start the workload catalog");
                Services!.GetService<IActivityLogService>()?.LogError(CatalogStartup.LogSource, "Failed to start the workload catalog", ex);
            }
        });
    }

    private static void ConfigureServices(IServiceCollection services)
    {
        // Database + Repositories + Unit of Work
        services.AddDataAccessLayer();

        // Dataset quality analysis pipeline and checks
        services.AddDatasetQualityServices();

        // Infrastructure services (secure storage, image caching, activity logging)
        services.AddInfrastructureServices();

        // UI-thread scheduler seam over Dispatcher.UIThread (testability; #437)
        services.AddSingleton<IUiScheduler, AvaloniaUiScheduler>();
        // Which install runs right now; the catalog apply waits while one does (#618).
        services.AddSingleton<IInstallActivity, InstallActivity>();
        // The sidebar's hidden-features checkbox, readable by any feature that follows it (#653).
        services.AddSingleton<HiddenFeatures>();

        // System-clipboard seam (testability; #438)
        services.AddSingleton<IClipboardService, AvaloniaClipboardService>();

        // Thumbnail service for async image loading with LRU cache (singleton)
        services.AddSingleton<IThumbnailService, ThumbnailService>();

        // Thumbnail orchestrator for priority-based loading across views (singleton)
        services.AddSingleton<IThumbnailOrchestrator>(sp =>
            new ThumbnailOrchestrator(sp.GetRequiredService<IThumbnailService>()));

        // Application services - Transient so each consumer gets its own UoW/DbContext
        services.AddTransient<IAppSettingsService, AppSettingsService>();
        services.AddTransient<IModelSyncService, ModelFileSyncService>();
        services.AddTransient<ILoraDuplicateFinder, LoraDuplicateFinder>();

        // Library metadata sync pipeline (#521 WP2): appliers, state backfill, steps and the
        // single-flight ILibrarySyncService the LoRA viewer plans and executes runs through.
        services.AddLibrarySync();

        // DatasetBackupService - use factory to inject activity log service
        services.AddTransient<IDatasetBackupService>(sp => new DatasetBackupService(
            sp.GetRequiredService<IAppSettingsService>(),
            sp.GetService<IActivityLogService>()));

        // DatabaseBackupService - backs up the core user DB (Diffusion_Nexus-core.db) via VACUUM INTO.
        // Source path resolved from the core DbContext (portable-first).
        services.AddTransient<IDatabaseBackupService>(sp => new DatabaseBackupService(
            sp.GetRequiredService<IAppSettingsService>()));

        // BackupScheduler - app-level singleton owning the auto-backup timer; orchestrates dataset
        // + database backups and narrates each step to the Unified Console.
        services.AddSingleton<IBackupScheduler>(sp => new BackupScheduler(
            sp.GetRequiredService<IServiceScopeFactory>(),
            sp.GetRequiredService<IActivityLogService>(),
            sp.GetService<Domain.Services.UnifiedLogging.IUnifiedLogger>()));

        services.AddTransient<IDisclaimerService, DisclaimerService>();

        // Video thumbnail service (singleton - maintains FFmpeg initialization state)
        services.AddSingleton<IVideoThumbnailService, VideoThumbnailService>();

        // Background removal service (singleton - maintains ONNX session)
        services.AddSingleton<IBackgroundRemovalService, BackgroundRemovalService>();

        // Image tagging service (singleton - maintains ONNX session)
        services.AddSingleton<IImageTaggingService, ImageTaggingService>();

        // Tag index service (singleton - stateless, DbContext opened per operation)
        services.AddSingleton<ITagIndexService, TagIndexService>();

        // Image upscaling service (singleton - maintains ONNX session)
        services.AddSingleton<IImageUpscalingService, ImageUpscalingService>();

        // Package process manager (singleton - owns child process lifecycles)
        services.AddSingleton<PackageProcessManager>();

        // Instance process manager - decouples instance lifecycle from views,
        // pipes stdout/stderr through IUnifiedLogger
        services.AddSingleton<IInstanceProcessManager>(sp =>
            new InstanceProcessManager(
                sp.GetRequiredService<PackageProcessManager>(),
                sp.GetRequiredService<Domain.Services.UnifiedLogging.IUnifiedLogger>(),
                sp.GetRequiredService<Domain.Services.UnifiedLogging.ITaskTracker>(),
                sp));

        // Local diffusion backend (StableDiffusion.NET / stable-diffusion.cpp).
        // Singleton — owns the per-model native context cache for the lifetime of the app.
        services.AddSingleton<DiffusionNexus.UI.Services.Diffusion.LocalDiffusionBackendProvider>();

        // Outputs folder registrar — ensures <exe-dir>/outputs/ is in the gallery list.
        services.AddTransient<DiffusionNexus.UI.Services.Diffusion.OutputsFolderRegistrar>();

        // Base Model Folders: resolution authority for Core model download targets + search roots.
        services.AddScoped<DiffusionNexus.UI.Services.Diffusion.IModelFolderCatalog,
            DiffusionNexus.UI.Services.Diffusion.ModelFolderCatalog>();

        // Auto-registers installation model folders (incl. extra_model_paths.yaml roots)
        // as Base Model Folders — on package add and as startup backfill.
        services.AddTransient<DiffusionNexus.UI.Services.Diffusion.BaseModelFolderRegistrar>();

        // Writes the app-owned engine's extra_model_paths.yaml from those Base Model Folders, so
        // the engine reads every registered library instead of only the first one the SDK's
        // single-valued ModelBaseFolder option could carry. Scoped: depends on IUnitOfWork.
        services.AddScoped<Services.Engine.EngineModelPathsSynchronizer>();

        // GPU VRAM + system RAM monitor (reusable widget shown in the canvas and the Pipelines view).
        services.AddSingleton<IResourceMonitorService, ResourceMonitorService>();
        services.AddTransient<ResourceMonitorViewModel>();

        // The Krea 2 text2image workflow template, shipped as an AvaloniaResource under
        // Assets/Pipelines/. Registered before ManagedComfyUiBackend so it can be injected there.
        services.AddSingleton<Services.Diffusion.IWorkflowTemplateSource>(_ =>
            new Services.Diffusion.AvaresWorkflowTemplateSource("Krea2-Text2Image-API.json"));

        // The Canvas's second backend: the app-owned ComfyUI engine.
        services.AddSingleton<Services.Diffusion.ManagedComfyUiBackend>(sp =>
        {
            var rootResolver = sp.GetRequiredService<Services.Engine.IEngineRootResolver>();
            return new Services.Diffusion.ManagedComfyUiBackend(
                sp.GetRequiredService<Services.Engine.ManagedComfyUiEngine>(),
                () => rootResolver.ResolveAsync(),
                sp.GetService<Services.Diffusion.IWorkflowTemplateSource>());
        });

        // Diffusion Canvas view model (singleton — frames persist across navigation in v1).
        services.AddSingleton<DiffusionNexus.UI.ViewModels.DiffusionCanvas.DiffusionCanvasViewModel>(sp =>
            new DiffusionNexus.UI.ViewModels.DiffusionCanvas.DiffusionCanvasViewModel(
                sp.GetRequiredService<Services.Diffusion.LocalDiffusionBackendProvider>(),
                sp.GetService<ViewModels.ResourceMonitorViewModel>(),
                sp.GetRequiredService<Services.Diffusion.ManagedComfyUiBackend>(),
                sp.GetService<Domain.Services.UnifiedLogging.IUnifiedLogger>(),
                sp.GetService<Services.Lora.ILoraCatalog>()));


        // ?? Installer SDK services ??
        // Installer SDK 2.x: JSON workload catalog (no database) + user settings. Shares
        // %LocalAppData%\DiffusionNexus\catalog with the 3.x installer, follows the channel the
        // installer saved and never writes it. Also registers the dismissed-banner store.
        services.AddInstallerSdkCatalog(typeof(App).Assembly);

        // Register SDK installation pipeline and all step handlers
        services.AddInstallationServices();

        // One client for the Gist-backed documents below: both are fetched in parallel at startup
        // from the same host, so they share a connection pool. Safe to share because each service
        // sets its User-Agent per request and applies its own timeout. Lives as long as the app
        // (neither service owns it).
        var gistHttpClient = new Lazy<HttpClient>(() => new HttpClient());

        // Gist-backed server message service (operator announcements shown in the main window banner).
        // Edit the Gist to change what users see — no rebuild required. App id "app" filters targeting.
        services.AddSingleton<IServerMessageService>(_ => new GistServerMessageService(
            new ServerMessageServiceOptions
            {
                Url = "https://gist.githubusercontent.com/Little-God1983/358c5fccc6655f6e56aef8470bb17c1c/raw/messages.json"
            },
            gistHttpClient.Value,
            ownsHttpClient: false));

        // Gist-backed community links (the sidebar's YouTube/Patreon/... buttons). The options
        // default to SharedConstants.CommunityLinksDocumentUrl, the document every DiffusionNexus
        // app reads, and to a short timeout: a slow source never delays the window.
        services.AddSingleton<ICommunityLinksService>(_ => new GistCommunityLinksService(
            new CommunityLinksServiceOptions(),
            gistHttpClient.Value,
            ownsHttpClient: false));

        // Feedback reporting service (posts to the Cloudflare Worker relay, which holds
        // the GitHub credential — see docs/superpowers/plans/2026-07-03-feedback-sdk-and-relay.md
        // in the DiffusionNexus.Installer.SDK repo).
        services.AddSingleton<IFeedbackReportingService>(_ => new FeedbackReportingService(
            new FeedbackReportingServiceOptions
            {
                RelayUrl = "https://diffusionnexus-feedback-relay.diffusionnexus.workers.dev"
            }));

        // Configuration checker (singleton - accessible across the entire application)
        services.AddSingleton<IConfigurationCheckerService, ConfigurationCheckerService>();

        // Workload installation checker — bridges feature readiness to the same disk-walking
        // logic the Installer Manager workload dialog uses. Singleton; resolves scoped
        // dependencies per call via IServiceProvider. Also gets the unified logger so the
        // per-install check results land in the in-app console.
        services.AddSingleton<Domain.Services.IWorkloadInstallationChecker>(sp =>
            new WorkloadInstallationCheckerAdapter(
                sp,
                sp.GetRequiredService<IConfigurationCheckerService>(),
                sp.GetService<Domain.Services.UnifiedLogging.IUnifiedLogger>()));

        // Workload installer (singleton - clones custom nodes + downloads models).
        // No client timeout: the default 100 s fired before the SDK's own limit and read as a cancel,
        // which stopped the remaining models. Safe only because every call through this client carries
        // a cancellation token and the SDK's FileDownloader bounds a silent server itself (since 2.5.0).
        // The unified logger takes the downloader's milestones into the in-app console.
        services.AddSingleton<IWorkloadInstallService>(sp =>
            new WorkloadInstallService(
                sp.GetRequiredService<IGitService>(),
                new HttpClient { Timeout = Timeout.InfiniteTimeSpan },
                sp.GetService<Domain.Services.UnifiedLogging.IUnifiedLogger>()));

        // Register SDK core services required by installation steps.
        // Fully qualified: DiffusionNexus.Service.Services also defines an IProcessRunner
        // (the backend-update seam, issue #439), so the unqualified name is ambiguous here.
        services.AddSingleton<DiffusionNexus.Installer.SDK.Services.IProcessRunner,
            DiffusionNexus.Installer.SDK.Services.ProcessRunner>();
        services.AddSingleton<IGitService, GitService>();
        services.AddSingleton<IPythonService, PythonService>();

        // Installer update services (one per supported type)
        services.AddSingleton<Domain.Services.IInstallerUpdateService, Service.Services.ComfyUIUpdateService>();
        services.AddSingleton<Domain.Services.IInstallerUpdateService, Service.Services.AIToolkitUpdateService>();

        // Register the orchestrator and engine
        services.AddSingleton<IInstallationOrchestrator, InstallationOrchestrator>();
        services.AddSingleton<InstallationEngine>(sp =>
        {
            var orchestrator = sp.GetRequiredService<IInstallationOrchestrator>();
            return new InstallationEngine(orchestrator);
        });

        // Installation coordinator — the same facade the standalone Installer and Wizard use.
        // AddInstallationServices() registers the pipeline but not this facade.
        services.AddSingleton<IInstallationCoordinator>(sp =>
            new InstallationCoordinator(sp.GetRequiredService<InstallationEngine>()));

        // App-owned ComfyUI engine (Diffusion Nexus Engine).
        services.AddSingleton<DiffusionNexus.Installer.SDK.Shared.Services.IUserPromptService>(sp =>
            new Services.Engine.DialogUserPromptService(sp.GetRequiredService<IDialogService>()));
        services.AddSingleton<Services.Engine.IManagedEngineInstaller>(sp =>
            new Services.Engine.ManagedEngineInstaller(
                sp.GetRequiredService<IInstallationCoordinator>(),
                sp.GetRequiredService<ICatalog>(),
                sp.GetRequiredService<DiffusionNexus.Installer.SDK.Shared.Services.IUserPromptService>()));
        services.AddSingleton<Services.Engine.ManagedComfyUiEngine>(sp =>
            new Services.Engine.ManagedComfyUiEngine(
                sp.GetService<Domain.Services.UnifiedLogging.IUnifiedLogger>()));
        services.AddSingleton<Services.Engine.IManagedComfyUiEngine>(sp =>
            sp.GetRequiredService<Services.Engine.ManagedComfyUiEngine>());
        // The Unified Console's Engine tile (#610): the user's own Start / Stop / Restart.
        services.AddSingleton<Services.Engine.IManagedEngineControl>(sp =>
            sp.GetRequiredService<Services.Engine.ManagedComfyUiEngine>());
        // A changed extra_model_paths.yaml needs an Engine restart: it is read only at start-up. The
        // engine is resolved inside the callback, when it fires, not while building the resolver.
        services.AddSingleton<Services.Engine.IEngineRootResolver>(sp =>
            new Services.Engine.EngineRootResolver(
                sp.GetRequiredService<IServiceScopeFactory>(),
                onModelPathsChanged: () => sp.GetRequiredService<Services.Engine.IManagedComfyUiEngine>().RequestRestart(),
                unifiedLogger: sp.GetService<Domain.Services.UnifiedLogging.IUnifiedLogger>()));

        // ComfyUI client for the features not yet on IComfyUiClientProvider (ComfyUI captioning, the
        // ComfyUI readiness backend). Built from the Settings URL — it used to ignore it and always
        // talk to 8188. A URL change reaches these after a restart.
        // A bad Settings URL must not throw here: this singleton feeds the readiness backend and
        // captioning, and a throw would keep the user out of Settings.
        services.AddSingleton<IComfyUIWrapperService>(sp =>
        {
            string? url;
            try
            {
                // Only the URL column, read-only: a full settings load (with its writes) is not
                // worth blocking first resolution on.
                using var scope = sp.CreateScope();
                url = scope.ServiceProvider.GetRequiredService<IAppSettingsService>()
                    .GetComfyUiServerConnectionAsync().GetAwaiter().GetResult().Url;
            }
            catch (Exception ex)
            {
                Serilog.Log.Warning(ex, "Could not read the ComfyUI server URL from Settings; using {Default}", ComfyUiUrl.Default);
                sp.GetService<Domain.Services.UnifiedLogging.IUnifiedLogger>()?.Warn(
                    Domain.Services.UnifiedLogging.LogCategory.Configuration, "ComfyUI",
                    $"Could not read the ComfyUI server URL from Settings; using {ComfyUiUrl.Default}.");
                return new ComfyUIWrapperService(ComfyUiUrl.Default);
            }

            if (!string.IsNullOrWhiteSpace(url) && !ComfyUiUrl.IsValid(url))
            {
                Serilog.Log.Warning("The ComfyUI server URL in Settings is not valid: '{Url}'; using {Default}", url, ComfyUiUrl.Default);
                sp.GetService<Domain.Services.UnifiedLogging.IUnifiedLogger>()?.Warn(
                    Domain.Services.UnifiedLogging.LogCategory.Configuration, "ComfyUI",
                    $"The ComfyUI server URL in Settings is not valid: '{url}'. Using {ComfyUiUrl.Default}; fix it in Settings → ComfyUI Server.");
            }

            return new ComfyUIWrapperService(ComfyUiUrl.OrDefault(url));
        });

        // The ComfyUI that Inpaint and Outpaint run on: the Engine or the user's own, per Settings.
        // Settings are read through a fresh scope per call: IAppSettingsService is transient over a
        // scoped DbContext, and parallel readiness checks must not share one context. Only the mode
        // and URL are read, read-only, on every Generate.
        services.AddSingleton<IComfyUiClientProvider>(sp =>
        {
            var scopes = sp.GetRequiredService<IServiceScopeFactory>();
            return new Services.Diffusion.ComfyUiClientProvider(
                async ct =>
                {
                    using var scope = scopes.CreateScope();
                    return await scope.ServiceProvider.GetRequiredService<IAppSettingsService>()
                        .GetComfyUiServerConnectionAsync(ct);
                },
                sp.GetRequiredService<Services.Engine.IEngineRootResolver>(),
                sp.GetRequiredService<Services.Engine.IManagedComfyUiEngine>(),
                sp.GetService<Domain.Services.UnifiedLogging.IUnifiedLogger>());
        });

        // Backend-agnostic feature readiness pipeline.
        //
        //   IFeatureReadinessService                 (what view-models depend on)
        //     -> IFeatureBackendRouter               (picks the backend per feature)
        //       -> ComfyUIFeatureBackend             (ComfyUI server + workload checker)
        //       -> LocalInferenceFeatureBackend      (LlamaSharp captioning, sd.cpp generation)
        //       -> EngineFeatureBackend              (Diffusion Nexus Engine folder + catalog workloads)
        //
        // A feature reports "Ready" iff its backing workload would show as "Full" in the
        // Installer Manager dialog. The unified logger plumb-through makes readiness
        // decisions visible in the in-app console.
        services.AddSingleton<IFeatureBackend>(sp =>
        {
            var scopes = sp.GetRequiredService<IServiceScopeFactory>();
            return new ComfyUIFeatureBackend(
                sp.GetRequiredService<IComfyUIWrapperService>(),
                readServerUrl: async ct =>
                {
                    // Fresh scope per read: the Outpaint panel checks Outpaint and OutpaintVision in
                    // parallel, and two reads on one DbContext throw (Vision then shows offline).
                    using var scope = scopes.CreateScope();
                    var connection = await scope.ServiceProvider.GetRequiredService<IAppSettingsService>()
                        .GetComfyUiServerConnectionAsync(ct).ConfigureAwait(false);
                    return connection.Url ?? ComfyUiUrl.Default;
                },
                sp.GetRequiredService<Domain.Services.IWorkloadInstallationChecker>(),
                sp.GetService<Domain.Services.UnifiedLogging.IUnifiedLogger>());
        });

        // Resolves the concrete LocalInferenceCaptioningBackend rather than the
        // ICaptioningBackend collection — going through the collection would force the
        // ComfyUICaptioningBackend to materialize too, and *it* depends on
        // IFeatureReadinessService → router → IEnumerable<IFeatureBackend> → here. That
        // cycle hangs DI on startup.
        services.AddSingleton<IFeatureBackend>(sp =>
            new Inference.LocalInferenceFeatureBackend(
                sp.GetService<Inference.Captioning.LocalInferenceCaptioningBackend>(),
                diffusion: null));

        services.AddSingleton<IFeatureBackend>(sp =>
            new Services.Engine.EngineFeatureBackend(
                sp.GetRequiredService<Services.Engine.IEngineRootResolver>(),
                sp.GetRequiredService<ICatalog>(),
                sp.GetRequiredService<IConfigurationCheckerService>(),
                sp.GetService<Domain.Services.UnifiedLogging.IUnifiedLogger>()));

        services.AddSingleton<IFeatureBackendRouter>(sp =>
        {
            var scopes = sp.GetRequiredService<IServiceScopeFactory>();
            return new FeatureBackendRouter(
                sp.GetServices<IFeatureBackend>(),
                serverModeAsync: async ct =>
                {
                    // Fresh scope per call: the Outpaint panel resolves Outpaint and OutpaintVision in
                    // parallel, and two reads on one DbContext throw. A one-column read-only query,
                    // awaited, so a readiness check never blocks the UI thread on the database.
                    using var scope = scopes.CreateScope();
                    return await scope.ServiceProvider.GetRequiredService<IAppSettingsService>()
                        .GetComfyUiServerModeAsync(ct).ConfigureAwait(false);
                });
        });

        services.AddSingleton<IFeatureReadinessService>(sp =>
            new FeatureReadinessService(
                sp.GetRequiredService<IFeatureBackendRouter>(),
                FeatureRegistry.GetRequirements));

        // The one door to the Civitai API — see CivitaiGatewayServiceCollectionExtensions for the
        // sharing invariant this establishes (one pacer, one cooldown, one cache behind both lanes).
        services.AddCivitaiGateway();

        // Civitai base-model catalog (singleton - in-memory + on-disk cache, falls back to bundled snapshot)
        services.AddSingleton<Civitai.ICivitaiBaseModelCatalog, Civitai.CivitaiBaseModelCatalog>();

        // Captioning backends. Multiple ICaptioningBackend registrations resolve to a
        // collection via sp.GetServices<ICaptioningBackend>(); the Captioning tab
        // exposes them as a dropdown.
        services.AddSingleton<ICaptioningBackend>(sp =>
            new ComfyUICaptioningBackend(
                sp.GetRequiredService<IComfyUIWrapperService>(),
                sp.GetService<IFeatureReadinessService>()));

        // Local LlamaSharp + MTMD captioning (vision-language inference in-process).
        // Lives in DiffusionNexus.Inference alongside the stable-diffusion.cpp image
        // generation backend — one project owns all native model inference.
        //
        // The model manager is registered via a factory so it can be given a
        // live ComfyUI path discovery callback. That lets GGUF/mmproj files in
        // any existing ComfyUI install (including paths declared via
        // extra_model_paths.yaml) be picked up automatically — no copying, no
        // env var required.
        services.AddSingleton<Inference.Captioning.CaptioningModelManager>(sp =>
        {
            var uow = sp.GetRequiredService<DataAccess.UnitOfWork.IUnitOfWork>();
            return new Inference.Captioning.CaptioningModelManager(
                modelsBasePath: null,
                httpClient: null,
                extraSearchPathsProvider: () => DiscoverComfyUiCaptioningPaths(uow));
        });
        services.AddSingleton<ICaptioningService>(sp =>
            new Inference.Captioning.CaptioningService(
                sp.GetRequiredService<Inference.Captioning.CaptioningModelManager>(),
                sp.GetService<Domain.Services.UnifiedLogging.IUnifiedLogger>()));
        // Registered as a concrete type first so LocalInferenceFeatureBackend can resolve it
        // without going through the ICaptioningBackend collection (which would drag the
        // ComfyUI captioning backend into the readiness pipeline and create a DI cycle).
        services.AddSingleton<Inference.Captioning.LocalInferenceCaptioningBackend>(sp =>
            new Inference.Captioning.LocalInferenceCaptioningBackend(
                sp.GetRequiredService<ICaptioningService>()));
        services.AddSingleton<ICaptioningBackend>(sp =>
            sp.GetRequiredService<Inference.Captioning.LocalInferenceCaptioningBackend>());

        // Dataset Helper services (singletons - shared state across all components)
        services.AddSingleton<IDatasetEventAggregator, DatasetEventAggregator>();
        services.AddSingleton<IDatasetState, DatasetStateService>();
        services.AddSingleton<IDatasetStorageService, DatasetStorageService>();

        // Spell check & autocomplete services (singletons - shared across all caption editors)
        services.AddSingleton<IUserDictionaryService, UserDictionaryService>();
        services.AddSingleton<ISpellCheckService>(sp =>
            new SpellCheckService(sp.GetRequiredService<IUserDictionaryService>()));
        services.AddSingleton(_ => new DiffusionNexus.UI.Services.Startup.StartupProgressService(
            DiffusionNexus.UI.Services.Startup.StartupProgressService.BuildDefaultChecks(
                DiffusionNexus.UI.Services.Diffusion.DiffusionFeatureFlags.UseLocalDiffusionBackend)));
        services.AddSingleton<IAutoCompleteService>(sp => new AutoCompleteService(
            sp.GetRequiredService<DiffusionNexus.UI.Services.Startup.StartupProgressService>().UiReady));

        // Bridge UI spell check into the domain contract used by dataset quality checks
        services.AddSingleton<ISpellChecker>(sp =>
            new SpellCheckerAdapter(sp.GetRequiredService<ISpellCheckService>()));

        // Image favorites service (singleton - per-folder .favorites.json persistence)
        services.AddSingleton<IImageFavoritesService, ImageFavoritesService>();

        // Settings export/import
        services.AddScoped<ISettingsExportService, SettingsExportService>();

        // Dialog service - resolves the main window lazily from the application lifetime
        services.AddScoped<IDialogService>(sp =>
        {
            var lifetime = Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime;
            var mainWindow = lifetime?.MainWindow
                ?? throw new InvalidOperationException("MainWindow is not available yet.");
            return new DialogService(mainWindow);
        });

        // ViewModels (scoped to app lifetime)
        // SettingsViewModel - use factory to inject all required services including IActivityLogService
        services.AddScoped<SettingsViewModel>(sp => new SettingsViewModel(
            sp.GetRequiredService<IAppSettingsService>(),
            sp.GetRequiredService<ISecureStorage>(),
            sp.GetService<IDatasetBackupService>(),
            sp.GetService<IDatasetEventAggregator>(),
            sp.GetService<IActivityLogService>(),
            sp.GetService<ISettingsExportService>(),
            sp.GetService<Civitai.ICivitaiBaseModelCatalog>(),
            sp.GetService<IBackupScheduler>(),
            engineRootResolver: sp.GetService<Services.Engine.IEngineRootResolver>(),
            engine: sp.GetService<Services.Engine.IManagedComfyUiEngine>(),
            catalogUpdates: sp.GetService<ICatalogUpdateCoordinator>()));

        services.AddSingleton<ILoraUpdateChecker>(sp => new LoraUpdateChecker(
            sp.GetRequiredService<IServiceScopeFactory>(),
            sp.GetRequiredKeyedService<Civitai.ICivitaiClient>("background"),
            sp.GetRequiredService<IAppSettingsService>(),
            sp.GetService<Domain.Services.UnifiedLogging.IUnifiedLogger>()));

        // The one Civitai API-key lookup (spec §1 RC5) — replaces five verbatim copies.
        services.AddSingleton<ICivitaiApiKeyProvider>(sp =>
            new CivitaiApiKeyProvider(sp.GetRequiredService<IServiceScopeFactory>()));

        services.AddScoped<LoraViewerViewModel>(sp => new LoraViewerViewModel(
            sp.GetRequiredService<IAppSettingsService>(),
            sp.GetRequiredService<IModelSyncService>(),
            sp.GetService<Civitai.ICivitaiClient>(),
            sp.GetService<ISecureStorage>(),
            sp.GetService<Domain.Services.UnifiedLogging.IUnifiedLogger>(),
            sp.GetService<Civitai.ICivitaiBaseModelCatalog>(),
            sp.GetService<ILoraUpdateChecker>(),
            sp.GetService<Domain.Services.Sync.ILibrarySyncService>(),
            sp.GetService<IUiScheduler>(),
            sp.GetService<IServiceScopeFactory>(),
            apiKeyProvider: sp.GetRequiredService<ICivitaiApiKeyProvider>(),
            modelDownloader: sp.GetService<Services.Download.ICivitaiModelDownloader>(),
            changeNotifier: sp.GetService<Domain.Services.ILibraryChangeNotifier>()));
        services.AddScoped<LoraDownloadService>(sp => new LoraDownloadService(
            sp.GetService<Civitai.ICivitaiClient>(),
            sp.GetService<IAppSettingsService>(),
            sp.GetService<Domain.Services.UnifiedLogging.IUnifiedLogger>(),
            apiKeyProvider: sp.GetRequiredService<ICivitaiApiKeyProvider>(),
            scopeFactory: sp.GetService<IServiceScopeFactory>()));
        services.AddScoped<ILoraDownloadService>(sp => sp.GetRequiredService<LoraDownloadService>());

        // The cross-module "library gained a model" signal, and the ONE Civitai download path that
        // raises it (spec §4.4 / D3) — callers must never wrap DownloadAsync in the coordinator.
        services.AddSingleton<Domain.Services.ILibraryChangeNotifier, Infrastructure.Services.LibraryChangeNotifier>();
        services.AddScoped<Services.Download.ICivitaiModelDownloader>(sp => new Services.Download.CivitaiModelDownloader(
            downloadService: sp.GetRequiredService<ILoraDownloadService>(),
            coordinator: sp.GetService<IDownloadCoordinator>(),
            librarySync: sp.GetService<Domain.Services.Sync.ILibrarySyncService>(),
            notifier: sp.GetService<Domain.Services.ILibraryChangeNotifier>(),
            scopeFactory: sp.GetService<IServiceScopeFactory>(),
            logger: sp.GetService<Domain.Services.UnifiedLogging.IUnifiedLogger>()));

        // Reusable LoRA catalog for the Multi-LoRA Picker (same sources as the LoRA Viewer Installed tab).
        services.AddSingleton<Services.Lora.ILoraCatalog, Services.Lora.LoraCatalog>();

        // Pipelines: app-side manifest provider + asset installer + module ViewModel.
        services.AddSingleton<Services.Pipelines.IPipelineManifestProvider, Services.Pipelines.PipelineManifestProvider>();
        services.AddScoped<Services.Pipelines.IPipelineAssetInstaller>(sp => new Services.Pipelines.PipelineAssetInstaller(
            coordinator: sp.GetRequiredService<IDownloadCoordinator>(),
            civitai: sp.GetRequiredService<Civitai.ICivitaiClient>(),
            modelDownloader: sp.GetRequiredService<Services.Download.ICivitaiModelDownloader>(),
            settings: sp.GetRequiredService<IAppSettingsService>(),
            backendProvider: sp.GetRequiredService<Services.Diffusion.LocalDiffusionBackendProvider>(),
            unifiedLogger: sp.GetService<Domain.Services.UnifiedLogging.IUnifiedLogger>()));

        // Pipeline run UI: output writer + a tile-id -> run-ViewModel factory.
        services.AddScoped<Services.Pipelines.IPipelineOutputWriter, Services.Pipelines.PipelineOutputWriter>();
        services.AddTransient<Func<PipelineTileViewModel, ViewModels.Pipelines.IPipelineRun>>(sp => tile =>
            tile.Id switch
            {
                global::DiffusionNexus.UI.Services.Pipelines.WorkflowIds.AnimeToReal => ActivatorUtilities.CreateInstance<ViewModels.Pipelines.AnimeToRealPipelineRunViewModel>(sp, tile.Manifest),
                global::DiffusionNexus.UI.Services.Pipelines.WorkflowIds.ImageToImage => ActivatorUtilities.CreateInstance<ViewModels.Pipelines.ImageToImagePipelineRunViewModel>(sp, tile.Manifest),
                global::DiffusionNexus.UI.Services.Pipelines.WorkflowIds.BatchMetadataDistiller => ActivatorUtilities.CreateInstance<ViewModels.Pipelines.BatchMetadataDistillerViewModel>(sp, tile.Manifest),
                _ => throw new NotSupportedException($"No run UI is registered for pipeline '{tile.Id}'."),
            });

        services.AddScoped<PipelinesViewModel>(sp => new PipelinesViewModel(
            sp.GetRequiredService<Services.Pipelines.IPipelineManifestProvider>(),
            sp.GetRequiredService<Services.Pipelines.IPipelineAssetInstaller>(),
            sp.GetService<ResourceMonitorViewModel>(),
            sp.GetService<Func<PipelineTileViewModel, ViewModels.Pipelines.IPipelineRun>>(),
            sp.GetService<IDialogService>(),
            sp.GetService<Domain.Services.UnifiedLogging.IUnifiedLogger>()));
        services.AddScoped<InstallerManagerViewModel>(sp => new InstallerManagerViewModel(
            sp.GetRequiredService<IDialogService>(),
            sp.GetRequiredService<IUnitOfWork>(),
            sp.GetRequiredService<PackageProcessManager>(),
            sp.GetRequiredService<IDatasetEventAggregator>(),
            sp.GetRequiredService<ICatalog>(),
            sp.GetRequiredService<IConfigurationCheckerService>(),
            sp.GetRequiredService<IWorkloadInstallService>(),
            sp.GetServices<Domain.Services.IInstallerUpdateService>(),
            sp.GetRequiredService<Domain.Services.UnifiedLogging.IUnifiedLogger>(),
            sp.GetService<Inference.Captioning.CaptioningModelManager>(),
            sp.GetService<ICaptioningService>(),
            sp.GetService<IActivityLogService>(),
            sp.GetService<IDownloadCoordinator>(),
            sp.GetService<Services.Diffusion.BaseModelFolderRegistrar>(),
            // IUnitOfWork is transient: each factory call yields a fresh context for
            // one destructive operation (remove / delete-from-disk), so those flows
            // never act on — or poison — the VM's long-lived shared context.
            unitOfWorkFactory: () => sp.GetRequiredService<IUnitOfWork>(),
            engineInstaller: sp.GetRequiredService<Services.Engine.IManagedEngineInstaller>(),
            resourceMonitor: sp.GetRequiredService<IResourceMonitorService>(),
            engineModelPaths: sp.GetRequiredService<Services.Engine.EngineModelPathsSynchronizer>(),
            engine: sp.GetRequiredService<Services.Engine.IManagedComfyUiEngine>(),
            installActivity: sp.GetRequiredService<IInstallActivity>()));
        services.AddScoped<GenerationGalleryViewModel>(sp => new GenerationGalleryViewModel(
            sp.GetRequiredService<IAppSettingsService>(),
            sp.GetRequiredService<IDatasetEventAggregator>(),
            sp.GetRequiredService<IDatasetState>(),
            sp.GetService<IVideoThumbnailService>(),
            sp.GetService<IThumbnailOrchestrator>(),
            sp.GetService<IImageFavoritesService>(),
            sp.GetService<ITagIndexService>(),
            sp.GetService<Domain.Services.UnifiedLogging.ITaskTracker>()));
        
        // LoraDatasetHelperViewModel - use factory to inject all required services
        services.AddScoped<LoraDatasetHelperViewModel>(sp => new LoraDatasetHelperViewModel(
            sp.GetRequiredService<IAppSettingsService>(),
            sp.GetRequiredService<IDatasetStorageService>(),
            sp.GetRequiredService<IDatasetEventAggregator>(),
            sp.GetRequiredService<IDatasetState>(),
            sp.GetService<ICaptioningService>(),
            sp.GetServices<ICaptioningBackend>().ToList(),
            sp.GetService<IVideoThumbnailService>(),
            sp.GetService<IBackgroundRemovalService>(),
            sp.GetService<IDatasetBackupService>(),
            sp.GetService<IActivityLogService>(),
            sp.GetService<IThumbnailOrchestrator>(),
            sp.GetService<AnalysisPipeline>(),
            sp.GetService<BucketAnalyzer>(),
            sp.GetService<IFeatureReadinessService>(),
            sp.GetServices<IImageQualityCheck>(),
            sp.GetService<AnalysisRunStore>(),
            sp.GetService<DuplicateDetector>(),
            sp.GetService<ColorDistributionAnalyzer>(),
            sp.GetService<IDownloadCoordinator>(),
            sp.GetService<Domain.Services.UnifiedLogging.IUnifiedLogger>(),
            sp.GetService<Civitai.ICivitaiBaseModelCatalog>(),
            sp.GetService<IComfyUiClientProvider>()));
    }

    /// <summary>
    /// Builds the live list of additional model search paths the captioning
    /// service should scan. For every registered ComfyUI installation, we add
    /// the standard <c>models/</c> root plus any <c>base_path</c>/model-type
    /// entries declared in <c>extra_model_paths.yaml</c>. Invoked lazily by
    /// <see cref="Inference.Captioning.CaptioningModelManager"/> on each file
    /// lookup so install changes are picked up without restarting the app.
    /// </summary>
    private static IReadOnlyList<string> DiscoverComfyUiCaptioningPaths(DataAccess.UnitOfWork.IUnitOfWork uow)
    {
        try
        {
            // Blocking on the async call is acceptable here: it runs on a
            // background captioning lookup, not the UI thread, and queries
            // the local SQLite repository which is effectively synchronous.
            var packages = uow.InstallerPackages.GetAllAsync().GetAwaiter().GetResult();

            var aggregated = new List<string>();
            foreach (var package in packages)
            {
                if (package.Type != Domain.Enums.InstallerType.ComfyUI)
                {
                    continue;
                }

                foreach (var root in DiffusionNexus.UI.Services.ComfyUiPathDiscovery.EnumerateModelSearchPaths(package.InstallationPath))
                {
                    if (!aggregated.Contains(root, StringComparer.OrdinalIgnoreCase))
                    {
                        aggregated.Add(root);
                    }
                }
            }
            return aggregated;
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "Failed to enumerate ComfyUI captioning paths — falling back to defaults.");
            return [];
        }
    }

    /// <summary>
    /// Builds and registers every module, one module per Background-priority
    /// dispatcher tick, so rendering and input interleave with construction
    /// (the old synchronous loop held the UI thread ~3.6s and froze the
    /// startup overlay). Each module reports Running/Done/Failed to the
    /// ready-check list. Must be called on the UI thread.
    /// </summary>
    private async Task RegisterModulesAsync(
        DiffusionNexusMainWindowViewModel mainViewModel,
        DiffusionNexus.UI.Services.Startup.StartupProgressService startupProgress)
    {
        // Locals consumed after the per-block loop (navigation-event wiring +
        // LoadStartupDataAsync) are declared nullable up front: a block that fails
        // leaves its slot null, and the compound guard below skips wiring + data
        // load for the degraded app (the ready-check list shows which module died).
        InstallerManagerViewModel? installerManagerVm = null;
        ModuleItem? installerManagerModule = null;
        LoraDatasetHelperViewModel? loraDatasetHelperVm = null;
        ModuleItem? loraDatasetHelperModule = null;
        LoraViewerViewModel? loraViewerVm = null;
        GenerationGalleryViewModel? generationGalleryVm = null;
        ImageCompareViewModel? imageCompareVm = null;
        ModuleItem? imageComparerModule = null;
        PipelinesViewModel? pipelinesVm = null;
        ModuleItem? pipelinesModule = null;
        SettingsViewModel? settingsVm = null;
        ModuleItem? settingsModule = null;

        // Installer Manager module
        startupProgress.Begin("installer-manager");
        try
        {
            installerManagerVm = Services!.GetRequiredService<InstallerManagerViewModel>();
            var installerManagerView = new InstallerManagerView { DataContext = installerManagerVm };
            installerManagerModule = new ModuleItem(
                "Installer Manager",
                "avares://DiffusionNexus.UI/Assets/Installer.png", // TODO: add dedicated Installer Manager icon
                installerManagerView)
            {
                ViewModel = installerManagerVm
            };

            mainViewModel.RegisterModule(installerManagerModule);

            // Open the unified console panel when the installer manager requests it (e.g., during updates)
            installerManagerVm.UnifiedConsolePanelRequested += (_, _) =>
            {
                Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                {
                    if (mainViewModel.StatusBar is { } statusBar)
                    {
                        statusBar.IsLogPanelOpen = true;
                        if (statusBar.UnifiedConsole is not null)
                            statusBar.UnifiedConsole.IsPanelOpen = true;
                    }
                });
            };

            // Wire Unified Console ↔ Installer Manager update synchronisation:
            // 1. Console "Update" button delegates to the Installer Manager's centralised logic
            // 2. Installer Manager state changes flow back to the console tabs
            if (mainViewModel.StatusBar?.UnifiedConsole is { } unifiedConsole)
            {
                unifiedConsole.SetUpdateDelegate(installerManagerVm.UpdatePackageByIdAsync);
                unifiedConsole.SetLaunchGuard(installerManagerVm.MayLaunchAsync);

                installerManagerVm.InstallerUpdateStateChanged += (_, e) =>
                    unifiedConsole.OnExternalUpdateStateChanged(e);
            }
            startupProgress.Complete("installer-manager");
        }
        catch (Exception ex)
        {
            Serilog.Log.Error(ex, "Module registration failed: {Module}", "installer-manager");
            startupProgress.Fail("installer-manager", ex.Message);
        }
        await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(
            static () => { }, Avalonia.Threading.DispatcherPriority.Background);

        // LoRA Dataset Helper module - default on startup
        startupProgress.Begin("lora-dataset-helper");
        try
        {
            loraDatasetHelperVm = Services!.GetRequiredService<LoraDatasetHelperViewModel>();
            var loraDatasetHelperView = new LoraDatasetHelperView { DataContext = loraDatasetHelperVm };
            loraDatasetHelperModule = new ModuleItem(
                "LoRA Dataset Helper",
                "avares://DiffusionNexus.UI/Assets/LoraTrain.png",
                loraDatasetHelperView)
            {
                ViewModel = loraDatasetHelperVm
            };

            mainViewModel.RegisterModule(loraDatasetHelperModule);
            startupProgress.Complete("lora-dataset-helper");
        }
        catch (Exception ex)
        {
            Serilog.Log.Error(ex, "Module registration failed: {Module}", "lora-dataset-helper");
            startupProgress.Fail("lora-dataset-helper", ex.Message);
        }
        await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(
            static () => { }, Avalonia.Threading.DispatcherPriority.Background);

        // LoRA Viewer module
        startupProgress.Begin("lora-viewer");
        try
        {
            loraViewerVm = Services!.GetRequiredService<LoraViewerViewModel>();
            var loraViewerView = new LoraViewerView { DataContext = loraViewerVm };

            mainViewModel.RegisterModule(new ModuleItem(
                "LoRA Viewer",
                "avares://DiffusionNexus.UI/Assets/LoraSort.png",
                loraViewerView,
                isVisible: true)
            {
                ViewModel = loraViewerVm
            });
            startupProgress.Complete("lora-viewer");
        }
        catch (Exception ex)
        {
            Serilog.Log.Error(ex, "Module registration failed: {Module}", "lora-viewer");
            startupProgress.Fail("lora-viewer", ex.Message);
        }
        await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(
            static () => { }, Avalonia.Threading.DispatcherPriority.Background);

        // Generation Gallery module
        startupProgress.Begin("generation-gallery");
        try
        {
            generationGalleryVm = Services!.GetRequiredService<GenerationGalleryViewModel>();
            var generationGalleryView = new GenerationGalleryView { DataContext = generationGalleryVm };

            mainViewModel.RegisterModule(new ModuleItem(
                "Generation Gallery",
                "avares://DiffusionNexus.UI/Assets/GalleryView.png",
                generationGalleryView)
            {
                ViewModel = generationGalleryVm
            });
            startupProgress.Complete("generation-gallery");
        }
        catch (Exception ex)
        {
            Serilog.Log.Error(ex, "Module registration failed: {Module}", "generation-gallery");
            startupProgress.Fail("generation-gallery", ex.Message);
        }
        await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(
            static () => { }, Avalonia.Threading.DispatcherPriority.Background);

        // Diffusion Canvas module — local Z-Image-Turbo generation on an Invoke-AI-style canvas.
        // Gated behind DiffusionFeatureFlags.UseLocalDiffusionBackend so the module disappears
        // entirely when the local backend is disabled (e.g., for ComfyUI-only builds).
        // Also hidden by default in the sidebar; the obscure checkbox in the main window
        // (IsHiddenFeaturesEnabled) reveals it.
        if (DiffusionNexus.UI.Services.Diffusion.DiffusionFeatureFlags.UseLocalDiffusionBackend)
        {
            startupProgress.Begin("diffusion-canvas");
            try
            {
                var diffusionCanvasVm = Services!.GetRequiredService<DiffusionNexus.UI.ViewModels.DiffusionCanvas.DiffusionCanvasViewModel>();
                var diffusionCanvasView = new DiffusionNexus.UI.Views.DiffusionCanvas.DiffusionCanvasView
                {
                    DataContext = diffusionCanvasVm
                };

                var diffusionCanvasModule = new ModuleItem(
                    "Diffusion Canvas",
                    "avares://DiffusionNexus.UI/Assets/PromptEdit.png", // TODO: dedicated canvas icon
                    diffusionCanvasView,
                    isVisible: mainViewModel.IsHiddenFeaturesEnabled)
                {
                    ViewModel = diffusionCanvasVm
                };

                mainViewModel.RegisterModule(diffusionCanvasModule);
                mainViewModel.SetDiffusionCanvasModule(diffusionCanvasModule);

                startupProgress.Complete("diffusion-canvas");
            }
            catch (Exception ex)
            {
                Serilog.Log.Error(ex, "Module registration failed: {Module}", "diffusion-canvas");
                startupProgress.Fail("diffusion-canvas", ex.Message);
            }
        }
        await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(
            static () => { }, Avalonia.Threading.DispatcherPriority.Background);

        // Image Comparer module
        startupProgress.Begin("image-comparer");
        try
        {
            var datasetState = Services!.GetRequiredService<IDatasetState>();
            var thumbnailOrchestrator = Services!.GetService<IThumbnailOrchestrator>();
            var dialogService = Services!.GetRequiredService<IDialogService>();
            imageCompareVm = new ImageCompareViewModel(datasetState, thumbnailOrchestrator, dialogService);
            var imageCompareView = new ImageCompareView { DataContext = imageCompareVm };

            imageComparerModule = new ModuleItem(
                "Image Comparer",
                "avares://DiffusionNexus.UI/Assets/ImageComparer.png",
                imageCompareView)
            {
                ViewModel = imageCompareVm
            };

            mainViewModel.RegisterModule(imageComparerModule);
            startupProgress.Complete("image-comparer");
        }
        catch (Exception ex)
        {
            Serilog.Log.Error(ex, "Module registration failed: {Module}", "image-comparer");
            startupProgress.Fail("image-comparer", ex.Message);
        }
        await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(
            static () => { }, Avalonia.Threading.DispatcherPriority.Background);

        // Pipelines module — tile gallery of guided image pipelines (currently Anime-To-Real).
        startupProgress.Begin("workflows");
        try
        {
            pipelinesVm = Services!.GetRequiredService<PipelinesViewModel>();
            var pipelinesView = new PipelinesView { DataContext = pipelinesVm };

            pipelinesModule = new ModuleItem(
                "Workflows",
                "avares://DiffusionNexus.UI/Assets/HumanCogwheel.png",
                pipelinesView)
            {
                ViewModel = pipelinesVm
            };

            mainViewModel.RegisterModule(pipelinesModule);
            startupProgress.Complete("workflows");
        }
        catch (Exception ex)
        {
            Serilog.Log.Error(ex, "Module registration failed: {Module}", "workflows");
            startupProgress.Fail("workflows", ex.Message);
        }
        await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(
            static () => { }, Avalonia.Threading.DispatcherPriority.Background);

        // Settings module
        startupProgress.Begin("settings");
        try
        {
            settingsVm = Services!.GetRequiredService<SettingsViewModel>();
            var settingsView = new SettingsView { DataContext = settingsVm };

            settingsModule = new ModuleItem(
                "Settings",
                "avares://DiffusionNexus.UI/Assets/settings.png",
                settingsView)
            {
                ViewModel = settingsVm
            };

            mainViewModel.RegisterModule(settingsModule);
            startupProgress.Complete("settings");
        }
        catch (Exception ex)
        {
            Serilog.Log.Error(ex, "Module registration failed: {Module}", "settings");
            startupProgress.Fail("settings", ex.Message);
        }
        await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(
            static () => { }, Avalonia.Threading.DispatcherPriority.Background);

        // If any module failed to build, its slot is null: skip event wiring + data
        // load for the degraded app (the ready-check list shows which module died).
        if (installerManagerVm is not null && loraDatasetHelperVm is not null && loraViewerVm is not null
            && generationGalleryVm is not null && imageCompareVm is not null && pipelinesVm is not null
            && settingsVm is not null && settingsModule is not null && loraDatasetHelperModule is not null
            && imageComparerModule is not null && pipelinesModule is not null)
        {
            // Subscribe to navigation events
            var eventAggregator = Services!.GetRequiredService<IDatasetEventAggregator>();

            eventAggregator.NavigateToImageEditorRequested += (_, _) =>
            {
                mainViewModel.NavigateToModuleCommand.Execute(loraDatasetHelperModule);
            };

            eventAggregator.NavigateToBatchCropScaleRequested += (_, _) =>
            {
                mainViewModel.NavigateToModuleCommand.Execute(loraDatasetHelperModule);
            };

            eventAggregator.NavigateToBatchUpscaleRequested += (_, _) =>
            {
                mainViewModel.NavigateToModuleCommand.Execute(loraDatasetHelperModule);
            };

            eventAggregator.NavigateToCaptioningRequested += (_, _) =>
            {
                mainViewModel.NavigateToModuleCommand.Execute(loraDatasetHelperModule);
            };

            eventAggregator.NavigateToSettingsRequested += (_, e) =>
            {
                mainViewModel.NavigateToModuleCommand.Execute(settingsModule);
                if (e.Section == SettingsSection.ComfyUiServer)
                {
                    // Reset first so a second "change" click re-triggers the scroll.
                    settingsVm.IsComfyUiServerExpanded = false;
                    settingsVm.IsComfyUiServerExpanded = true;
                }
            };

            eventAggregator.NavigateToEngineFeaturesRequested += (_, e) =>
            {
                if (installerManagerModule is not null)
                    mainViewModel.NavigateToModuleCommand.Execute(installerManagerModule);
                // Engine not installed: the Installer Manager offers its install; the Features
                // dialog would only refuse.
                if (!e.InstallEngineOnly)
                    _ = installerManagerVm.OpenEngineFeaturesAsync(e.Preselect);
            };

            eventAggregator.NavigateToImageComparerRequested += (_, e) =>
            {
                imageCompareVm.LoadExternalImages(e.ImagePaths);
                mainViewModel.NavigateToModuleCommand.Execute(imageComparerModule);
            };

            eventAggregator.NavigateToWorkflowRequested += (_, e) =>
            {
                mainViewModel.NavigateToModuleCommand.Execute(pipelinesModule);
                _ = pipelinesVm.OpenWorkflowAsync(e.WorkflowId, e.ImagePaths);
            };

            // Load startup data sequentially to avoid concurrent DbContext access.
            // All scoped services share a single DiffusionNexusCoreDbContext instance
            // which is NOT thread-safe; fire-and-forget Execute() calls run concurrently.
            _ = LoadStartupDataAsync(
                mainViewModel,
                settingsVm,
                loraViewerVm,
                generationGalleryVm,
                installerManagerVm,
                loraDatasetHelperVm,
                startupProgress);
        }
        else
        {
            Serilog.Log.Warning("Skipping navigation wiring and startup data load: one or more modules failed to register.");
        }
    }

    /// <summary>
    /// Loads startup data for each module. Disclaimer and settings load first
    /// (needed by other modules), then independent modules load in parallel.
    /// Each service owns its own <see cref="DiffusionNexusCoreDbContext"/> via
    /// <c>IDbContextFactory</c>, so concurrent DB access is safe.
    /// </summary>
    private static async Task LoadStartupDataAsync(
        DiffusionNexusMainWindowViewModel mainViewModel,
        SettingsViewModel settingsVm,
        LoraViewerViewModel loraViewerVm,
        GenerationGalleryViewModel generationGalleryVm,
        InstallerManagerViewModel installerManagerVm,
        LoraDatasetHelperViewModel loraDatasetHelperVm,
        DiffusionNexus.UI.Services.Startup.StartupProgressService startupProgress)
    {
        try
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            static async Task Timed(System.Diagnostics.Stopwatch sw, string name, Func<Task> start)
            {
                var begin = sw.ElapsedMilliseconds;
                Serilog.Log.Information("LoadStartupData: {Phase} starting at +{Start}ms", name, begin);
                var task = start();
                var headEnd = sw.ElapsedMilliseconds;
                if (headEnd - begin > 50)
                    Serilog.Log.Information("LoadStartupData: {Phase} synchronous head took {Head}ms ON THE UI THREAD", name, headEnd - begin);
                await task;
                Serilog.Log.Information("LoadStartupData: {Phase} finished at +{End}ms ({Duration}ms total)", name, sw.ElapsedMilliseconds, sw.ElapsedMilliseconds - begin);
            }

            // Disclaimer + settings must complete first - other modules depend on them.
            await Timed(sw, "disclaimer", () => mainViewModel.CheckDisclaimerStatusAsync());
            await Timed(sw, "settings", () => settingsVm.LoadCommand.ExecuteAsync(null));

            // Remaining modules are independent - load in parallel.
            // NOTE: each command runs synchronously on the UI thread until its first
            // real await — the per-phase "synchronous head" stamps expose which load
            // is hogging the dispatcher.
            await Task.WhenAll(
                Timed(sw, "loraViewer", () => loraViewerVm.RefreshCommand.ExecuteAsync(null)),
                Timed(sw, "generationGallery", () => generationGalleryVm.LoadMediaCommand.ExecuteAsync(null)),
                Timed(sw, "installerManager", async () =>
                {
                    startupProgress.Begin("updates");
                    try
                    {
                        await installerManagerVm.LoadInstallationsCommand.ExecuteAsync(null);
                        startupProgress.Complete("updates");
                    }
                    catch (Exception ex)
                    {
                        startupProgress.Fail("updates", ex.Message);
                        throw;
                    }
                }),
                Timed(sw, "datasetStorageCheck", () => loraDatasetHelperVm.DatasetManagement
                    .CheckStorageConfigurationCommand.ExecuteAsync(null)),
                Timed(sw, "serverMessages", () => mainViewModel.LoadServerMessagesAsync()),
                Timed(sw, "communityLinks", () => mainViewModel.LoadCommunityLinksAsync()));
            Serilog.Log.Information("LoadStartupData: all phases complete at +{Total}ms", sw.ElapsedMilliseconds);
        }
        catch (Exception ex)
        {
            Serilog.Log.Error(ex, "Error during startup data loading");
        }
    }

    private void DisableAvaloniaDataAnnotationValidation()
    {
        var dataValidationPluginsToRemove =
            BindingPlugins.DataValidators.OfType<DataAnnotationsValidationPlugin>().ToArray();

        foreach (var plugin in dataValidationPluginsToRemove)
        {
            BindingPlugins.DataValidators.Remove(plugin);
        }
    }
}
