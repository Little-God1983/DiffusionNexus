using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Reflection;
using System.Text;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DiffusionNexus.Domain.Services;
using DiffusionNexus.Domain.Services.UnifiedLogging;
using DiffusionNexus.UI.Services;
using Microsoft.Extensions.DependencyInjection;

namespace DiffusionNexus.UI.ViewModels;

/// <summary>
/// ViewModel for the Unified Console that replaces both the Activity Log panel
/// and the Installer Manager's Process Console. Provides filtered log entries,
/// tracked task progress, and instance management accessible from any module.
/// </summary>
public partial class UnifiedConsoleViewModel : ViewModelBase, IDisposable
{
    private readonly IUnifiedLogger _logger;
    private readonly ITaskTracker _taskTracker;
    private PackageProcessManager? _processManager;
    private Services.Engine.IManagedEngineControl? _engine;
    private Services.Engine.EngineConsoleControl? _engineControl;
    private IServiceProvider? _serviceProvider;
    private IDatasetEventAggregator? _eventAggregator;
    private Func<int, Task>? _updatePackageFunc;
    private Func<int, Task<bool>>? _mayLaunchFunc;
    private readonly List<LogEntry> _allEntries = [];
    private readonly object _entriesLock = new();
    private IDisposable? _logSubscription;
    private bool _disposed;

    private readonly System.Collections.Concurrent.ConcurrentQueue<LogEntry> _pendingEntries = new();
    private int _flushScheduled;

    /// <summary>
    /// Test seam: how a pending log flush is scheduled onto the UI thread.
    /// Background priority lets bursts of process output coalesce into one pass
    /// instead of one dispatcher post per log line.
    /// </summary>
    internal Action<Action> ScheduleFlush { get; set; } =
        action => Dispatcher.UIThread.Post(action, DispatcherPriority.Background);

    #region Observable Properties

    [ObservableProperty]
    private ObservableCollection<LogEntry> _filteredEntries = [];

    [ObservableProperty]
    private ObservableCollection<TrackedTaskInfo> _activeTasks = [];

    [ObservableProperty]
    private ObservableCollection<TrackedTaskInfo> _taskHistory = [];

    // Level filters
    [ObservableProperty] private bool _showTrace;
    [ObservableProperty] private bool _showDebug;
    [ObservableProperty] private bool _showInfo = true;
    [ObservableProperty] private bool _showWarning = true;
    [ObservableProperty] private bool _showError = true;

    // Category filter
    [ObservableProperty]
    private LogCategory? _categoryFilter;

    // Task filter – when set, show only entries linked to this task
    [ObservableProperty]
    private string? _taskIdFilter;

    // Search
    [ObservableProperty]
    private string? _searchText;

    // Stats
    [ObservableProperty] private int _totalEntryCount;
    [ObservableProperty] private int _warningCount;
    [ObservableProperty] private int _errorCount;
    [ObservableProperty] private bool _hasActiveTasks;

    // Panel state
    [ObservableProperty] private bool _isPanelOpen;

    /// <summary>
    /// Raised when the console panel should be opened (e.g., when launching an instance).
    /// The StatusBarViewModel subscribes to this to sync its own IsLogPanelOpen.
    /// </summary>
    public event EventHandler? PanelOpenRequested;

    // Instance tabs
    [ObservableProperty]
    private ObservableCollection<InstanceTabItem> _instanceTabs = [];

    [ObservableProperty]
    private InstanceTabItem? _selectedInstance;

    [ObservableProperty]
    private bool _hasInstances;

    [ObservableProperty]
    private bool _hasRunningInstances;

    #endregion

    /// <summary>
    /// Available categories for the filter dropdown.
    /// </summary>
    public IReadOnlyList<LogCategory?> AvailableCategories { get; } =
        [null, .. Enum.GetValues<LogCategory>()];

    public UnifiedConsoleViewModel(IUnifiedLogger logger, ITaskTracker taskTracker)
    {
        _logger = logger;
        _taskTracker = taskTracker;

        // Subscribe to live log stream
        _logSubscription = _logger.LogStream.Subscribe(new LogObserver(this));

        // Subscribe to task changes
        _taskTracker.TaskChanged += OnTaskChanged;

        // Load existing entries
        LoadExistingEntries();
    }

