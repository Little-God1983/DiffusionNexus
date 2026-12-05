using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DiffusionNexus.Domain.Entities;
using DiffusionNexus.Domain.Enums;
using DiffusionNexus.Domain.Models;
using DiffusionNexus.Domain.Services;
using DiffusionNexus.Domain.Services.UnifiedLogging;
using DiffusionNexus.UI.Services;
using DiffusionNexus.UI.Utilities;
using DiffusionNexus.UI.ViewModels.Controls;
using Serilog;
using System.Text.Json;

namespace DiffusionNexus.UI.ViewModels;

/// <summary>
/// ViewModel for the Generation Gallery mosaic gallery.
/// </summary>
public partial class GenerationGalleryViewModel : BusyViewModelBase, IThumbnailAware
{
    private static readonly ILogger Logger = Log.ForContext<GenerationGalleryViewModel>();
    private readonly IAppSettingsService? _settingsService;
    private readonly IDatasetEventAggregator? _eventAggregator;
    private readonly IDatasetState? _datasetState;
    private readonly IVideoThumbnailService? _videoThumbnailService;
    private readonly IThumbnailOrchestrator? _thumbnailOrchestrator;
    private readonly IImageFavoritesService? _favoritesService;
    private readonly ITagIndexService? _tagIndexService;
    private readonly ITaskTracker? _taskTracker;
    private readonly List<GenerationGalleryMediaItemViewModel> _allMediaItems = [];

    private GenerationGalleryMediaItemViewModel? _lastClickedItem;
    private int _selectionCount;
    private bool _isUpdatingGroupingOptions;
    private Task _lastSortTask = Task.CompletedTask;
    private bool _isLoadingMore;

    /// <summary>
    /// Monotonic version stamp for filter/sort passes. Incremented at the
    /// start of every <see cref="ApplySortingAndGroupingAsync"/>; a pass whose
    /// stamp is no longer current discards its results instead of publishing
    /// them. Needed because passes are fire-and-forget and — with a tag/NSFW
    /// filter active — now contain a DB query of variable latency, so an older
    /// pass can finish after a newer one and would otherwise paint stale
    /// results for a filter set the chips no longer describe.
    /// </summary>
    private int _sortGeneration;

    /// <summary>
    /// Makes the stamp check and the publish of a pass one step. In the app
    /// every pass resumes on the UI thread, so nothing can run between the
    /// two and this lock is never contended. Without a UI thread (the unit
    /// tests) two passes resume on two pool threads, and an older pass that
    /// passed its check could otherwise publish over a newer one that started
    /// and finished in between (#686).
    /// It also guards the tag-cloud entry list and <see cref="ActiveTagFilters"/>,
    /// which the cloud refresh reads while the chip commands change them.
    /// Change and property notifications are raised while it is held, so a
    /// handler must never wait on other work that needs it.
    /// </summary>
    private readonly object _publishLock = new();

    /// <summary>
    /// Memoized tag-search results keyed by the (tag filters, NSFW mode)
    /// combination that produced them. The filter pipeline re-runs on every
    /// filename keystroke and every sort/date/favorites change — none of
    /// which alter tag inputs — so without this each keystroke re-issued the
    /// full correlated-EXISTS SQLite query. Invalidated whenever the
    /// underlying index data changes (build, prune).
    /// One immutable record in one field, so a pass reads or replaces key and
    /// results together: off the UI thread (the unit tests) two passes can
    /// run this part at the same time, and three separate fields let one pass
    /// read the other's results under its own key (#686).
    /// </summary>
    private TagSearchMemo? _tagSearchMemo;

    /// <summary>
    /// Raised by every <see cref="InvalidateTagSearchCache"/>. A pass records
    /// the value before it queries and stamps its memo with it; a memo whose
    /// stamp is not current is a miss. Without the stamp, a lookup that was
    /// still running when the index changed wrote its pre-change answer back
    /// after the invalidation, and the next pass with the same filters (a sort
    /// change, a keystroke) showed it (#686).
    /// </summary>
    private int _tagSearchMemoVersion;

    private sealed record TagSearchMemo(string Key, int Version, HashSet<string>? TagMatches, HashSet<string>? KnownNsfwPaths);

    /// <summary>Set by a filter pass that failed closed, cleared by the next one that did not.</summary>
    private const string TagFilterUnavailableMessage =
        "Tag filter unavailable — the tag index could not be queried. Clear filters to show all images.";

    /// <summary>
    /// Cancels the running index build. Non-null only for the duration of one
    /// <see cref="BuildTagIndexAsync"/> call; created and disposed there, and
    /// only ever touched from the UI thread (the build's completion path and
    /// <see cref="CancelTagIndex"/> both run there), so there is no window
    /// where cancelling races the dispose.
    /// </summary>
    private CancellationTokenSource? _tagIndexCts;

    /// <summary>
    /// The chain of fire-and-forget index-prune calls started by
    /// <see cref="RemoveMediaItem"/>. Chained rather than fanned out so a bulk
    /// delete does not open one DB context per file simultaneously, and so
    /// <see cref="WaitForTagIndexPruneAsync"/> can wait for all of them.
    /// </summary>
    private Task _lastTagIndexPruneTask = Task.CompletedTask;

    /// <summary>
    /// How many gallery folders were enabled at the last load. Kept so the
    /// empty-state message can be recomputed on every filter pass, not only
    /// when media is (re)loaded. See <see cref="UpdateNoMediaMessage"/>.
    /// </summary>
    private int _enabledSourceCount;

    /// <summary>
    /// Number of items to render in the first batch when the gallery opens.
    /// Keeps the initial UI layout fast (&lt;100ms) regardless of total item count.
    /// </summary>
    private const int InitialPageSize = 50;

    /// <summary>
    /// Number of additional items to add when the user scrolls near the bottom.
    /// </summary>
    private const int PageIncrement = 50;

    public GenerationGalleryViewModel()
    {
        _settingsService = null;
        _eventAggregator = null;
        _datasetState = null;
        _videoThumbnailService = null;
        UpdateGroupingOptions();
        LoadDesignData();
    }

    public GenerationGalleryViewModel(
        IAppSettingsService settingsService,
        IDatasetEventAggregator eventAggregator,
        IDatasetState datasetState,
        IVideoThumbnailService? videoThumbnailService,
        IThumbnailOrchestrator? thumbnailOrchestrator = null,
        IImageFavoritesService? favoritesService = null,
        ITagIndexService? tagIndexService = null,
        ITaskTracker? taskTracker = null)
    {
        _settingsService = settingsService ?? throw new ArgumentNullException(nameof(settingsService));
        _eventAggregator = eventAggregator ?? throw new ArgumentNullException(nameof(eventAggregator));
        _datasetState = datasetState ?? throw new ArgumentNullException(nameof(datasetState));
        _videoThumbnailService = videoThumbnailService;
        _thumbnailOrchestrator = thumbnailOrchestrator;
        _favoritesService = favoritesService;
        _tagIndexService = tagIndexService;
        _taskTracker = taskTracker;

        // Both toolbars are the SAME reusable component the workflow result strips use, so "Add
        // Selected To…" and "Send Selected To…" behave identically everywhere. They're split into two
        // instances only because they need different source sets: Add takes ALL selected media (datasets
        // hold videos too), while the Send destinations are image-only. DialogService is propagated by
        // the view once a window exists.
        AddActions = new ImageActionsViewModel(_datasetState, _eventAggregator, _videoThumbnailService, _settingsService)
        {
            ShowSendToImageEditor = false,
            ShowSendToComparer = false,
            ShowSendToBatchUpscale = false,
            ShowSendToBatchCrop = false,
            ShowSendToCaptioning = false,
            ShowSendToWorkflows = false,
            PathProvider = () => Task.FromResult(new ImageActionPaths(
                MediaItems.Where(item => item.IsSelected)
                          .Select(item => item.FilePath)
                          .Where(File.Exists)
                          .ToList())),
        };
        // A move relocates the files out of the gallery folder; drop those tiles from the view.
        AddActions.FilesMoved += OnActionsFilesMoved;

        SendActions = new ImageActionsViewModel(_datasetState, _eventAggregator, _videoThumbnailService, _settingsService)
        {
            ShowAddToDataset = false,
            ShowAddToTrainingRun = false,
            PathProvider = () => Task.FromResult(new ImageActionPaths(
                MediaItems.Where(item => item.IsSelected && item.IsImage)
                          .Select(item => item.FilePath)
                          .Where(File.Exists)
                          .ToList())),
        };

        _eventAggregator.SettingsSaved += OnSettingsSaved;
        UpdateGroupingOptions();
    }

    /// <summary>
    /// The reusable "Add Selected To…" actions (Dataset / Training Run). Operates on all selected media
    /// (images and videos). Null in the design-time constructor (no services).
    /// </summary>
    public ImageActionsViewModel? AddActions { get; }

    /// <summary>
    /// The reusable "Send Selected To…" actions (Image Editor / Comparer / Batch Upscale / Batch Crop /
    /// Captioning / Workflows). Operates on selected images only. Null in the design-time constructor.
    /// Enablement of both toolbars tracks the current selection via <see cref="UpdateSelectionState"/>.
    /// </summary>
    public ImageActionsViewModel? SendActions { get; }

    /// <summary>Drops moved-away tiles from the view after an Add "Move" relocates them.</summary>
    private void OnActionsFilesMoved(IReadOnlyList<string> movedPaths)
    {
        var moved = movedPaths.ToHashSet(StringComparer.OrdinalIgnoreCase);
        RemoveMediaItems(MediaItems.Where(item => moved.Contains(item.FilePath)).ToList());

        ClearSelectionSilent();
        UpdateSelectionState();
    }

    private void OnSettingsSaved(object? sender, SettingsSavedEventArgs e)
    {
        // Reload gallery when settings change (new folders might be added)
        LoadMediaCommand.Execute(null);
    }

    /// <summary>
    /// Gets or sets the process launcher for opening folders in Explorer.
    /// Defaults to <see cref="DefaultProcessLauncher"/> when not explicitly set.
    /// </summary>
    public IProcessLauncher ProcessLauncher { get; set; } = new DefaultProcessLauncher();

    public BatchObservableCollection<GenerationGalleryMediaItemViewModel> MediaItems { get; } = [];

    /// <summary>
    /// The subset of <see cref="MediaItems"/> currently materialised in the UI.
    /// Starts with <see cref="InitialPageSize"/> items and grows as the user scrolls.
    /// Binds to the non-grouped <c>ItemsControl</c>.
    /// </summary>
    public BatchObservableCollection<GenerationGalleryMediaItemViewModel> VisibleMediaItems { get; } = [];

    public BatchObservableCollection<GenerationGalleryGroupViewModel> GroupedMediaItems { get; } = [];

    public IReadOnlyList<string> SortOptions { get; } = ["Name", "Creation date"];

    public IReadOnlyList<string> DateFilterOptions { get; } =
    [
        "Last 10 Days",
        "Last 30 Days",
        "Last 3 Months",
        "Last 6 Months",
        "This Year",
        "All Time"
    ];

    public ObservableCollection<string> GroupingOptions { get; } = [];

    public IReadOnlyList<string> LayoutModes { get; } = ["Showcase", "Grid"];

    public string ImageExtensionsDisplay => SupportedMediaTypes.ImageExtensionsDisplay;

    public string VideoExtensionsDisplay => SupportedMediaTypes.VideoExtensionsDisplay;

    [ObservableProperty]
    private string _selectedSortOption = "Creation date";

    [ObservableProperty]
    private string _selectedGroupingOption = "None";

    [ObservableProperty]
    private string _selectedDateFilter = "Last 3 Months";

    [ObservableProperty]
    private double _tileHeight = 220;

    [ObservableProperty]
    private string? _noMediaMessage;

    [ObservableProperty]
    private bool _includeSubFolders = true;

    [ObservableProperty]
    private string _searchText = string.Empty;