    /// <summary>
    /// Initializes instance management with process manager and service provider.
    /// Called after construction when DI services are available.
    /// </summary>
    public void InitializeInstanceManagement(PackageProcessManager processManager, IServiceProvider serviceProvider)
    {
        ArgumentNullException.ThrowIfNull(processManager);
        ArgumentNullException.ThrowIfNull(serviceProvider);

        if (_processManager is not null) return;

        _processManager = processManager;
        _serviceProvider = serviceProvider;

        // Wire process manager events
        _processManager.RunningStateChanged += OnInstanceRunningStateChanged;
        _processManager.WebUrlDetected += OnInstanceWebUrlDetected;

        // The Engine is not a launched package (its row has no executable): its tile drives the
        // managed engine instead, and follows it whoever starts or stops it (#610).
        _engine = serviceProvider.GetService<Services.Engine.IManagedEngineControl>();
        var engineRoots = serviceProvider.GetService<Services.Engine.IEngineRootResolver>();
        if (_engine is not null && engineRoots is not null)
        {
            _engineControl = new Services.Engine.EngineConsoleControl(
                _engine, engineRoots, serviceProvider.GetService<IDialogService>(), _logger);
            _engine.StateChanged += OnEngineStateChanged;
        }

        // Refresh the docked-instance bar when the Installer Manager adds or
        // removes a package — otherwise InstanceTabs stays stale until restart.
        _eventAggregator = serviceProvider.GetService<IDatasetEventAggregator>();
        if (_eventAggregator is not null)
        {
            _eventAggregator.InstallerPackagesChanged += OnInstallerPackagesChanged;
        }

        // Load installed packages
        _ = LoadInstancesAsync();
    }

    private void OnInstallerPackagesChanged(object? sender, InstallerPackagesChangedEventArgs e)
    {
        _ = RefreshInstancesAsync();
    }

    #region Initialization

    private void LoadExistingEntries()
    {
        var existing = _logger.GetEntries();
        lock (_entriesLock)
        {
            _allEntries.AddRange(existing);
        }
        UpdateCounts();
        ApplyFilters();
    }

    #endregion

    #region Log Stream Handling

    private void OnLogEntryReceived(LogEntry entry)
    {
        _pendingEntries.Enqueue(entry);
        if (Interlocked.CompareExchange(ref _flushScheduled, 1, 0) == 0)
            ScheduleFlush(FlushPendingLogEntries);
    }

    private void FlushPendingLogEntries()
    {
        // Reset the gate BEFORE draining: an entry arriving mid-drain schedules
        // the next flush instead of being stranded in the queue.
        Interlocked.Exchange(ref _flushScheduled, 0);

        var drained = new List<LogEntry>();
        while (_pendingEntries.TryDequeue(out var entry))
            drained.Add(entry);
        if (drained.Count == 0) return;

        lock (_entriesLock)
        {
            _allEntries.AddRange(drained);
        }
        UpdateCounts();

        foreach (var entry in drained)
        {
            if (ShouldInclude(entry))
                FilteredEntries.Add(entry);
        }
    }

    #endregion

    #region Task Tracking

    private void OnTaskChanged(object? sender, TrackedTaskInfo info)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (info.IsTerminal)
            {
                // Move from active to history
                var existing = FindActiveTask(info.TaskId);
                if (existing is not null) ActiveTasks.Remove(existing);

                // Add to history (avoid duplicates)
                if (!TaskHistory.Any(t => t.TaskId == info.TaskId))
                    TaskHistory.Insert(0, info);
            }
            else
            {
                // Update or add to active tasks
                var existing = FindActiveTask(info.TaskId);
                if (existing is null)
                {
                    ActiveTasks.Add(info);
                }
                else
                {
                    existing.Status = info.Status;
                    existing.Progress = info.Progress;
                    existing.StatusText = info.StatusText;
                    existing.CompletedAt = info.CompletedAt;
                }
            }