    [ObservableProperty]
    private bool _showFavoritesOnly;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsMediaTypeFilterAll))]
    [NotifyPropertyChangedFor(nameof(IsMediaTypeFilterImages))]
    [NotifyPropertyChangedFor(nameof(IsMediaTypeFilterVideos))]
    [NotifyPropertyChangedFor(nameof(ShowVideosNotTagIndexedNote))]
    private GalleryMediaTypeFilter _mediaTypeFilter = GalleryMediaTypeFilter.All;

    public bool IsMediaTypeFilterAll => MediaTypeFilter == GalleryMediaTypeFilter.All;
    public bool IsMediaTypeFilterImages => MediaTypeFilter == GalleryMediaTypeFilter.Images;
    public bool IsMediaTypeFilterVideos => MediaTypeFilter == GalleryMediaTypeFilter.Videos;

    /// <summary>
    /// With Show = Videos no tag chip can match anything (videos are never
    /// tag-indexed). The drawer hides its tag cloud on this flag — outright,
    /// because scoped counts keep every chip visible until tag data is
    /// hydrated — and shows a note saying why.
    /// </summary>
    public bool ShowVideosNotTagIndexedNote => MediaTypeFilter == GalleryMediaTypeFilter.Videos;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IndexStatusText))]
    private int _indexedImageCount;

    /// <summary>
    /// Derived, not stored: a hand-maintained counter here drifted the moment
    /// any path mutated <see cref="_allMediaItems"/> without remembering to
    /// adjust it. Change notifications ride along wherever the backing list
    /// changes (<see cref="ApplyMediaItems"/>, <see cref="RemoveMediaItems"/>).
    /// </summary>
    public int TotalGalleryImageCount => _allMediaItems.Count(i => i.IsImage);

    [ObservableProperty]
    private bool _isAdvancedSearchOpen;

    /// <summary>
    /// True while a tag-index build is running. Reveals the toolbar's Cancel
    /// button and gates <see cref="CancelTagIndexCommand"/>.
    /// </summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CancelTagIndexCommand))]
    private bool _isIndexingTagIndex;

    /// <summary>
    /// Transient feedback for the last tag-index operation — how a finished
    /// build reports what it did, and the only place a build that failed
    /// outright says so. Follows the convention the rest of the app uses for
    /// this (see <c>ImageActionsViewModel</c> / <c>CivitaiBrowserViewModel</c>):
    /// a nullable string the view shows only while it is non-empty.
    /// </summary>
    [ObservableProperty]
    private string? _statusMessage;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsNsfwFilterShowAll))]
    [NotifyPropertyChangedFor(nameof(IsNsfwFilterHideNsfw))]
    [NotifyPropertyChangedFor(nameof(IsNsfwFilterNsfwOnly))]
    [NotifyPropertyChangedFor(nameof(HasActiveTagFilters))]
    private NsfwFilterMode _nsfwFilter = NsfwFilterMode.ShowAll;

    [ObservableProperty]
    private int _filteredMatchCount;

    private string _selectedLayoutMode = "Showcase";

    public string SelectedLayoutMode
    {
        get => _selectedLayoutMode;
        set
        {
            if (SetProperty(ref _selectedLayoutMode, value))
            {
                OnPropertyChanged(nameof(IsShowcaseLayout));
            }
        }
    }

    /// <summary>
    /// True when the gallery uses the Showcase (aspect-ratio preserving) layout.
    /// False selects the classic square Grid layout.
    /// </summary>
    public bool IsShowcaseLayout => SelectedLayoutMode == "Showcase";

    public int SelectionCount
    {
        get => _selectionCount;
        private set => SetProperty(ref _selectionCount, value);
    }

    public bool HasSelection => SelectionCount > 0;

    public bool HasMultipleImagesSelected => SelectionCount >= 2 && MediaItems.Where(item => item.IsSelected && item.IsImage).Take(2).Count() >= 2;

    public string SelectionText => SelectionCount == 1 ? "1 selected" : $"{SelectionCount} selected";

    public bool HasMedia => MediaItems.Count > 0;

    public bool HasNoMedia => !HasMedia;

    public bool HasFavorites => MediaItems.Any(item => item.IsFavorite);

    /// <summary>
    /// True when at least one selected item is a favorite.
    /// Used to decide whether the bulk action should unmark (any favorite present)
    /// or mark (no favorites in selection).
    /// </summary>
    public bool AnySelectedIsFavorite =>
        HasSelection && MediaItems.Any(item => item.IsSelected && item.IsFavorite);

    /// <summary>
    /// Button text for the bulk favorites toggle.
    /// Shows "☆ Unmark Favorites" when any selected item is a favorite (including mixed);
    /// shows "★ Mark as Favorites" only when none of the selected items are favorites.
    /// </summary>
    public string ToggleFavoritesButtonText =>
        AnySelectedIsFavorite ? "☆ Unmark Favorites" : "★ Mark as Favorites";

    public bool IsGroupingEnabled => !string.Equals(SelectedGroupingOption, "None", StringComparison.OrdinalIgnoreCase);

    public string IndexStatusText => $"{IndexedImageCount:N0} / {TotalGalleryImageCount:N0} indexed";

    public BatchObservableCollection<TagCloudEntryViewModel> TagCloud { get; } = [];

    /// <summary>
    /// Every tag-cloud entry from the last refresh. <see cref="TagCloud"/> is
    /// the filtered VIEW of this list (see <see cref="TagCloudSearchText"/>).
    /// Chip active-state updates iterate this list, not the view, so chips
    /// currently hidden by the filter stay in sync — both collections hold
    /// the same entry instances.
    /// </summary>
    private readonly List<TagCloudEntryViewModel> _allTagCloudEntries = [];

    /// <summary>
    /// Live substring filter over the tag-cloud chips. A fully indexed
    /// gallery easily fills the cloud's 200-chip budget with booru tags,
    /// which makes eyeballing for one tag hopeless. Display-only: it narrows
    /// which chips are shown, never which filters are active.
    /// </summary>
    [ObservableProperty]
    private string? _tagCloudSearchText;

    partial void OnTagCloudSearchTextChanged(string? value)
    {
        lock (_publishLock)
            ApplyTagCloudSearch();
    }

    public ObservableCollection<string> ActiveTagFilters { get; } = [];

    /// <summary>
    /// True when anything in the Advanced Search drawer is narrowing the
    /// gallery. The NSFW mode counts: it filters on its own, without any tag
    /// being selected, so leaving it out would hide the active-filter strip —
    /// and with it the only "Clear filters" affordance — while the gallery is
    /// visibly filtered.
    /// </summary>
    public bool HasActiveTagFilters => ActiveTagFilters.Count > 0 || NsfwFilter != NsfwFilterMode.ShowAll;

    public bool IsNsfwFilterShowAll => NsfwFilter == NsfwFilterMode.ShowAll;
    public bool IsNsfwFilterHideNsfw => NsfwFilter == NsfwFilterMode.HideNsfw;
    public bool IsNsfwFilterNsfwOnly => NsfwFilter == NsfwFilterMode.NsfwOnly;

    /// <summary>
    /// The single availability gate for every tagging affordance (Build Tag
    /// Index, the indexed-count pill, Advanced Search). The view binds this
    /// for visibility so that a configuration without an
    /// <see cref="ITagIndexService"/> (design time, tests, a future feature
    /// flag) shows no tagging UI at all — instead of fully clickable buttons
    /// that silently do nothing because each handler bailed on its own null
    /// check. Fixed at construction, so no change notification is needed.
    /// </summary>
    public bool IsTaggingAvailable => _tagIndexService is not null;

    /// <summary>
    /// Names what the result holds: "2 images and 1 video match",
    /// "1 video matches", "0 images match".
    /// </summary>
    public string FilteredMatchCountText
    {
        get
        {
            var videos = _filteredVideoCount;
            var images = FilteredMatchCount - videos;
            var subject = DescribeMediaCount(images, videos);
            return $"{subject} {(images + videos == 1 ? "matches" : "match")}";
        }
    }

    /// <summary>
    /// "2 images and 1 video", "1 video", "0 images" ("0 videos" under
    /// Show = Videos) — the one wording for a mixed count, shared by the
    /// footer and the empty-state messages.
    /// </summary>
    private string DescribeMediaCount(int images, int videos)
    {
        static string Count(int n, string noun) => n == 1 ? $"1 {noun}" : $"{n:N0} {noun}s";

        if (images > 0 && videos > 0)
            return $"{Count(images, "image")} and {Count(videos, "video")}";
        return videos > 0 || (images == 0 && MediaTypeFilter == GalleryMediaTypeFilter.Videos)
            ? Count(videos, "video")
            : Count(images, "image");
    }

    /// <summary>How many of <see cref="FilteredMatchCount"/> are videos.</summary>
    private int _filteredVideoCount;

    // Counts the full entry list, not the filtered TagCloud view — the header
    // describes the index, and must not shrink while the user types in the
    // tag filter box. Deliberately tags-only: the image counts live in the
    // INDEXING row and the drawer footer, and repeating them here was the
    // third copy of the same number (user feedback).
    public string TagCloudHeader => $"TAG INDEX — {_allTagCloudEntries.Count:N0} tags";

    #region IThumbnailAware

    /// <inheritdoc />
    public ThumbnailOwnerToken OwnerToken { get; } = new("GenerationGallery");

    /// <inheritdoc />
    public void OnThumbnailActivated()
    {
        _thumbnailOrchestrator?.SetActiveOwner(OwnerToken);
    }

    /// <inheritdoc />
    public void OnThumbnailDeactivated()
    {
        _thumbnailOrchestrator?.CancelRequests(OwnerToken);
    }

    #endregion

    [RelayCommand]
    private async Task LoadMediaAsync()
    {
        if (_settingsService is null)
        {
            LoadDesignData();
            return;
        }

        await RunBusyAsync(async () =>
        {
            var settings = await _settingsService.GetSettingsAsync();
            var enabledPaths = GetEnabledGalleryPaths(settings);
            var includeSubFolders = IncludeSubFolders;

            // NOTE: an earlier iteration seeded the drawer's NSFW mode from
            // AppSettings.ShowNsfw here. Removed after real-world use: with
            // the setting off (the default) the gallery silently opened in
            // Hide NSFW mode, and because the tagger rates a large share of
            // ordinary images "sensitive" (= NSFW under ContentRatingPolicy),
            // a tag filter that should have matched thousands of images
            // showed a fraction of them, with nothing obviously wrong. The
            // NSFW mode is a per-session, opt-in filter only.

            // Offload the recursive folder scan (per-file IO syscalls + item creation)
            // to the thread pool so the UI thread stays responsive; with large auto-
            // registered output folders the inline scan froze the window for ~20s at
            // startup (issue #397). RunBusyAsync itself does not offload.
            var mediaItems = await Task.Run(() => CollectMediaItemsAsync(enabledPaths, includeSubFolders));
            await ApplyMediaItemsAsync(mediaItems, enabledPaths.Count);

            if (_tagIndexService is not null)
            {
                // Both calls hit tables that can be missing entirely: if the
                // DB was locked when DatabaseRecoveryService ran, it can stamp
                // this feature's migrations as applied without creating the
                // tables, and every later startup then sees nothing pending —
                // permanently. That turns into "SQLite Error 1: no such table"
                // here. RunBusyAsync does not catch, so an escape would be
                // rethrown on the UI thread's synchronization context, i.e. an
                // unhandled exception in Avalonia's dispatcher loop. A broken
                // tag index must cost the user their tag data, not the gallery.
                try
                {
                    // Offloaded like the folder scan above: Microsoft.Data.Sqlite
                    // executes "async" queries synchronously on the calling
                    // thread, so awaiting these inline would put the whole tag
                    // lookup for a large indexed gallery back on the UI thread
                    // (issue #397 territory). Scoped to this gallery's images so
                    // the "N / M indexed" pill compares like with like — the
                    // unscoped count kept counting rows for disabled folders.
                    var imagePaths = mediaItems.Where(i => i.IsImage).Select(i => i.FilePath).ToList();
                    IndexedImageCount = await Task.Run(() => _tagIndexService.GetIndexedCountAsync(imagePaths));

                    // With an empty index the hydration lookup can only come back
                    // empty, so skip the query outright: a user who has never run
                    // "Build Tag Index" should pay nothing for this feature on
                    // every single gallery load.
                    if (IndexedImageCount > 0)
                    {
                        await HydrateTagDataAsync(mediaItems);

                        // The filter pass inside ApplyMediaItemsAsync ran
                        // before hydration, over tagless items — re-run it so
                        // the scoped chip counts see the tag data.
                        ApplySortingAndGrouping();
                    }
                }
                catch (Exception ex)
                {
                    Logger.Warning(ex, "Tag index unavailable; the gallery loaded without tag data");
                }
            }

            // Fire-and-forget: generate missing video thumbnails after gallery is displayed
            StartBackgroundVideoThumbnailGeneration(mediaItems);
        }, "Loading gallery...");
    }

    partial void OnSelectedSortOptionChanged(string value)
    {
        UpdateGroupingOptions();
        ApplySortingAndGrouping();
    }

    partial void OnSelectedGroupingOptionChanged(string value)
    {
        OnPropertyChanged(nameof(IsGroupingEnabled));
        if (_isUpdatingGroupingOptions)
        {
            return;
        }

        ApplySortingAndGrouping();
    }

    partial void OnSelectedDateFilterChanged(string value)
    {
        ApplySortingAndGrouping();
    }

    partial void OnIncludeSubFoldersChanged(bool value)
    {
        LoadMediaCommand.Execute(null);
    }

    partial void OnSearchTextChanged(string value)
    {
        ApplySortingAndGrouping();
    }

    partial void OnShowFavoritesOnlyChanged(bool value)
    {
        ApplySortingAndGrouping();
    }

    partial void OnMediaTypeFilterChanged(GalleryMediaTypeFilter value)
    {
        // Deselect the kind the switch hides. A selection the user can no
        // longer see would survive Ctrl/Shift-clicks on the visible tiles and
        // come back selected — and deletable — on switching back, and this
        // toggle is made to flip back and forth. Scoped to the Show switch
        // on purpose: a search or date change keeps its selection, as before.
        if (value != GalleryMediaTypeFilter.All)
        {
            foreach (var item in _allMediaItems)
            {
                if (item.IsSelected && item.IsVideo != (value == GalleryMediaTypeFilter.Videos))
                    item.IsSelected = false;
            }
        }

        ApplySortingAndGrouping();
    }

    [RelayCommand]
    private void SetMediaTypeFilter(string mode)
    {
        MediaTypeFilter = Enum.Parse<GalleryMediaTypeFilter>(mode);
    }

    public void SelectWithModifiers(GenerationGalleryMediaItemViewModel? item, bool isShiftPressed, bool isCtrlPressed)
    {
        if (item is null) return;

        // A Shift+click whose anchor a filter has hidden has no range to
        // select, so it falls through and acts as a click.
        if (isShiftPressed && _lastClickedItem is not null && MediaItems.Contains(_lastClickedItem))
        {
            SelectRange(_lastClickedItem, item);
        }
        else if (isCtrlPressed)
        {
            item.IsSelected = !item.IsSelected;
        }
        else
        {
            ClearSelectionSilent();
            item.IsSelected = true;
        }

        _lastClickedItem = item;
        UpdateSelectionState();
    }

    [RelayCommand]
    private void SelectAll()
    {
        foreach (var item in MediaItems)
        {
            item.IsSelected = true;
        }

        UpdateSelectionState();
    }

    [RelayCommand]
    private void ClearSelection()
    {
        ClearSelectionSilent();
        UpdateSelectionState();
    }

    /// <summary>
    /// Toggles the favorite state of the given media item and persists the change.
    /// </summary>
    [RelayCommand]
    private async Task ToggleFavoriteAsync(GenerationGalleryMediaItemViewModel? item)
    {
        if (item is null || _favoritesService is null) return;

        var newState = await _favoritesService.ToggleFavoriteAsync(item.FilePath);
        item.IsFavorite = newState;

        OnPropertyChanged(nameof(HasFavorites));
        SelectAllFavoritesCommand.NotifyCanExecuteChanged();

        if (ShowFavoritesOnly && !newState)
        {
            ApplySortingAndGrouping();
        }
    }

    /// <summary>
    /// Selects all items that are marked as favorites.
    /// </summary>
    [RelayCommand(CanExecute = nameof(HasFavorites))]
    private void SelectAllFavorites()
    {
        ClearSelectionSilent();
        foreach (var item in MediaItems)
        {
            if (item.IsFavorite)
            {
                item.IsSelected = true;
            }
        }

        UpdateSelectionState();
    }

    /// <summary>
    /// Toggles favorites for all selected items.
    /// If any selected item is a favorite (including mixed), unmarks all.
    /// If none are favorites, marks all as favorites.
    /// This means a mixed selection requires two clicks to mark all as favorites.
    /// </summary>
    [RelayCommand(CanExecute = nameof(HasSelection))]
    private async Task ToggleSelectedFavoritesAsync()
    {
        if (_favoritesService is null) return;

        var selectedItems = MediaItems.Where(item => item.IsSelected).ToList();
        if (selectedItems.Count == 0) return;

        // Any favorite present → unmark all; no favorites → mark all
        var newState = !selectedItems.Any(item => item.IsFavorite);

        foreach (var item in selectedItems)
        {
            await _favoritesService.SetFavoriteAsync(item.FilePath, newState);
            item.IsFavorite = newState;
        }

        OnPropertyChanged(nameof(HasFavorites));
        OnPropertyChanged(nameof(AnySelectedIsFavorite));
        OnPropertyChanged(nameof(ToggleFavoritesButtonText));
        SelectAllFavoritesCommand.NotifyCanExecuteChanged();

        if (ShowFavoritesOnly && !newState)
        {
            ApplySortingAndGrouping();
        }
    }

    [RelayCommand]
    private void ToggleAdvancedSearch()
    {
        IsAdvancedSearchOpen = !IsAdvancedSearchOpen;
        if (IsAdvancedSearchOpen)
        {
            _lastTagCloudRefresh = RefreshTagCloudAsync();
        }
    }

    /// <summary>The drawer's fire-and-forget tag-cloud refresh, kept for <see cref="WaitForTagCloudRefreshAsync"/>.</summary>
    private Task _lastTagCloudRefresh = Task.CompletedTask;

    /// <summary>Raised by every tag-cloud refresh as it starts: its number.</summary>
    private int _tagCloudRefreshGeneration;

    /// <summary>
    /// The number of the refresh whose cloud is shown. A refresh that loaded
    /// a cloud publishes it unless a newer one already published; a refresh
    /// that failed publishes nothing. Read and written under <see cref="_publishLock"/>.
    /// </summary>
    private int _tagCloudPublished;

    /// <summary>
    /// The number of the newest refresh that failed and said so. Only a newer
    /// successful refresh clears that message. Under <see cref="_publishLock"/>.
    /// </summary>
    private int _tagCloudFailed;

    private const string TagCloudUnavailableMessage = "Tag cloud unavailable — the tag index could not be queried.";

    /// <summary>
    /// Waits for the tag-cloud refresh the drawer last started. Intended for
    /// test support, like <see cref="WaitForSortingAsync"/>.
    /// </summary>
    internal Task WaitForTagCloudRefreshAsync() => _lastTagCloudRefresh;

    [RelayCommand]
    private async Task BuildTagIndexAsync()
    {
        if (_tagIndexService is null) return;

        _tagIndexCts?.Dispose();
        var cts = new CancellationTokenSource();
        _tagIndexCts = cts;
        IsIndexingTagIndex = true;
        StatusMessage = null;

        // Registered with the task tracker so the build is visible — and
        // cancellable — in the Unified Console from anywhere in the app, not
        // just this page: a first build is a 379 MB download plus a
        // potentially very long walk of the whole gallery, and navigating away
        // used to leave it running with no visible task anywhere. The tracker
        // is handed the SAME CancellationTokenSource the toolbar Cancel button
        // uses, so both cancel affordances converge on one token.
        using var taskHandle = _taskTracker?.BeginTask("Building tag index", LogCategory.General, cts);
        taskHandle?.ReportIndeterminate("Preparing…");

        try
        {
            await RunBusyAsync(async () =>
            {
                // BuildIndexAsync filters to image-only extensions internally (and
                // documents this on its own XML doc) — pass the full mixed
                // image/video list through rather than duplicating that filter here.
                var paths = _allMediaItems.Select(i => i.FilePath).ToList();

                // Constructed here, on the calling (UI) thread, so Progress<T>
                // captures the UI SynchronizationContext and marshals every
                // callback back to it even though the build below runs on the
                // thread pool — no Dispatcher.UIThread.Post needed. Covered by
                // BuildTagIndexCommand_RoutesProgressBackThroughTheCapturedSynchronizationContext.
                var progress = new Progress<TagIndexBuildProgress>(p =>
                {
                    // StatusMessage is phase text ("Downloading tagger model…")
                    // and wins outright: the download runs for minutes before a
                    // single file is touched, and a handler that only asked
                    // whether CurrentFile was null sat on "Indexing images… 0/N"
                    // the whole time.
                    BusyMessage = p.StatusMessage
                        ?? (p.CurrentFile is not null
                            ? $"Indexing images… {p.Completed:N0}/{p.Total:N0}"
                            : "Finalizing index…");

                    // Mirror into the Unified Console task: phase text (the
                    // download) has no per-file fraction yet, so it stays
                    // indeterminate; the indexing phase reports a real 0..1.
                    if (p.StatusMessage is not null)
                        taskHandle?.ReportIndeterminate(p.StatusMessage);
                    else if (p.Total > 0)
                        taskHandle?.ReportProgress((double)p.Completed / p.Total, BusyMessage);
                });

                TagIndexBuildResult? result = null;
                var cancelled = false;
                Exception? buildError = null;
                try
                {
                    // Offloaded for exactly the reason the folder scan above is
                    // (issue #397): BuildIndexAsync decodes every image, stats
                    // files, and runs SQLite queries that complete synchronously
                    // — none of it yields the UI thread.
                    result = await Task.Run(() => _tagIndexService.BuildIndexAsync(paths, progress, cts.Token));
                }
                catch (OperationCanceledException)
                {
                    cancelled = true;
                }
                catch (Exception ex)
                {
                    // BuildIndexAsync's per-file failures are reported through
                    // the result, but its up-front DB work (creating the
                    // context, reading ImageTags) can still throw — e.g. the
                    // stamped-but-missing-tables state described in
                    // LoadMediaAsync. Nothing above RunBusyAsync catches, so
                    // without this the click crashed the whole app.
                    Logger.Error(ex, "Tag index build failed before indexing could start");
                    buildError = ex;
                }

                // Runs after a cancelled build too: cancelling stops the loop but
                // keeps every batch already flushed, so the counters and the tag
                // cloud still have to catch up with what did get indexed.
                await RefreshTagIndexStateAsync();

                StatusMessage = cancelled
                    ? "Tag indexing cancelled."
                    : buildError is not null
                        ? $"Tag indexing failed: {buildError.Message}"
                        : DescribeBuildResult(result);

                // Terminal state for the console task. A console-side cancel
                // already marked it Cancelled (terminal), so these no-op then;
                // Fail-on-cancel for the toolbar path matches the download
                // tasks' idiom elsewhere in the app.
                if (cancelled)
                    taskHandle?.Fail(new OperationCanceledException(), StatusMessage);
                else if (buildError is not null)
                    taskHandle?.Fail(buildError, StatusMessage);
                else
                    taskHandle?.Complete(StatusMessage);

                // Re-run the filter pipeline. Building the index is the usual way
                // out of "I picked a filter before anything was indexed, so the
                // gallery went empty" — the files that now satisfy that filter
                // only appear if the pipeline runs again. Without this the grid
                // stays empty after a successful build and the only escape is
                // toggling some unrelated filter.
                ApplySortingAndGrouping();
            }, "Indexing images…");
        }
        finally
        {
            IsIndexingTagIndex = false;
            _tagIndexCts = null;
            cts.Dispose();
        }
    }

    /// <summary>
    /// Stops a running index build. Whatever batches already flushed stay in
    /// the index, so the run is resumable: the next build skips them.
    /// </summary>
    [RelayCommand(CanExecute = nameof(IsIndexingTagIndex))]
    private void CancelTagIndex() => _tagIndexCts?.Cancel();

    /// <summary>
    /// Deletes this gallery's index rows, then re-tags everything from
    /// scratch. This is the escape hatch the incremental build cannot
    /// provide: it skips any file whose size/mtime is unchanged, so a row
    /// written by an older build (different tagger, different threshold, or
    /// simply suspected bad) is sticky forever. NSFW policy changes do NOT
    /// need this — they apply at query time (see ContentRatingPolicy).
    /// </summary>
    [RelayCommand]
    private async Task RebuildTagIndexAsync()
    {
        if (_tagIndexService is null || IsIndexingTagIndex) return;

        if (DialogService is not null)
        {
            var confirm = await DialogService.ShowConfirmAsync(
                "Rebuild Tag Index",
                $"Delete the tag index for this gallery and re-tag all {TotalGalleryImageCount:N0} images from scratch? " +
                "The tagger runs over every image again, which can take a while.");
            if (!confirm) return;
        }

        var imagePaths = _allMediaItems.Where(i => i.IsImage).Select(i => i.FilePath).ToList();
        try
        {
            await Task.Run(() => _tagIndexService.RemoveIndexEntriesAsync(imagePaths));
        }
        catch (Exception ex)
        {
            // Bail rather than build: building on top of rows that failed to
            // clear would silently keep the stale data this command exists to
            // destroy.
            Logger.Error(ex, "Failed to clear the tag index before a rebuild");
            StatusMessage = $"Rebuild failed while clearing the old index: {ex.Message}";
            return;
        }

        InvalidateTagSearchCache();
        await BuildTagIndexAsync();
    }

    /// <summary>
    /// Pulls the indexed count, the tag cloud and the per-tile tag data back
    /// into sync after a build. Guarded for the same reason the gallery-load
    /// path is: these are DB calls on a table set that may not exist, and
    /// nothing above <see cref="RunBusyAsync"/> catches.
    /// </summary>
    private async Task RefreshTagIndexStateAsync()
    {
        if (_tagIndexService is null) return;

        // The index data just changed, so memoized search results are stale.
        InvalidateTagSearchCache();

        try
        {
            var imagePaths = _allMediaItems.Where(i => i.IsImage).Select(i => i.FilePath).ToList();
            IndexedImageCount = await Task.Run(() => _tagIndexService.GetIndexedCountAsync(imagePaths));
            await RefreshTagCloudAsync();
            await HydrateTagDataAsync(_allMediaItems);
        }
        catch (Exception ex)
        {
            Logger.Warning(ex, "Failed to refresh tag-index state after a build");
        }
    }

    /// <summary>
    /// One-line summary of a finished build for <see cref="StatusMessage"/>.
    /// "Everything failed" gets its own wording because that is what a failed
    /// model download looks like from here — the whole run comes back as
    /// Failed — and a bare "indexed 0 · failed 1,234" reads like a per-file
    /// problem rather than "none of this worked, look at the log".
    /// </summary>
    private static string DescribeBuildResult(TagIndexBuildResult? result)
    {
        if (result is null)
            return "Tag indexing finished.";

        var total = result.Indexed + result.Skipped + result.Failed;
        if (total == 0)
            return "Nothing to index — no images in the enabled gallery folders.";

        if (result.Indexed == 0 && result.Failed == total)
            return $"Tag indexing failed — none of the {total:N0} image(s) could be indexed. Check the log for details.";

        return $"Indexed {result.Indexed:N0} · skipped {result.Skipped:N0} · failed {result.Failed:N0}";
    }

    [RelayCommand]
    private void ToggleTagFilter(string? tagName)
    {
        if (string.IsNullOrEmpty(tagName)) return;

        lock (_publishLock)
        {
            if (!ActiveTagFilters.Remove(tagName))
                ActiveTagFilters.Add(tagName);

            // The full list, not the filtered TagCloud view — a chip toggled and
            // then hidden by the tag filter box must not come back stale.
            foreach (var entry in _allTagCloudEntries)
                entry.IsActive = ActiveTagFilters.Contains(entry.Name);
        }

        OnPropertyChanged(nameof(HasActiveTagFilters));
        ApplySortingAndGrouping();
    }

    [RelayCommand]
    private void ClearTagFilters()
    {
        lock (_publishLock)
        {
            ActiveTagFilters.Clear();
            foreach (var entry in _allTagCloudEntries)
                entry.IsActive = false;
        }

        // "Clear filters" has to clear all of them. The NSFW mode filters on
        // its own, so leaving it set would hide the active-filter strip while
        // the gallery stayed filtered. Assigning it also refreshes the
        // Is*-flavored booleans behind the radio buttons (NotifyPropertyChangedFor).
        NsfwFilter = NsfwFilterMode.ShowAll;

        OnPropertyChanged(nameof(HasActiveTagFilters));
        ApplySortingAndGrouping();
    }

    [RelayCommand]
    private void SetNsfwFilter(string mode)
    {
        // The Is*-flavored booleans are notified via [NotifyPropertyChangedFor]
        // on the NsfwFilter backing field, so they stay in sync however
        // NsfwFilter is set (not just through this command).
        NsfwFilter = Enum.Parse<NsfwFilterMode>(mode);
        ApplySortingAndGrouping();
    }

    private async Task RefreshTagCloudAsync()
    {
        if (_tagIndexService is null) return;

        // Numbered in start order: the drawer's refresh runs without being
        // awaited, so a build's later refresh can finish first, and the older
        // one must not put the pre-build cloud back (#686). Only a refresh
        // that loaded a cloud counts as published: a newer one that failed
        // must not throw away an older one that worked.
        var refresh = Interlocked.Increment(ref _tagCloudRefreshGeneration);

        // Guarded here (not only at call sites): ToggleAdvancedSearch invokes
        // this fire-and-forget, so an escaping SqliteException would fault an
        // unobserved task — the drawer then opens with an empty cloud that is
        // indistinguishable from "no index yet" and nothing reaches the log
        // until some later GC.
        try
        {
            var cloud = await Task.Run(() => _tagIndexService.GetTagCloudAsync());

            // The entry list and the scoped counts are shared with the filter
            // pass's publish, so this runs under the same lock (see _publishLock).
            lock (_publishLock)
            {
                if (refresh < _tagCloudPublished)
                    return;

                _tagCloudPublished = refresh;
                // Cleared only by a refresh newer than the last one that
                // failed: an older cloud may still be shown, but it must not
                // hide that the newest query failed.
                if (refresh > _tagCloudFailed && StatusMessage == TagCloudUnavailableMessage)
                    StatusMessage = null;

                var activeNames = ActiveTagFilters.ToHashSet(StringComparer.OrdinalIgnoreCase);
                _allTagCloudEntries.Clear();
                _allTagCloudEntries.AddRange(
                    cloud.Select(t => new TagCloudEntryViewModel(t.Name, t.Count) { IsActive = activeNames.Contains(t.Name) }));
                // Fresh entries default ScopedCount to the global count; bring
                // them in line with the last completed filter pass so a chip
                // never shows a global number the current view scope can't serve.
                if (_lastScopedTagCounts is not null)
                    ApplyScopedTagCounts(_lastScopedTagCounts);
                ApplyTagCloudSearch();
                OnPropertyChanged(nameof(TagCloudHeader));
            }
        }
        catch (Exception ex)
        {
            Logger.Warning(ex, "Failed to load the tag cloud");
            lock (_publishLock)
            {
                // Said only when no newer refresh has published a cloud since.
                if (refresh >= _tagCloudPublished)
                {
                    _tagCloudFailed = Math.Max(_tagCloudFailed, refresh);
                    StatusMessage = TagCloudUnavailableMessage;
                }
            }
        }
    }

    private async Task HydrateTagDataAsync(IReadOnlyList<GenerationGalleryMediaItemViewModel> items)
    {
        if (_tagIndexService is null) return;

        var paths = items.Where(i => i.IsImage).Select(i => i.FilePath).ToList();
        if (paths.Count == 0) return;

        // Fetch on the pool (SQLite's async is synchronous under the hood),
        // apply on the calling (UI) context — item VM property changes must
        // not fire from a background thread.
        var lookup = await Task.Run(() => _tagIndexService.GetTagsForFilesAsync(paths));
        foreach (var item in items)
        {
            if (lookup.TryGetValue(Path.GetFullPath(item.FilePath), out var info))
            {
                item.IsNsfw = info.IsNsfw;
                item.Tags = info.Tags;
            }
        }
    }

    /// <summary>
    /// Publishes the (possibly filtered) tag-cloud view. Runs on every
    /// keystroke in the filter box and after every cloud refresh — pure
    /// in-memory list work over ≤200 entries, no DB involved.
    /// </summary>
    private void ApplyTagCloudSearch()
    {
        var search = TagCloudSearchText?.Trim();
        // Zero-scoped chips are dropped entirely (user request): a "tag
        // (0/400)" chip can only click into an empty grid. Active chips stay
        // regardless — hiding one would strand it with no way to deselect.
        TagCloud.ReplaceAll(_allTagCloudEntries
            .Where(e => e.ScopedCount > 0 || e.IsActive)
            .Where(e => string.IsNullOrEmpty(search) || e.Name.Contains(search, StringComparison.OrdinalIgnoreCase))
            .ToList());
    }

    private void InvalidateTagSearchCache()
    {
        lock (_publishLock)
        {
            _tagSearchMemoVersion++;
            _tagSearchMemo = null;
        }
    }

    [RelayCommand]
    private async Task DeleteSelectedAsync()
    {
        if (DialogService is null) return;

        var selectedItems = MediaItems.Where(item => item.IsSelected).ToList();
        if (selectedItems.Count == 0) return;

        var confirm = await DialogService.ShowConfirmAsync(
            "Delete Selected Media",
            $"Delete {selectedItems.Count} selected items?");

        if (!confirm) return;

        foreach (var item in selectedItems)
        {
            DeleteFileIfExists(item.FilePath);
        }

        await ClearFavoritesAsync(selectedItems);

        RemoveMediaItems(selectedItems);
        UpdateSelectionState();
    }

    [RelayCommand]
    private async Task DeleteImageAsync(GenerationGalleryMediaItemViewModel? item)
    {
        if (item is null || DialogService is null) return;

        var confirm = await DialogService.ShowConfirmAsync(
            "Delete Media",
            $"Delete '{item.FullFileName}'?");

        if (!confirm) return;

        DeleteFileIfExists(item.FilePath);
        await ClearFavoritesAsync([item]);
        RemoveMediaItem(item);
        UpdateSelectionState();
    }

    [RelayCommand]
    private async Task OpenViewerAsync()
    {
        if (DialogService is null || MediaItems.Count == 0) return;

        var startIndex = GetDefaultViewerIndex();
        await OpenImageViewerAtIndexAsync(startIndex);
    }

    [RelayCommand]
    private async Task OpenImageViewerAsync(GenerationGalleryMediaItemViewModel? item)
    {
        if (DialogService is null || item is null) return;

        var index = MediaItems.IndexOf(item);
        if (index < 0) return;

        await OpenImageViewerAtIndexAsync(index);
    }

    private async Task OpenImageViewerAtIndexAsync(int index)
    {
        if (DialogService is null || MediaItems.Count == 0) return;
        if (index < 0 || index >= MediaItems.Count) return;

        var viewerImages = new ObservableCollection<DatasetImageViewModel>(
            MediaItems.Select(item => DatasetImageViewModel.FromFile(item.FilePath)));

        // Build favorite callbacks only when the service is available
        Func<string, Task<bool>>? toggleFavorite = null;
        Func<string, bool>? isFavoriteCheck = null;

        if (_favoritesService is not null)
        {
            toggleFavorite = async filePath =>
            {
                var newState = await _favoritesService.ToggleFavoriteAsync(filePath);

                // Sync the gallery item state
                var galleryItem = MediaItems.FirstOrDefault(
                    item => string.Equals(item.FilePath, filePath, StringComparison.OrdinalIgnoreCase));
                if (galleryItem is not null)
                {
                    galleryItem.IsFavorite = newState;
                }

                OnPropertyChanged(nameof(HasFavorites));
                SelectAllFavoritesCommand.NotifyCanExecuteChanged();
                return newState;
            };

            isFavoriteCheck = filePath =>
                MediaItems.FirstOrDefault(
                    item => string.Equals(item.FilePath, filePath, StringComparison.OrdinalIgnoreCase))
                    ?.IsFavorite ?? false;
        }

        // A manual SFW/NSFW override in the viewer must show on the tile
        // badge and count for the NSFW filter. The tile updates immediately;
        // filter/cache refresh waits until the modal closes — the gallery is
        // invisible behind it anyway, and re-filtering under a dialog per
        // click would be wasted work.
        var nsfwRatingsChanged = false;
        void OnNsfwRatingChanged(string filePath, bool isNsfw)
        {
            nsfwRatingsChanged = true;
            var galleryItem = _allMediaItems.FirstOrDefault(
                item => string.Equals(Path.GetFullPath(item.FilePath), Path.GetFullPath(filePath), StringComparison.OrdinalIgnoreCase));
            if (galleryItem is not null)
                galleryItem.IsNsfw = isNsfw;
        }

        await DialogService.ShowImageViewerDialogAsync(
            viewerImages,
            index,
            showRatingControls: false,
            onToggleFavorite: toggleFavorite,
            isFavoriteCheck: isFavoriteCheck,
            videoThumbnailService: _videoThumbnailService,
            tagIndexService: _tagIndexService,
            onNsfwRatingChanged: OnNsfwRatingChanged);

        if (nsfwRatingsChanged)
        {
            InvalidateTagSearchCache();
            ApplySortingAndGrouping();
        }
    }

    private static List<string> GetEnabledGalleryPaths(AppSettings settings)
    {
        return settings.ImageGalleries
            .Where(g => g.IsEnabled && !string.IsNullOrWhiteSpace(g.FolderPath))
            .OrderBy(g => g.Order)
            .Select(g => g.FolderPath)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private async Task<List<GenerationGalleryMediaItemViewModel>> CollectMediaItemsAsync(IEnumerable<string> paths, bool includeSubFolders)
    {
        var items = new List<GenerationGalleryMediaItemViewModel>();

        // Collect favorites per folder for bulk lookup
        var favoriteSets = new Dictionary<string, IReadOnlySet<string>>(StringComparer.OrdinalIgnoreCase);

        foreach (var root in paths)
        {
            if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
            {
                continue;
            }

            foreach (var file in EnumerateMediaFiles(root, includeSubFolders))
            {
                var isVideo = SupportedMediaTypes.IsVideoFile(file);
                var createdAt = File.GetCreationTimeUtc(file);
                var folderGroupName = GetFolderGroupName(root, file);
                var item = new GenerationGalleryMediaItemViewModel(
                    file, isVideo, createdAt, folderGroupName,
                    _thumbnailOrchestrator, OwnerToken);

                if (_favoritesService is not null)
                {
                    var folder = Path.GetDirectoryName(file)!;
                    if (!favoriteSets.TryGetValue(folder, out var favSet))
                    {
                        // Files deleted outside the app never hit the delete
                        // command, so reconcile each folder once per scan.
                        try
                        {
                            await _favoritesService.RemoveMissingAsync(folder).ConfigureAwait(false);
                        }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                        {
                            Logger.Warning(ex, "Could not prune stale favorites in {Folder}", folder);
                        }

                        favSet = await _favoritesService.GetFavoritesAsync(folder).ConfigureAwait(false);
                        favoriteSets[folder] = favSet;
                    }

                    item.IsFavorite = favSet.Contains(Path.GetFileName(file));
                }

                items.Add(item);
            }
        }

        return items;
    }

    /// <summary>
    /// Generates missing video thumbnails in the background without blocking the gallery.
    /// When a thumbnail is ready, the corresponding item's cache entry is invalidated
    /// and its thumbnail is reloaded so the placeholder is replaced live.
    /// </summary>
    private void StartBackgroundVideoThumbnailGeneration(IReadOnlyList<GenerationGalleryMediaItemViewModel> items)
    {
        if (_videoThumbnailService is null)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            // The File.Exists probe per video is blocking IO, so it belongs on the
            // thread pool too — not on the UI thread that calls this method (#397).
            var videoItems = items
                .Where(i => i.IsVideo && !File.Exists(MediaFileExtensions.GetVideoThumbnailPath(i.FilePath)))
                .ToList();

            if (videoItems.Count == 0)
            {
                return;
            }

            // Limit concurrency to avoid saturating CPU/disk with FFmpeg processes
            using var semaphore = new SemaphoreSlim(2);

            var tasks = videoItems.Select(async item =>
            {
                await semaphore.WaitAsync().ConfigureAwait(false);
                try
                {
                    var result = await _videoThumbnailService.GenerateThumbnailAsync(item.FilePath).ConfigureAwait(false);

                    if (result.Success)
                    {
                        // Invalidate the cached placeholder so the real thumbnail is loaded
                        _thumbnailOrchestrator?.Invalidate(item.FilePath);
                        item.ReloadThumbnail();
                    }
                    else
                    {
                        Logger.Warning("Video thumbnail generation failed for {Path}: {Error}",
                            item.FilePath, result.ErrorMessage);
                    }
                }
                catch (Exception ex)
                {
                    Logger.Warning(ex, "Video thumbnail generation threw for {Path}", item.FilePath);
                }
                finally
                {
                    semaphore.Release();
                }
            });

            await Task.WhenAll(tasks).ConfigureAwait(false);
        });
    }

    private static IEnumerable<string> EnumerateMediaFiles(string root, bool includeSubFolders)
    {
        if (!includeSubFolders)
        {
            IEnumerable<string> files = [];
            try
            {
                files = Directory.EnumerateFiles(root, "*.*", SearchOption.TopDirectoryOnly);
            }
            catch (UnauthorizedAccessException)
            {
                yield break;
            }
            catch (DirectoryNotFoundException)
            {
                yield break;
            }
            catch (IOException)
            {
                yield break;
            }

            foreach (var file in files)
            {
                if (SupportedMediaTypes.IsMediaFile(file))
                {
                    yield return file;
                }
            }

            yield break;
        }

        var pending = new Stack<string>();
        pending.Push(root);

        while (pending.Count > 0)
        {
            var current = pending.Pop();
            IEnumerable<string> files = [];
            IEnumerable<string> directories = [];

            try
            {
                files = Directory.EnumerateFiles(current, "*.*", SearchOption.TopDirectoryOnly);
            }
            catch (UnauthorizedAccessException)
            {
                continue;
            }
            catch (DirectoryNotFoundException)
            {
                continue;
            }
            catch (IOException)
            {
                continue;
            }

            foreach (var file in files)
            {
                if (SupportedMediaTypes.IsMediaFile(file))
                {
                    yield return file;
                }
            }

            try
            {
                directories = Directory.EnumerateDirectories(current);
            }
            catch (UnauthorizedAccessException)
            {
                continue;
            }
            catch (DirectoryNotFoundException)
            {
                continue;
            }
            catch (IOException)
            {
                continue;
            }

            foreach (var directory in directories)
            {
                // Skip .thumbnails subfolder used for video thumbnail storage
                if (string.Equals(Path.GetFileName(directory), MediaFileExtensions.ThumbnailsSubfolder, StringComparison.OrdinalIgnoreCase))
                    continue;

                pending.Push(directory);
            }
        }
    }

    private async Task ApplyMediaItemsAsync(List<GenerationGalleryMediaItemViewModel> items, int enabledSourceCount)
    {
        // When no Avalonia Application is running (e.g. unit tests) the static
        // Dispatcher.UIThread is bound to whichever thread first touched it and
        // has no message pump on subsequent test threads. Posting to it would
        // hang the test indefinitely, so we execute inline instead.
        if (Avalonia.Application.Current is null || Dispatcher.UIThread.CheckAccess())
        {
            ApplyMediaItems(items, enabledSourceCount);
        }
        else
        {
            await Dispatcher.UIThread.InvokeAsync(() => ApplyMediaItems(items, enabledSourceCount));
        }

        // Wait for the sort/filter/group to finish before returning to the caller
        await _lastSortTask;
    }

    private void ApplyMediaItems(List<GenerationGalleryMediaItemViewModel> items, int enabledSourceCount)
    {
        _allMediaItems.Clear();
        _allMediaItems.AddRange(items);

        // TotalGalleryImageCount is computed from _allMediaItems.
        OnPropertyChanged(nameof(TotalGalleryImageCount));
        OnPropertyChanged(nameof(IndexStatusText));

        // Recorded before the pipeline starts: ApplySortedResults recomputes
        // the empty-state message on every run and needs this to distinguish
        // "no folders configured" from "folders configured but empty".
        _enabledSourceCount = enabledSourceCount;

        ApplySortingAndGrouping();

        // The pipeline sets this again when it completes; doing it here too
        // keeps a load that never reaches ApplySortedResults (a faulted filter
        // pass) from leaving the empty state with no text at all.
        UpdateNoMediaMessage();

        OnPropertyChanged(nameof(HasMedia));
        OnPropertyChanged(nameof(HasNoMedia));
        _lastClickedItem = null;
        UpdateSelectionState();
    }

    /// <summary>
    /// Picks the empty-state text for the current situation. An active
    /// tag/NSFW filter takes priority: an empty grid then means "nothing
    /// matched", which needs a completely different next step from the user
    /// than "no folders configured". Notably, a HideNsfw/NsfwOnly filter only
    /// matches files that are already in the tag index, so a gallery that has
    /// never been indexed empties out entirely — without this message that
    /// looks like the gallery itself broke.
    /// </summary>
    private void UpdateNoMediaMessage()
    {
        var showFilterKind = MediaTypeFilter == GalleryMediaTypeFilter.Videos ? "videos" : "images";

        // Only consulted for an empty grid with a Show filter set: walking the
        // whole gallery on every pass (each keystroke in the search box) would
        // be wasted when tiles are on screen.
        bool GalleryHoldsShowFilterKind() =>
            _allMediaItems.Any(i => MediaTypeFilter == GalleryMediaTypeFilter.Videos ? i.IsVideo : i.IsImage);

        // Zero enabled folders wins over everything: telling that user to
        // "clear filters or build the tag index" (the filter branch below)
        // sends them chasing filters over a gallery that has no folders at
        // all — the only useful next step is Settings.
        // Only the folder messages get the Settings hint; every other branch
        // names the filter that empties the grid.
        _emptyStateIsAboutFolders = false;

        if (_enabledSourceCount == 0)
        {
            NoMediaMessage = "No generation gallery folders are enabled. Configure Generation Galleries in Settings to get started.";
            _emptyStateIsAboutFolders = true;
        }
        else if (_allMediaItems.Count == 0 || MediaItems.Count > 0)
        {
            // Nothing on disk at all (no filter is to blame, whichever is
            // set), or tiles are showing and the message is not on screen.
            NoMediaMessage = NoMediaInFoldersMessage;
            _emptyStateIsAboutFolders = true;
        }
        else if (_lastTagFilterFailed)
        {
            // The pass failed closed. StatusMessage reports it inside the
            // drawer only, so with the drawer closed this is the one place the
            // user learns why the grid is empty.
            var failedFilters = new List<string>();
            if (ActiveTagFilters.Count > 0)
                failedFilters.Add("the tag filter");
            if (NsfwFilter != NsfwFilterMode.ShowAll)
                failedFilters.Add("the NSFW mode");
            var one = failedFilters.Count == 1;
            NoMediaMessage = $"The tag index could not be queried, so {JoinCulprits(failedFilters)} {(one ? "is" : "are")} hiding everything. " +
                             $"Clear {(one ? "it" : "them")} to show the gallery again.";
        }
        else if (MediaTypeFilter != GalleryMediaTypeFilter.All && !GalleryHoldsShowFilterKind())
        {
            // The Show filter asks for a kind the gallery does not hold, so no
            // other filter can matter.
            NoMediaMessage = $"Your gallery folders contain no {showFilterKind}. Set Show to 'All' to see everything else.";
        }
        else if (MediaTypeFilter == GalleryMediaTypeFilter.Videos
                 && (ActiveTagFilters.Count > 0 || NsfwFilter == NsfwFilterMode.NsfwOnly))
        {
            // Only images are tag-indexed, so a tag chip or "NSFW only" can
            // never match a video. Neither the date-filter advice nor "build
            // the tag index" (the branch below) would ever fill this grid.
            NoMediaMessage = "Videos are not tag-indexed, so tag filters and the 'NSFW only' mode never match a video. " +
                             "Set Show to 'All' or 'Images' to see the images that match.";
        }
        else if (HasActiveTagFilters && MediaTypeFilter != GalleryMediaTypeFilter.Videos)
        {
            // Field-diagnosed trap: the tag filter DID match files, but the
            // date filter (default "Last 3 Months"), the search box or the
            // favorites toggle excluded every match — a partially built index
            // tends to cover the oldest files first, which is exactly what a
            // recent-only date window hides. Name the culprit and the fix.
            // (Under Videos the only drawer filter left is Hide NSFW, which
            // never removes a video, so the Show branch below explains it.)
            var culprits = JoinCulprits(GetHidingFilterCulprits());
            var dateIsCulprit = !string.Equals(SelectedDateFilter, "All Time", StringComparison.OrdinalIgnoreCase);
            var hiddenVideos = _videosHiddenByOtherFilters;
            var hidden = DescribeMediaCount(_tagMatchesHiddenByOtherFilters - hiddenVideos, hiddenVideos);
            NoMediaMessage = _tagMatchesHiddenByOtherFilters > 0
                ? ActiveTagFilters.Count > 0
                    ? $"{hidden} match your tag filter, but all of them are hidden by {culprits}. " +
                      (dateIsCulprit ? "Set the date filter to 'All Time' to see them." : "Adjust those filters to see them.")
                    : $"All {hidden} are hidden by your current filters — {culprits}. " +
                      "Adjust them to see the gallery."
                // Suggest building the index only when there is none: after
                // deleting the last tile a chip matched, the index exists.
                : IndexedImageCount > 0
                    ? "No images match your current filters. Try clearing the filters."
                    : "No images match your current filters. Try clearing the filters, or build the tag index if you haven't done that yet.";
        }
        else if (MediaTypeFilter != GalleryMediaTypeFilter.All)
        {
            // The gallery holds this kind, so the date window, search box or
            // favorites toggle is hiding it. The generic text would send the
            // user to Settings over folders that are fine.
            NoMediaMessage = $"No {showFilterKind} match your current filters — they are hidden by " +
                             $"{JoinCulprits(GetDateSearchFavoritesCulprits())}. Widen those filters, or set Show to 'All'.";
        }
        else
        {
            // Show = All and no drawer filter, yet the grid is empty over a
            // gallery that has media: the date window, search box or
            // favorites toggle hides all of it. The folders are fine.
            var videos = _allMediaItems.Count(i => i.IsVideo);
            var total = _allMediaItems.Count;
            NoMediaMessage = $"{DescribeMediaCount(total - videos, videos)} {(total == 1 ? "is" : "are")} hidden by " +
                             $"{JoinCulprits(GetDateSearchFavoritesCulprits())}. Widen those filters to see them.";
        }

        OnPropertyChanged(nameof(ShowConfigureFoldersHint));
    }

    private const string NoMediaInFoldersMessage =
        "No media found in enabled generation gallery folders. Check your Generation Galleries in Settings.";

    /// <summary>
    /// Gates the "Open Settings → Generation Galleries…" line under the
    /// empty-state message: always shown when no folders are enabled or they
    /// hold no media (that IS the fix), otherwise only when no filter is
    /// responsible for the grid being empty.
    /// </summary>
    public bool ShowConfigureFoldersHint => _emptyStateIsAboutFolders;

    /// <summary>Set by <see cref="UpdateNoMediaMessage"/> for the folder messages.</summary>
    private bool _emptyStateIsAboutFolders = true;

    /// <summary>
    /// Waits for any in-progress sort/filter/group operation to complete.
    /// Intended for test support.
    /// </summary>
    public Task WaitForSortingAsync() => _lastSortTask;

    private void ApplySortingAndGrouping()
    {
        if (_suppressFilterPasses)
            return;

        _lastSortTask = ApplySortingAndGroupingAsync();
    }

    /// <summary>
    /// Performs sorting, filtering and grouping asynchronously.
    /// The heavy LINQ work runs on a thread-pool thread via <see cref="Task.Run"/>.
    /// The final <see cref="BatchObservableCollection{T}.ReplaceAll"/> runs back on
    /// the calling context (UI thread) so no <c>Dispatcher.InvokeAsync</c> is needed,
    /// avoiding deadlocks during startup or from synchronous property-change handlers.
    /// </summary>
    private async Task ApplySortingAndGroupingAsync()
    {
        // Stamp this pass; any pass that is no longer the newest discards its
        // results instead of publishing them (see _sortGeneration).
        var generation = Interlocked.Increment(ref _sortGeneration);

        // Capture current filter/sort state for the background thread
        var allItems = _allMediaItems;
        var dateFilter = SelectedDateFilter;
        var searchText = SearchText;
        var sortOption = SelectedSortOption;
        var groupingOption = SelectedGroupingOption;
        var isGroupingEnabled = IsGroupingEnabled;
        var showFavoritesOnly = ShowFavoritesOnly;
        var mediaTypeFilter = MediaTypeFilter;
        var nsfwFilter = NsfwFilter;

        // Tag/NSFW filtering needs the database, so it's resolved here (async,
        // before the CPU-bound Task.Run below) rather than inside the closure.
        // Skipped entirely when no tag filter is active, so the common case
        // (typing in the filename search box) never touches the DB — and
        // memoized per (filters, NSFW mode), so keystrokes and sort changes
        // with an active filter don't re-query either.
        //
        // The two filters get different semantics on purpose:
        //  * Tag chips: intersection with the match set. Only indexed files
        //    can carry tags, so "must be in the set" is correct.
        //  * NSFW mode: works on the KNOWN-NSFW set. An unindexed file is
        //    "not known to be NSFW", not "excluded from the universe" —
        //    intersecting with the SFW result set (the previous shape) made
        //    Hide NSFW blank every unindexed image, i.e. the entire gallery
        //    when the index was never built.
        HashSet<string>? tagMatchPaths = null;
        HashSet<string>? knownNsfwPaths = null;
        var tagFilterFailed = false;
        if (HasActiveTagFilters && _tagIndexService is not null)
        {
            try
            {
                var cacheKey = string.Join("\u0001", ActiveTagFilters) + "\u0002" + nsfwFilter;
                var memoVersion = Volatile.Read(ref _tagSearchMemoVersion);
                var memo = _tagSearchMemo;
                if (memo is null || memo.Version != memoVersion
                    || !string.Equals(cacheKey, memo.Key, StringComparison.OrdinalIgnoreCase))
                {
                    HashSet<string>? tagMatches = null;
                    HashSet<string>? nsfwPaths = null;

                    if (ActiveTagFilters.Count > 0)
                    {
                        var tags = ActiveTagFilters.ToList();
                        var matches = await Task.Run(() => _tagIndexService.SearchAsync(tags, NsfwFilterMode.ShowAll));
                        tagMatches = matches.Select(Path.GetFullPath).ToHashSet(StringComparer.OrdinalIgnoreCase);
                    }

                    if (nsfwFilter != NsfwFilterMode.ShowAll)
                    {
                        var nsfw = await Task.Run(() => _tagIndexService.SearchAsync([], NsfwFilterMode.NsfwOnly));
                        nsfwPaths = nsfw.Select(Path.GetFullPath).ToHashSet(StringComparer.OrdinalIgnoreCase);
                    }

                    // Stamped with the version read BEFORE the lookup: if the
                    // index changed while it ran, this memo is already stale
                    // and the next pass misses it instead of reusing it.
                    // Stored only while still current, so it cannot push out
                    // the memo of a newer pass that ran after the invalidation.
                    // Check and store under the lock InvalidateTagSearchCache
                    // takes, so no invalidation lands between the two.
                    memo = new TagSearchMemo(cacheKey, memoVersion, tagMatches, nsfwPaths);
                    lock (_publishLock)
                    {
                        if (memoVersion == _tagSearchMemoVersion)
                            _tagSearchMemo = memo;
                    }
                }

                tagMatchPaths = memo.TagMatches;
                knownNsfwPaths = memo.KnownNsfwPaths;
            }
            catch (Exception ex)
            {
                // Fail CLOSED. A content filter the user believes is active
                // must not silently show everything: the previous fail-open
                // shape re-rendered every NSFW image while the "Filtered by:"
                // strip still claimed Hide NSFW was on. An empty grid plus a
                // status message is recoverable; that is not. The status text
                // and the memo reset happen at publish, so a pass a newer one
                // has already replaced cannot post its failure over it.
                Logger.Warning(ex, "Tag search failed; hiding results because a tag/NSFW filter is active");
                tagFilterFailed = true;
            }
        }

        // Run sorting, filtering, and group creation on a background thread
        var (sortedList, groups, hiddenTagMatches, hiddenVideos, scopedCounts, videoCount) = await Task.Run(() =>
        {
            IEnumerable<GenerationGalleryMediaItemViewModel> filtered = allItems;

            var cutoff = GetDateFilterCutoff(dateFilter);
            if (cutoff.HasValue)
            {
                filtered = filtered.Where(item => item.CreatedAtUtc >= cutoff.Value);
            }

            if (!string.IsNullOrWhiteSpace(searchText))
            {
                filtered = filtered.Where(item =>
                    item.FileName.Contains(searchText, StringComparison.OrdinalIgnoreCase));
            }

            if (showFavoritesOnly)
            {
                filtered = filtered.Where(item => item.IsFavorite);
            }

            if (mediaTypeFilter == GalleryMediaTypeFilter.Images)
            {
                filtered = filtered.Where(item => item.IsImage);
            }
            else if (mediaTypeFilter == GalleryMediaTypeFilter.Videos)
            {
                filtered = filtered.Where(item => item.IsVideo);
            }

            // Materialized checkpoint: everything the TOOLBAR filters
            // (date/search/favorites/media type) leave visible, before the drawer's
            // tag/NSFW filters apply. This is the scope the tag-cloud chip
            // counts are computed against below.
            var toolbarScoped = filtered.ToList();
            filtered = toolbarScoped;

            // The drawer's own filters (tag chips + NSFW mode) as a reusable
            // predicate: applied to the pipeline below AND evaluated against
            // the unfiltered item list to detect matches that the TOOLBAR
            // filters (date/search/favorites) are hiding.
            Func<GenerationGalleryMediaItemViewModel, bool>? drawerFilter = null;
            if (!tagFilterFailed && (tagMatchPaths is not null || knownNsfwPaths is not null))
            {
                drawerFilter = item =>
                {
                    var fullPath = Path.GetFullPath(item.FilePath);

                    if (tagMatchPaths is not null && !tagMatchPaths.Contains(fullPath))
                        return false;

                    if (knownNsfwPaths is not null)
                    {
                        var isKnownNsfw = knownNsfwPaths.Contains(fullPath);
                        if (nsfwFilter == NsfwFilterMode.HideNsfw && isKnownNsfw)
                            return false;
                        if (nsfwFilter == NsfwFilterMode.NsfwOnly && !isKnownNsfw)
                            return false;
                    }

                    return true;
                };
            }

            if (tagFilterFailed)
            {
                filtered = [];
            }
            else if (drawerFilter is not null)
            {
                filtered = filtered.Where(drawerFilter);
            }

            IEnumerable<GenerationGalleryMediaItemViewModel> sorted = filtered;

            if (string.Equals(sortOption, "Creation date", StringComparison.OrdinalIgnoreCase))
            {
                sorted = sorted.OrderByDescending(item => item.CreatedAtUtc)
                    .ThenBy(item => item.FileName, StringComparer.OrdinalIgnoreCase);
            }
            else
            {
                sorted = sorted.OrderBy(item => item.FileName, StringComparer.OrdinalIgnoreCase);
            }

            var resultList = sorted.ToList();

            // "Warn whenever something is hidden" (user requirement, verbatim):
            // the baseline is what the tag CHIPS alone would match gallery-wide
            // — the whole gallery when no chip is active. Everything that the
            // remaining filters (date window, search box, favorites toggle,
            // NSFW mode) removed from that baseline counts as hidden. The
            // chips themselves are exempt: narrowing to a tag is the search
            // the user asked for, not something being withheld from it.
            // Show = Images is exempt the same way: the videos it leaves out
            // are never tag-indexed, so they are not "images and tags" this
            // warning is about. Show = Videos does count — it hides images.
            var tagMatchesHiddenByOtherFilters = 0;
            var videosHiddenByOtherFilters = 0;
            var resultVideoCount = resultList.Count(item => item.IsVideo);
            if (!tagFilterFailed)
            {
                var baselineItems = mediaTypeFilter == GalleryMediaTypeFilter.Images
                    ? allItems.Where(item => item.IsImage)
                    : allItems;
                if (tagMatchPaths is not null)
                    baselineItems = baselineItems.Where(item => tagMatchPaths.Contains(Path.GetFullPath(item.FilePath)));
                var baseline = baselineItems.ToList();
                tagMatchesHiddenByOtherFilters = Math.Max(0, baseline.Count - resultList.Count);
                // The video share, so the empty state can say "1 image and
                // 1 video" like the footer instead of calling them all images.
                videosHiddenByOtherFilters = Math.Max(0, baseline.Count(item => item.IsVideo) - resultVideoCount);
            }

            // Scoped chip counts: how many toolbar-scoped items — further
            // restricted by the NSFW mode, but NOT by the tag chips — carry
            // each tag. This is exactly what clicking a single chip can
            // surface, so the cloud shows "in scope / total" instead of a
            // global count that clicks into an empty grid. Built from the
            // per-tile tag data hydrated at load/build time; unindexed items
            // carry no tags and naturally contribute nothing.
            var scopedTagCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in toolbarScoped)
            {
                if (knownNsfwPaths is not null)
                {
                    var isKnownNsfw = knownNsfwPaths.Contains(Path.GetFullPath(item.FilePath));
                    if (nsfwFilter == NsfwFilterMode.HideNsfw && isKnownNsfw)
                        continue;
                    if (nsfwFilter == NsfwFilterMode.NsfwOnly && !isKnownNsfw)
                        continue;
                }

                foreach (var tag in item.Tags)
                    scopedTagCounts[tag] = scopedTagCounts.GetValueOrDefault(tag) + 1;
            }

            // Zero-scoped chips are HIDDEN from the cloud, so all-zero counts
            // must mean "nothing in scope carries this tag" — not "tag data
            // simply isn't hydrated yet" (pre-hydration pass, or a cloud built
            // from index rows for files outside this gallery). When no item
            // gallery-wide carries any tag data, scope is unknown: report null
            // and let the chips keep their global counts instead of emptying
            // the whole cloud.
            var hasHydratedTagData = allItems.Any(i => i.Tags.Count > 0);

            // Build groups on background thread too
            List<GenerationGalleryGroupViewModel>? resultGroups = null;
            if (isGroupingEnabled)
            {
                resultGroups = (groupingOption switch
                {
                    "Day" => CreateDateGroups(resultList),
                    "Week" => CreateWeekGroups(resultList),
                    "Month" => CreateMonthGroups(resultList),
                    "Year" => CreateYearGroups(resultList),
                    "Folder" => CreateFolderGroups(resultList),
                    _ => Enumerable.Empty<GenerationGalleryGroupViewModel>()
                }).ToList();
            }

            return (resultList, resultGroups, tagMatchesHiddenByOtherFilters, videosHiddenByOtherFilters,
                hasHydratedTagData ? scopedTagCounts : null, resultVideoCount);
        });

        lock (_publishLock)
        {
            // A newer pass started while this one was querying/sorting — its
            // results describe a filter state the UI has already moved past.
            if (generation != Volatile.Read(ref _sortGeneration))
                return;

            if (tagFilterFailed)
            {
                StatusMessage = TagFilterUnavailableMessage;
                InvalidateTagSearchCache();
            }
            else if (StatusMessage == TagFilterUnavailableMessage)
            {
                // The index answered again (or no tag filter is active any
                // more), so the failure text no longer describes the grid.
                // It may have been written over the cloud's own failure: if
                // the newest cloud refresh failed, that text comes back.
                StatusMessage = _tagCloudFailed > _tagCloudPublished ? TagCloudUnavailableMessage : null;
            }

            // Raised once here, when the new counts land — not on the count's
            // own change (a second refresh, and none for the same total with a
            // different mix) nor on the Show switch (the old counts under the
            // new wording).
            _filteredVideoCount = videoCount;
            FilteredMatchCount = sortedList.Count;
            OnPropertyChanged(nameof(FilteredMatchCountText));
            _lastTagFilterFailed = tagFilterFailed;
            _tagMatchesHiddenByOtherFilters = hiddenTagMatches;
            _videosHiddenByOtherFilters = hiddenVideos;
            OnPropertyChanged(nameof(HasHiddenTagMatches));
            OnPropertyChanged(nameof(HiddenTagMatchesText));
            OnPropertyChanged(nameof(CanRevealHiddenMatches));

            _lastScopedTagCounts = scopedCounts;
            ApplyScopedTagCounts(scopedCounts);
            // Scoped counts decide chip VISIBILITY now (zero-scoped chips are
            // hidden), so the published cloud must be refreshed with them.
            ApplyTagCloudSearch();

            // Back on the original context (UI thread) — apply results directly
            ApplySortedResults(sortedList, groups);
        }
    }

    /// <summary>
    /// How many images matched the drawer's tag/NSFW filters but were
    /// excluded by the toolbar's date/search/favorites filters in the last
    /// pass. Feeds the drawer's "N more hidden" indicator and the empty-state
    /// message.
    /// </summary>
    private int _tagMatchesHiddenByOtherFilters;

    /// <summary>How many of <see cref="_tagMatchesHiddenByOtherFilters"/> are videos.</summary>
    private int _videosHiddenByOtherFilters;

    /// <summary>
    /// True when the last pass emptied the grid because the tag-index query
    /// failed (fail closed), so the empty state does not invent another cause.
    /// </summary>
    private bool _lastTagFilterFailed;

    /// <summary>
    /// The scoped chip counts from the last completed filter pass, kept so a
    /// tag-cloud refresh (which rebuilds the chip entries) can re-apply them
    /// without waiting for the next pass.
    /// </summary>
    private Dictionary<string, int>? _lastScopedTagCounts;

    /// <summary>True when any filter besides the tag chips hides images.</summary>
    public bool HasHiddenTagMatches => _tagMatchesHiddenByOtherFilters > 0;

    /// <summary>
    /// The widen-filters button only helps when a TOOLBAR filter is
    /// narrowing the view — it deliberately never touches the drawer's NSFW
    /// mode, so when that is the sole culprit the button would be a no-op.
    /// </summary>
    public bool CanRevealHiddenMatches =>
        !string.Equals(SelectedDateFilter, "All Time", StringComparison.OrdinalIgnoreCase)
        || !string.IsNullOrWhiteSpace(SearchText)
        || ShowFavoritesOnly
        || MediaTypeFilter != GalleryMediaTypeFilter.All;

    /// <summary>
    /// Deliberately counter-less (user feedback): the old "N hidden" number
    /// was baseline-minus-shown, so switching Show all → NSFW only made the
    /// count JUMP (fewer shown, same baseline) — arithmetically right,
    /// humanly wrong. Now it just names the filters actually narrowing the
    /// view.
    /// </summary>
    public string HiddenTagMatchesText
    {
        get => $"⚠ Due to {JoinCulprits(GetHidingFilterCulprits())}, images and tags may be hidden.";
    }

    /// <summary>
    /// Every active filter that can hide images: the toolbar's date window,
    /// search box and favorites toggle, Show = Videos, and the NSFW mode.
    /// Shared by the drawer warning and the empty state so the two name the
    /// same filters. Show = Images is never named: it hides only videos,
    /// which are untaggable and left out of the hidden-images baseline.
    /// </summary>
    private List<string> GetHidingFilterCulprits()
    {
        var culprits = GetDateSearchFavoritesCulprits();
        if (MediaTypeFilter == GalleryMediaTypeFilter.Videos)
            culprits.Add($"the Show filter ('{MediaTypeFilter}')");
        if (NsfwFilter != NsfwFilterMode.ShowAll)
            culprits.Add("the NSFW mode");
        return culprits;
    }

    /// <summary>
    /// Names the date window, search box and favorites toggle when each is
    /// narrowing the view — the toolbar filters an empty-state or warning
    /// message can point the user at.
    /// </summary>
    private List<string> GetDateSearchFavoritesCulprits()
    {
        var culprits = new List<string>();
        if (!string.Equals(SelectedDateFilter, "All Time", StringComparison.OrdinalIgnoreCase))
            culprits.Add($"the date filter ('{SelectedDateFilter}')");
        if (!string.IsNullOrWhiteSpace(SearchText))
            culprits.Add("the search box");
        if (ShowFavoritesOnly)
            culprits.Add("the favorites toggle");
        return culprits;
    }

    private static string JoinCulprits(List<string> culprits) => culprits.Count switch
    {
        0 => "the current filters",
        1 => culprits[0],
        _ => string.Join(", ", culprits.Take(culprits.Count - 1)) + " and " + culprits[^1],
    };

    /// <summary>
    /// One-click escape from the hidden-matches situation: widen the toolbar
    /// filters that can hide drawer-filter matches. Deliberately leaves the
    /// drawer's own filters (chips, NSFW mode) untouched — those are what the
    /// user is actively composing.
    /// </summary>
    [RelayCommand]
    private void RevealHiddenMatches()
    {
        // Each setter would start its own full filter pass; run one instead.
        _suppressFilterPasses = true;
        try
        {
            SelectedDateFilter = "All Time";
            SearchText = string.Empty;
            ShowFavoritesOnly = false;
            MediaTypeFilter = GalleryMediaTypeFilter.All;
        }
        finally
        {
            _suppressFilterPasses = false;
        }

        ApplySortingAndGrouping();
    }

    /// <summary>
    /// Set while several filter properties are reset together, so their
    /// change handlers do not each start a pass.
    /// </summary>
    private bool _suppressFilterPasses;

    private void ApplyScopedTagCounts(Dictionary<string, int>? scopedCounts)
    {
        // Null = scope unknown (no hydrated tag data anywhere) — fall back to
        // the global count so DisplayText collapses to "name (N)" and the
        // zero-scoped-chips-are-hidden rule can't empty the cloud.
        foreach (var entry in _allTagCloudEntries)
            entry.ScopedCount = scopedCounts?.GetValueOrDefault(entry.Name) ?? entry.Count;
    }

    private void ApplySortedResults(
        List<GenerationGalleryMediaItemViewModel> sortedList,
        List<GenerationGalleryGroupViewModel>? groups)
    {
        MediaItems.ReplaceAll(sortedList);

        // Only materialise the first page in the UI — the rest loads on scroll
        var initialPage = sortedList.Count <= InitialPageSize
            ? sortedList
            : sortedList.GetRange(0, InitialPageSize);
        VisibleMediaItems.ReplaceAll(initialPage);

        if (groups is not null)
        {
            GroupedMediaItems.ReplaceAll(groups);
        }
        else if (GroupedMediaItems.Count > 0)
        {
            GroupedMediaItems.ReplaceAll([]);
        }

        UpdateNoMediaMessage();

        OnPropertyChanged(nameof(HasMedia));
        OnPropertyChanged(nameof(HasNoMedia));
        OnPropertyChanged(nameof(HasMoreItems));
        UpdateSelectionState();
    }

    /// <summary>
    /// True when <see cref="VisibleMediaItems"/> does not yet contain all <see cref="MediaItems"/>.
    /// Used by the view to decide whether to request more items on scroll.
    /// </summary>
    public bool HasMoreItems => VisibleMediaItems.Count < MediaItems.Count;

    /// <summary>
    /// Appends the next page of items to <see cref="VisibleMediaItems"/>.
    /// Called by the view when the user scrolls near the bottom.
    /// </summary>
    public void LoadMoreItems()
    {
        if (_isLoadingMore || !HasMoreItems) return;
        _isLoadingMore = true;

        var currentCount = VisibleMediaItems.Count;
        var nextBatchEnd = Math.Min(currentCount + PageIncrement, MediaItems.Count);

        for (var i = currentCount; i < nextBatchEnd; i++)
        {
            VisibleMediaItems.Add(MediaItems[i]);
        }

        OnPropertyChanged(nameof(HasMoreItems));
        _isLoadingMore = false;
    }

    private void LoadDesignData()
    {
        _allMediaItems.Clear();
        _allMediaItems.Add(new GenerationGalleryMediaItemViewModel("C:\\Images\\Sample-01.png", false, DateTime.UtcNow.AddDays(-1), "Images"));
        _allMediaItems.Add(new GenerationGalleryMediaItemViewModel("C:\\Images\\Sample-02.jpg", false, DateTime.UtcNow, "Images"));
        _allMediaItems.Add(new GenerationGalleryMediaItemViewModel("C:\\Videos\\Sample-03.mp4", true, DateTime.UtcNow.AddHours(-4), "Videos"));

        ApplySortingAndGrouping();
    }

    private void SelectRange(GenerationGalleryMediaItemViewModel from, GenerationGalleryMediaItemViewModel to)
    {
        var fromIndex = MediaItems.IndexOf(from);
        var toIndex = MediaItems.IndexOf(to);

        if (fromIndex == -1 || toIndex == -1) return;

        var startIndex = Math.Min(fromIndex, toIndex);
        var endIndex = Math.Max(fromIndex, toIndex);

        for (var i = startIndex; i <= endIndex; i++)
        {
            MediaItems[i].IsSelected = true;
        }
    }

    private void ClearSelectionSilent()
    {
        foreach (var item in MediaItems)
        {
            item.IsSelected = false;
        }
    }

    private void UpdateSelectionState()
    {
        SelectionCount = MediaItems.Count(item => item.IsSelected);
        OnPropertyChanged(nameof(HasSelection));
        OnPropertyChanged(nameof(HasMultipleImagesSelected));
        OnPropertyChanged(nameof(SelectionText));
        OnPropertyChanged(nameof(HasFavorites));
        if (AddActions is not null)
            AddActions.CanAct = HasSelection;
        if (SendActions is not null)
            SendActions.CanAct = HasSelection;
        OpenFolderInExplorerCommand.NotifyCanExecuteChanged();
        SelectAllFavoritesCommand.NotifyCanExecuteChanged();
        ToggleSelectedFavoritesCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(AnySelectedIsFavorite));
        OnPropertyChanged(nameof(ToggleFavoritesButtonText));
    }

    /// <summary>
    /// The single exit from the gallery for media items — both delete
    /// commands and <see cref="OnActionsFilesMoved"/> route through here, so
    /// it is also where the tag index learns the files are gone. Takes a
    /// batch so a bulk delete issues ONE index prune (one DB context, one
    /// DELETE) instead of one chained task per file.
    /// </summary>
    private void RemoveMediaItems(IReadOnlyList<GenerationGalleryMediaItemViewModel> items)
    {
        if (items.Count == 0) return;

        foreach (var item in items)
        {
            _allMediaItems.Remove(item);
            MediaItems.Remove(item);
            VisibleMediaItems.Remove(item);
        }

        UpdateGroupedMediaItems(MediaItems.ToList());

        // Keep the "N images match" footer honest — it is otherwise only
        // written by the filter pipeline, which a removal does not re-run.
        _filteredVideoCount = MediaItems.Count(item => item.IsVideo);
        FilteredMatchCount = MediaItems.Count;
        OnPropertyChanged(nameof(FilteredMatchCountText));

        // The empty-state text is otherwise only written by a filter pass:
        // deleting the last tile a Show view held would leave the stale
        // "check Settings" fallback over a gallery that still has media.
        UpdateNoMediaMessage();

        OnPropertyChanged(nameof(HasMedia));
        OnPropertyChanged(nameof(HasNoMedia));
        OnPropertyChanged(nameof(HasMoreItems));

        var imagePaths = items.Where(i => i.IsImage).Select(i => i.FilePath).ToList();
        if (imagePaths.Count == 0) return;

        // TotalGalleryImageCount is computed from _allMediaItems, which just
        // changed — raise it and its dependents.
        OnPropertyChanged(nameof(TotalGalleryImageCount));
        OnPropertyChanged(nameof(IndexStatusText));

        if (_tagIndexService is null) return;

        // Fire-and-forget: pruning is best-effort consistency cleanup, not
        // something a delete should block on. Chained onto the previous prune
        // so overlapping bulk deletes run one at a time.
        _lastTagIndexPruneTask = PruneTagIndexEntriesAsync(imagePaths, _lastTagIndexPruneTask);
    }

    private void RemoveMediaItem(GenerationGalleryMediaItemViewModel item) => RemoveMediaItems([item]);

    /// <summary>
    /// Drops the index rows for files that just left the gallery and corrects
    /// <see cref="IndexedImageCount"/> by however many rows actually went —
    /// zero for files that were never indexed, so the counter stays honest
    /// without a second query to find out.
    /// </summary>
    private async Task PruneTagIndexEntriesAsync(IReadOnlyList<string> filePaths, Task previous)
    {
        try
        {
            await previous;
        }
        catch
        {
            // Defensive: this method swallows its own failures, so `previous`
            // should never be faulted. Catching anyway keeps one bad link from
            // poisoning every prune that chains onto it afterwards.
        }

        if (_tagIndexService is null) return;

        try
        {
            var removed = await _tagIndexService.RemoveIndexEntriesAsync(filePaths);
            if (removed > 0)
            {
                IndexedImageCount = Math.Max(0, IndexedImageCount - removed);
                InvalidateTagSearchCache();
            }
        }
        catch (Exception ex)
        {
            Logger.Warning(ex, "Failed to prune {Count} tag index entrie(s)", filePaths.Count);
        }
    }

    /// <summary>
    /// Waits for the index-prune calls started by <see cref="RemoveMediaItem"/>.
    /// Intended for test support.
    /// </summary>
    public Task WaitForTagIndexPruneAsync() => _lastTagIndexPruneTask;

    private int GetDefaultViewerIndex()
    {
        for (var i = 0; i < MediaItems.Count; i++)
        {
            if (MediaItems[i].IsSelected)
            {
                return i;
            }
        }

        return 0;
    }

    private static void DeleteFileIfExists(string filePath)
    {
        try
        {
            if (File.Exists(filePath))
            {
                File.Delete(filePath);
            }
        }
        catch
        {
        }
    }

    /// <summary>
    /// Drops the favorite entries of files that just left the gallery so the
    /// name does not linger in <c>.favorites.json</c> and resurrect as a
    /// favorite on the next file saved under it. Only files that actually
    /// left the disk qualify: <see cref="DeleteFileIfExists"/> swallows a
    /// locked or in-use file, and that file must keep its star. Best effort:
    /// a failed write must not fail the delete.
    /// </summary>
    private async Task ClearFavoritesAsync(IReadOnlyList<GenerationGalleryMediaItemViewModel> items)
    {
        if (_favoritesService is null) return;

        foreach (var item in items.Where(i => i.IsFavorite && !File.Exists(i.FilePath)))
        {
            try
            {
                await _favoritesService.SetFavoriteAsync(item.FilePath, false);
                item.IsFavorite = false;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Logger.Warning(ex, "Could not clear favorite entry for {Path}", item.FilePath);
            }
        }
    }

    /// <summary>
    /// Returns the file paths of all currently selected media items.
    /// Used by the View for clipboard copy and drag-and-drop operations.
    /// </summary>
    public IReadOnlyList<string> GetSelectedFilePaths()
    {
        return MediaItems
            .Where(item => item.IsSelected)
            .Select(item => item.FilePath)
            .ToList();
    }

    /// <summary>
    /// Opens the containing folder(s) of the selected image(s) in Windows Explorer.
    /// If multiple origins exist, each is opened in a separate window.
    /// Shows a confirmation dialog when more than 3 distinct folders would be opened.
    /// </summary>
    [RelayCommand(CanExecute = nameof(HasSelection))]
    private async Task OpenFolderInExplorerAsync()
    {
        var selectedItems = MediaItems.Where(item => item.IsSelected).ToList();
        if (selectedItems.Count == 0) return;

        var distinctFolders = selectedItems
            .Select(item => Path.GetDirectoryName(item.FilePath))
            .Where(folder => !string.IsNullOrWhiteSpace(folder))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (distinctFolders.Count == 0) return;

        if (distinctFolders.Count > 3 && DialogService is not null)
        {
            var confirm = await DialogService.ShowConfirmAsync(
                "Open Multiple Folders",
                $"This will open {distinctFolders.Count} Explorer windows. Do you want to continue?");

            if (!confirm) return;
        }

        foreach (var folder in distinctFolders)
        {
            try
            {
                if (distinctFolders.Count == 1 && selectedItems.Count == 1)
                {
                    ProcessLauncher.OpenFolderAndSelectFile(selectedItems[0].FilePath);
                }
                else
                {
                    ProcessLauncher.OpenFolder(folder!);
                }
            }
            catch
            {
                // Ignore errors opening Explorer - not critical
            }
        }
    }

    private void UpdateGroupingOptions()
    {
        _isUpdatingGroupingOptions = true;
        GroupingOptions.Clear();

        IEnumerable<string> options = string.Equals(SelectedSortOption, "Creation date", StringComparison.OrdinalIgnoreCase)
            ? ["Day", "Week", "Month", "Year", "None"]
            : ["Folder", "None"];

        foreach (var option in options)
        {
            GroupingOptions.Add(option);
        }

        if (!GroupingOptions.Any(option => string.Equals(option, SelectedGroupingOption, StringComparison.OrdinalIgnoreCase)))
        {
            SelectedGroupingOption = "None";
        }

        _isUpdatingGroupingOptions = false;
        OnPropertyChanged(nameof(IsGroupingEnabled));
    }

    private void UpdateGroupedMediaItems(IReadOnlyList<GenerationGalleryMediaItemViewModel> sortedItems)
    {
        if (!IsGroupingEnabled)
        {
            if (GroupedMediaItems.Count > 0)
            {
                GroupedMediaItems.ReplaceAll([]);
            }
            return;
        }

        var groups = (SelectedGroupingOption switch
        {
            "Day" => CreateDateGroups(sortedItems),
            "Week" => CreateWeekGroups(sortedItems),
            "Month" => CreateMonthGroups(sortedItems),
            "Year" => CreateYearGroups(sortedItems),
            "Folder" => CreateFolderGroups(sortedItems),
            _ => Enumerable.Empty<GenerationGalleryGroupViewModel>()
        }).ToList();

        GroupedMediaItems.ReplaceAll(groups);
    }

    private static IEnumerable<GenerationGalleryGroupViewModel> CreateDateGroups(IEnumerable<GenerationGalleryMediaItemViewModel> items)
    {
        return items
            .GroupBy(item => item.CreatedAtUtc.ToLocalTime().Date)
            .OrderByDescending(group => group.Key)
            .Select(group => new GenerationGalleryGroupViewModel(
                group.Key.ToString("MMM dd, yyyy", CultureInfo.CurrentCulture),
                group));
    }

    private static IEnumerable<GenerationGalleryGroupViewModel> CreateWeekGroups(IEnumerable<GenerationGalleryMediaItemViewModel> items)
    {
        return items
            .GroupBy(item =>
            {
                var local = item.CreatedAtUtc.ToLocalTime();
                return (Year: ISOWeek.GetYear(local), Week: ISOWeek.GetWeekOfYear(local));
            })
            .OrderByDescending(group => group.Key.Year)
            .ThenByDescending(group => group.Key.Week)
            .Select(group =>
            {
                var label = $"Week {group.Key.Week} ({group.Key.Year})";
                return new GenerationGalleryGroupViewModel(label, group);
            });
    }

    private static IEnumerable<GenerationGalleryGroupViewModel> CreateMonthGroups(IEnumerable<GenerationGalleryMediaItemViewModel> items)
    {
        return items
            .GroupBy(item =>
            {
                var local = item.CreatedAtUtc.ToLocalTime();
                return new DateTime(local.Year, local.Month, 1);
            })
            .OrderByDescending(group => group.Key)
            .Select(group => new GenerationGalleryGroupViewModel(
                group.Key.ToString("MMMM yyyy", CultureInfo.CurrentCulture),
                group));
    }

    private static IEnumerable<GenerationGalleryGroupViewModel> CreateYearGroups(IEnumerable<GenerationGalleryMediaItemViewModel> items)
    {
        return items
            .GroupBy(item => item.CreatedAtUtc.ToLocalTime().Year)
            .OrderByDescending(group => group.Key)
            .Select(group => new GenerationGalleryGroupViewModel(group.Key.ToString(CultureInfo.CurrentCulture), group));
    }

    private static IEnumerable<GenerationGalleryGroupViewModel> CreateFolderGroups(IEnumerable<GenerationGalleryMediaItemViewModel> items)
    {
        return items
            .GroupBy(item => item.FolderGroupName, StringComparer.OrdinalIgnoreCase)
            .OrderBy(group => group.Key, StringComparer.OrdinalIgnoreCase)
            .Select(group => new GenerationGalleryGroupViewModel(group.Key, group));
    }

    private static string GetFolderGroupName(string root, string filePath)
    {
        var trimmedRoot = root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var rootName = Path.GetFileName(trimmedRoot);
        if (string.IsNullOrWhiteSpace(rootName))
        {
            rootName = trimmedRoot;
        }

        var relativePath = Path.GetRelativePath(root, filePath);
        var relativeDirectory = Path.GetDirectoryName(relativePath);
        if (string.IsNullOrWhiteSpace(relativeDirectory) || relativeDirectory == ".")
        {
            return rootName;
        }

        var normalized = relativeDirectory.Replace(Path.DirectorySeparatorChar, '/');
        if (Path.AltDirectorySeparatorChar != Path.DirectorySeparatorChar)
        {
            normalized = normalized.Replace(Path.AltDirectorySeparatorChar, '/');
        }

        return $"{rootName}/{normalized}";
    }

    private static DateTime? GetDateFilterCutoff(string filter)
    {
        var now = DateTime.UtcNow;
        return filter switch
        {
            "Last 10 Days" => now.AddDays(-10),
            "Last 30 Days" => now.AddDays(-30),
            "Last 3 Months" => now.AddMonths(-3),
            "Last 6 Months" => now.AddMonths(-6),
            "This Year" => new DateTime(now.Year, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            _ => null // "All Time"
        };
    }
}