            HasActiveTasks = ActiveTasks.Count > 0;
        });
    }

    private TrackedTaskInfo? FindActiveTask(string taskId)
        => ActiveTasks.FirstOrDefault(t => t.TaskId == taskId);

    #endregion

    #region Filtering

    private bool ShouldInclude(LogEntry entry)
    {
        // Level filter
        var levelOk = entry.Level switch
        {
            LogLevel.Trace => ShowTrace,
            LogLevel.Debug => ShowDebug,
            LogLevel.Info => ShowInfo,
            LogLevel.Warning => ShowWarning,
            LogLevel.Error or LogLevel.Fatal => ShowError,
            _ => true
        };
        if (!levelOk) return false;

        // Category filter
        if (CategoryFilter.HasValue && entry.Category != CategoryFilter.Value)
            return false;

        // Task filter
        if (!string.IsNullOrEmpty(TaskIdFilter) && entry.TaskId != TaskIdFilter)
            return false;

        // Instance filter: when an instance tab is selected, match entries whose Source
        // contains either "Instance:{id}" (fallback format) or the instance name
        // (task-handle format). This replaces the old SearchText-based approach that
        // broke because process stdout lines don't contain the package name.
        if (SelectedInstance is not null)
        {
            var idPattern = $"Instance:{SelectedInstance.PackageId}";
            var namePattern = SelectedInstance.Name;
            if (!entry.Source.Contains(idPattern, StringComparison.OrdinalIgnoreCase) &&
                !entry.Source.Contains(namePattern, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        // Text search
        if (!string.IsNullOrWhiteSpace(SearchText))
        {
            var search = SearchText;
            if (!entry.Message.Contains(search, StringComparison.OrdinalIgnoreCase) &&
                !(entry.Detail?.Contains(search, StringComparison.OrdinalIgnoreCase) ?? false) &&
                !entry.Source.Contains(search, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return true;
    }

    private void ApplyFilters()
    {
        FilteredEntries.Clear();
        LogEntry[] snapshot;
        lock (_entriesLock)
        {
            snapshot = [.. _allEntries];
        }
        foreach (var entry in snapshot.Where(ShouldInclude))
        {
            FilteredEntries.Add(entry);
        }
    }

    private void UpdateCounts()
    {
        lock (_entriesLock)
        {
            TotalEntryCount = _allEntries.Count;
            WarningCount = _allEntries.Count(e => e.Level == LogLevel.Warning);
            ErrorCount = _allEntries.Count(e => e.Level is LogLevel.Error or LogLevel.Fatal);
        }
    }

    // Re-apply filters when any filter property changes
    partial void OnShowTraceChanged(bool value) => ApplyFilters();
    partial void OnShowDebugChanged(bool value) => ApplyFilters();
    partial void OnShowInfoChanged(bool value) => ApplyFilters();
    partial void OnShowWarningChanged(bool value) => ApplyFilters();
    partial void OnShowErrorChanged(bool value) => ApplyFilters();
    partial void OnCategoryFilterChanged(LogCategory? value)
    {
        // When the user explicitly switches the category away from InstanceManagement
        // (e.g. picks "All Categories"), also drop the instance-tab selection so
        // app-level entries — which carry their own source contexts, not the instance
        // name/id — become visible again. Without this the user picks "All Categories"
        // but ShouldInclude still demands a matching SelectedInstance source.
        if (value != LogCategory.InstanceManagement && SelectedInstance is not null)
        {
            foreach (var t in InstanceTabs) t.IsSelected = false;
            SelectedInstance = null; // ApplyFilters will run via OnSelectedInstanceChanged
            return;
        }

        ApplyFilters();
    }
    partial void OnTaskIdFilterChanged(string? value) => ApplyFilters();
    partial void OnSearchTextChanged(string? value) => ApplyFilters();
    partial void OnSelectedInstanceChanged(InstanceTabItem? value) => ApplyFilters();

    #endregion

    #region Commands

    [RelayCommand]
    private void ClearLog()
    {
        _logger.Clear();
        lock (_entriesLock) _allEntries.Clear();
        FilteredEntries.Clear();
        UpdateCounts();
    }

    [RelayCommand]
    private void ShowAll()
    {
        ShowTrace = true;
        ShowDebug = true;
        ShowInfo = true;
        ShowWarning = true;
        ShowError = true;
        CategoryFilter = null;
        TaskIdFilter = null;
        SearchText = null;

        // Clear instance selection
        foreach (var t in InstanceTabs) t.IsSelected = false;
        SelectedInstance = null;
    }

    [RelayCommand]
    private void ShowErrorsOnly()
    {
        ShowTrace = false;
        ShowDebug = false;
        ShowInfo = false;
        ShowWarning = true;
        ShowError = true;
    }

    [RelayCommand]
    private void CancelTask(TrackedTaskInfo? task)
    {
        if (task is not null)
            _taskTracker.CancelTask(task.TaskId);
    }

    [RelayCommand]
    private void FilterByTask(TrackedTaskInfo? task)
    {
        TaskIdFilter = task?.TaskId;
    }

    [RelayCommand]
    private void ClearTaskFilter()
    {
        TaskIdFilter = null;
    }

    [RelayCommand]
    private void TogglePanel()
    {
        IsPanelOpen = !IsPanelOpen;
    }

    [RelayCommand]
    private async Task ExportLogAsync()
    {
        var dialogService = _serviceProvider?.GetService<IDialogService>();
        if (dialogService is null) return;

        var timestamp = DateTime.Now.ToString("yyyy-MM-dd_HHmmss");
        var path = await dialogService.ShowSaveFileDialogAsync(
            "Export Log",
            $"DiffusionNexus_Log_{timestamp}.txt",
            "Text files (*.txt)|*.txt|All files (*.*)|*.*");

        if (string.IsNullOrEmpty(path)) return;

        try
        {
            var content = FormatLogEntries(FilteredEntries);
            await File.WriteAllTextAsync(path, content);
            _logger.Info(LogCategory.General, "UnifiedConsole", $"Log exported to {path}");
        }
        catch (Exception ex)
        {
            _logger.Error(LogCategory.General, "UnifiedConsole", $"Failed to export log: {ex.Message}", ex);
        }
    }

    /// <summary>
    /// Copies the currently filtered log entries to the system clipboard.
    /// </summary>
    [RelayCommand]
    private async Task CopyLogToClipboardAsync()
    {
        var content = FormatLogEntries(FilteredEntries);
        if (string.IsNullOrEmpty(content)) return;

        if (_clipboardFunc is not null)
        {
            try
            {
                await _clipboardFunc(content);
                _logger.Info(LogCategory.General, "UnifiedConsole",
                    $"Copied {FilteredEntries.Count} log entries to clipboard");
            }
            catch (Exception ex)
            {
                _logger.Error(LogCategory.General, "UnifiedConsole",
                    $"Failed to copy to clipboard: {ex.Message}", ex);
            }
        }
    }

    /// <summary>
    /// Delegate set by the View to perform clipboard operations via TopLevel.
    /// </summary>
    private Func<string, Task>? _clipboardFunc;

    /// <summary>
    /// Registers the clipboard write function from the View (which has access to TopLevel).
    /// </summary>
    public void RegisterClipboardHandler(Func<string, Task> clipboardFunc)
    {
        _clipboardFunc = clipboardFunc;
    }

    /// <summary>
    /// Formats log entries into a human-readable text block for export or clipboard.
    /// </summary>
    private static string FormatLogEntries(IEnumerable<LogEntry> entries)
    {
        var version = Assembly.GetExecutingAssembly()
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0.0.0";

        var sb = new StringBuilder();
        sb.AppendLine($"DiffusionNexus Log Export — v{version} — {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        sb.AppendLine(new string('─', 80));

        foreach (var entry in entries)
        {
            sb.Append($"[{entry.Timestamp:yyyy-MM-dd HH:mm:ss}] ");
            sb.Append($"{entry.LevelAbbreviation} ");
            sb.Append($"[{entry.Category}] ");
            sb.Append($"{entry.Source}: ");
            sb.AppendLine(entry.Message);

            if (!string.IsNullOrEmpty(entry.Detail))
            {
                foreach (var line in entry.Detail.Split('\n'))
                {
                    sb.Append("    ");
                    sb.AppendLine(line.TrimEnd());
                }
            }

            if (entry.Exception is not null)
            {
                sb.Append("    Exception: ");
                sb.AppendLine(entry.Exception.ToString());
            }
        }

        return sb.ToString();
    }

    #endregion

    #region Instance Management

    // The packages that are being updated, and whether each still has an update: rebuilt tabs take it
    // over from here. UI thread only.
    private readonly Dictionary<int, bool> _updatingPackages = [];

    private async Task LoadInstancesAsync()
    {
        if (_serviceProvider is null) return;

        try
        {
            using var scope = _serviceProvider.CreateScope();
            var unitOfWork = scope.ServiceProvider.GetRequiredService<DataAccess.UnitOfWork.IUnitOfWork>();
            var packages = await unitOfWork.InstallerPackages.GetAllAsync();

            Dispatcher.UIThread.Post(() =>
            {
                InstanceTabs.Clear();
                foreach (var package in packages)
                {
                    var tab = new InstanceTabItem(package.Id, package.Name, package.Type)
                    {
                        IsDefault = package.IsDefault,
                        InstallationPath = package.InstallationPath,
                        IsUpdateAvailable = package.IsUpdateAvailable,
                        IsMissing = !Directory.Exists(package.InstallationPath),
                        IsEngine = package.IsAppManaged
                    };

                    // Restore running state if the process is still alive (the Engine's: below)
                    if (!tab.IsEngine && _processManager?.IsRunning(package.Id) == true)
                    {
                        tab.IsRunning = true;
                        tab.DetectedWebUrl = _processManager.GetDetectedUrl(package.Id);
                    }

                    if (_updatingPackages.TryGetValue(package.Id, out var updateAvailable))
                    {
                        tab.IsUpdating = true;
                        tab.IsUpdateAvailable = updateAvailable;
                    }

                    InstanceTabs.Add(tab);
                }
                HasInstances = InstanceTabs.Count > 0;
                ApplyEngineState();   // also sets HasRunningInstances

                // Check for updates in the background after loading
                _ = CheckAllForUpdatesAsync();
            });
        }
        catch (Exception ex)
        {
            Serilog.Log.Error(ex, "UnifiedConsole: Failed to load instances");
        }
    }

    /// <summary>
    /// Reloads the instance list. Call after adding/removing installations.
    /// </summary>
    public Task RefreshInstancesAsync() => LoadInstancesAsync();

    [RelayCommand]
    private void LaunchInstance(InstanceTabItem? tab)
    {
        if (tab is null || _processManager is null || _serviceProvider is null) return;

        if (tab.IsEngine)
        {
            if (_engineControl is null || _engine?.IsStarting == true || _engine?.IsRunning == true) return;
            // Like a launched package: open the panel on this instance's output. Done here, not on
            // the state change, so the Canvas starting the Engine on demand opens nothing.
            PanelOpenRequested?.Invoke(this, EventArgs.Empty);
            if (SelectedInstance?.PackageId != tab.PackageId) FilterByInstance(tab);
            _ = _engineControl.StartAsync();
            return;
        }

        if (_processManager.IsRunning(tab.PackageId)) return;

        // Panel open + filter happens in OnInstanceRunningStateChanged
        // when PackageProcessManager fires RunningStateChanged.
        _ = LaunchInstanceCoreAsync(tab);
    }

    private async Task LaunchInstanceCoreAsync(InstanceTabItem tab)
    {
        try
        {
            if (_mayLaunchFunc is not null && !await _mayLaunchFunc(tab.PackageId)) return;

            using var scope = _serviceProvider!.CreateScope();
            var unitOfWork = scope.ServiceProvider.GetRequiredService<DataAccess.UnitOfWork.IUnitOfWork>();
            var package = await unitOfWork.InstallerPackages.GetByIdAsync(tab.PackageId);
            if (package is null) return;

            if (string.IsNullOrWhiteSpace(package.ExecutablePath)) return;

            var fullPath = Path.Combine(package.InstallationPath, package.ExecutablePath);
            if (!File.Exists(fullPath)) return;

            _processManager!.Launch(package.Id, fullPath, package.InstallationPath, package.Arguments, package.Type);
        }
        catch (Exception ex)
        {
            Serilog.Log.Error(ex, "UnifiedConsole: Failed to launch instance {Id}", tab.PackageId);
        }
    }

    [RelayCommand]
    private async Task StopInstanceAsync(InstanceTabItem? tab)
    {
        if (tab is null || _processManager is null) return;
        if (tab.IsEngine)
        {
            // Not awaited, like Start: the command is shared by every tab, and awaiting the Engine's
            // confirmation dialog would grey out Stop on all of them meanwhile.
            if (_engineControl is not null) _ = _engineControl.StopAsync();
            return;
        }
        await _processManager.StopAsync(tab.PackageId);
    }

    [RelayCommand]
    private async Task RestartInstanceAsync(InstanceTabItem? tab)
    {
        if (tab is null || _processManager is null) return;
        if (tab.IsEngine)
        {
            // Not awaited: a restart includes a start of up to two minutes (see StopInstanceAsync).
            if (_engineControl is not null) _ = _engineControl.RestartAsync();
            return;
        }

        if (_mayLaunchFunc is not null && !await _mayLaunchFunc(tab.PackageId)) return;
        await _processManager.RestartAsync(tab.PackageId);
    }

    [RelayCommand]
    private void OpenInstanceWebUi(InstanceTabItem? tab)
    {
        if (tab is null || string.IsNullOrWhiteSpace(tab.DetectedWebUrl)) return;

        try
        {
            // TODO: Linux Implementation - use xdg-open on Linux
            Process.Start(new ProcessStartInfo(tab.DetectedWebUrl) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Serilog.Log.Error(ex, "Failed to open Web UI at {Url}", tab.DetectedWebUrl);
        }
    }

    [RelayCommand]
    private async Task UpdateInstanceAsync(InstanceTabItem? tab)
    {
        if (tab is null) return;

        if (_updatePackageFunc is null)
        {
            _logger.Log(LogLevel.Warning, LogCategory.InstanceManagement, tab.Name,
                "Update delegate not configured — update cannot proceed.");
            return;
        }

        // Open the panel so the user can follow progress
        IsPanelOpen = true;
        PanelOpenRequested?.Invoke(this, EventArgs.Empty);

        // Delegate to the centralised update logic in InstallerManagerViewModel.
        // State sync (IsUpdating, IsUpdateAvailable, etc.) flows back through
        // the InstallerUpdateStateChanged event wired in App.axaml.cs.
        await _updatePackageFunc(tab.PackageId);
    }

    /// <summary>
    /// Registers the delegate that performs the actual package update.
    /// Wired in App.axaml.cs to route through <c>InstallerManagerViewModel.UpdatePackageByIdAsync</c>.
    /// </summary>
    public void SetUpdateDelegate(Func<int, Task> updateFunc)
    {
        _updatePackageFunc = updateFunc;
    }

    /// <summary>
    /// Registers the question whether a package may be started now. Wired in App.axaml.cs to
    /// <c>InstallerManagerViewModel.MayLaunchAsync</c>, which knows the folders that are being updated:
    /// a tab only knows its own update, not one of another entry of the same folder.
    /// </summary>
    public void SetLaunchGuard(Func<int, Task<bool>> mayLaunchFunc)
    {
        _mayLaunchFunc = mayLaunchFunc;
    }

    /// <summary>
    /// Handles update state changes from the Installer Manager so the console tabs stay in sync.
    /// </summary>
    public void OnExternalUpdateStateChanged(InstallerUpdateStateEventArgs e)
    {
        ArgumentNullException.ThrowIfNull(e);

        Dispatcher.UIThread.Post(() =>
        {
            if (e.IsUpdating)
                _updatingPackages[e.PackageId] = e.IsUpdateAvailable;
            else
                _updatingPackages.Remove(e.PackageId);

            var tab = InstanceTabs.FirstOrDefault(t => t.PackageId == e.PackageId);
            if (tab is null) return;

            tab.IsUpdating = e.IsUpdating;
            tab.IsUpdateAvailable = e.IsUpdateAvailable;

            if (e.UpdateSummary is not null)
                tab.UpdateSummary = e.UpdateSummary;
        });
    }

    /// <summary>
    /// Checks all instances for available updates in parallel.
    /// </summary>
    private async Task CheckAllForUpdatesAsync()
    {
        var tasks = InstanceTabs.Select(tab => CheckForUpdatesAsync(tab));
        await Task.WhenAll(tasks);
    }

    private async Task CheckForUpdatesAsync(InstanceTabItem tab)
    {
        var updateService = ResolveUpdateService(tab.Type);

        // The running update says itself what is left to update when it ends.
        if (updateService is null || tab.IsUpdating) return;

        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var result = await updateService.CheckForUpdatesAsync(tab.InstallationPath, ct: cts.Token);
            Dispatcher.UIThread.Post(() =>
            {
                if (tab.IsUpdating) return;

                tab.IsUpdateAvailable = result.IsUpdateAvailable;
                tab.UpdateSummary = result.Summary;
            });

            if (result.IsUpdateAvailable)
            {
                Serilog.Log.Information("Update available for {Name}: {Summary}",
                    tab.Name, result.Summary);
            }
        }
        catch (OperationCanceledException)
        {
            Serilog.Log.Warning("Update check timed out for {Name} at {Path}",
                tab.Name, tab.InstallationPath);
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "Update check failed for {Name} at {Path}",
                tab.Name, tab.InstallationPath);
        }
    }

    private IInstallerUpdateService? ResolveUpdateService(Domain.Enums.InstallerType type)
    {
        if (_serviceProvider is null) return null;

        var services = _serviceProvider.GetServices<IInstallerUpdateService>();
        return services.FirstOrDefault(s => s.SupportedTypes.Contains(type));
    }

    [RelayCommand]
    private void FilterByInstance(InstanceTabItem? tab)
    {
        if (tab is null || (SelectedInstance is not null && SelectedInstance.PackageId == tab.PackageId))
        {
            // Deselect: clear instance filter and show all
            foreach (var t in InstanceTabs) t.IsSelected = false;
            SelectedInstance = null;
            SearchText = null;
            CategoryFilter = null;
        }
        else
        {
            // Select this tab and filter the log to its output.
            // SelectedInstance-based filtering in ShouldInclude matches entries
            // by both "Instance:{id}" and "Instance: {name}" source patterns.
            // SearchText is left clear so the user can still search within the output.
            foreach (var t in InstanceTabs) t.IsSelected = false;
            tab.IsSelected = true;
            SelectedInstance = tab;
            CategoryFilter = LogCategory.InstanceManagement;
            SearchText = null;
        }
    }

    private void OnInstanceRunningStateChanged(int packageId, bool running)
    {
        Dispatcher.UIThread.Post(() =>
        {
            var tab = InstanceTabs.FirstOrDefault(t => t.PackageId == packageId);
            if (tab is null) return;

            tab.IsRunning = running;
            HasRunningInstances = InstanceTabs.Any(t => t.IsRunning);

            if (running)
            {
                // Auto-open the console panel and filter to this instance,
                // regardless of whether the launch came from the Installer Manager
                // cards or from the Unified Console tabs.
                PanelOpenRequested?.Invoke(this, EventArgs.Empty);
                FilterByInstance(tab);
            }
            else
            {
                tab.DetectedWebUrl = null;
            }
        });
    }

    /// <summary>
    /// Every Engine tab shows the engine's current state (an old build could leave two app-managed
    /// rows): running, or starting, whoever started it (this tile, the Canvas, a pending restart).
    /// Read from the engine when applied: reports from different threads can arrive out of order.
    /// No Web UI for the app-owned Engine: work queued in that page would be invisible to Stop's
    /// "ask first while a generation runs". Internal for tests.
    /// </summary>
    internal void ApplyEngineState()
    {
        var running = _engine?.IsRunning == true;
        var starting = _engine?.IsStarting == true;
        foreach (var tab in InstanceTabs.Where(t => t.IsEngine))
        {
            tab.IsRunning = running;
            tab.IsStarting = starting;
            tab.DetectedWebUrl = null;
        }
        HasRunningInstances = InstanceTabs.Any(t => t.IsRunning);
    }

    // The Engine started or stopped, from this tile, the Canvas, the app's shutdown or on its own.
    // No panel opening here: a start from this tile already opened it (LaunchInstance).
    private void OnEngineStateChanged() => Dispatcher.UIThread.Post(ApplyEngineState);

    private void OnInstanceWebUrlDetected(int packageId, string url)
    {
        Dispatcher.UIThread.Post(() =>
        {
            var tab = InstanceTabs.FirstOrDefault(t => t.PackageId == packageId);
            if (tab is not null)
                tab.DetectedWebUrl = url;
        });
    }

    #endregion

    #region IDisposable

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _logSubscription?.Dispose();
        _taskTracker.TaskChanged -= OnTaskChanged;

        if (_processManager is not null)
        {
            _processManager.RunningStateChanged -= OnInstanceRunningStateChanged;
            _processManager.WebUrlDetected -= OnInstanceWebUrlDetected;
        }

        if (_engine is not null)
            _engine.StateChanged -= OnEngineStateChanged;

        if (_eventAggregator is not null)
        {
            _eventAggregator.InstallerPackagesChanged -= OnInstallerPackagesChanged;
        }

        GC.SuppressFinalize(this);
    }

    #endregion

    /// <summary>
    /// Bridge from IObservable to the ViewModel's handler.
    /// </summary>
    private sealed class LogObserver(UnifiedConsoleViewModel vm) : IObserver<LogEntry>
    {
        public void OnCompleted() { }
        public void OnError(Exception error) { }
        public void OnNext(LogEntry value) => vm.OnLogEntryReceived(value);
    }
}
