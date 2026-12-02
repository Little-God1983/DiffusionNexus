using DiffusionNexus.Domain.Enums;
using DiffusionNexus.Domain.Models;
using DiffusionNexus.Domain.Services;
using DiffusionNexus.Domain.Utilities;
using Serilog;

namespace DiffusionNexus.Inference.Captioning;

/// <summary>
/// Manages vision-language model files for AI image captioning.
/// Handles model downloading, path management, and status checking.
/// </summary>
public sealed class CaptioningModelManager
{
    private const string ModelDirectory = "CaptioningModels";

    // LLaVA v1.6 34B Model
    private const string LLaVaModelFileName = "llava-v1.6-34b.Q4_K_M.gguf";
    private const string LLaVaModelUrl = "https://huggingface.co/cjpais/llava-v1.6-34b-gguf/resolve/main/llava-v1.6-34b.Q4_K_M.gguf";
    private const long ExpectedLLaVaSizeBytes = 20_658_710_784; // ~19.2GB

    // LLaVA CLIP Projector (required for vision)
    private const string LLaVaClipProjectorFileName = "mmproj-model-f16.gguf";
    private const string LLaVaClipProjectorUrl = "https://huggingface.co/cjpais/llava-v1.6-34b-gguf/resolve/main/mmproj-model-f16.gguf";
    private const long ExpectedLLaVaClipSizeBytes = 699_985_504; // ~0.7GB

    // Qwen 2.5 VL 7B Model (unsloth public GGUF repo)
    private const string Qwen25VLModelFileName = "Qwen2.5-VL-7B-Instruct-Q4_K_M.gguf";
    private const string Qwen25VLModelUrl = "https://huggingface.co/unsloth/Qwen2.5-VL-7B-Instruct-GGUF/resolve/main/Qwen2.5-VL-7B-Instruct-Q4_K_M.gguf";
    private const long ExpectedQwen25VLSizeBytes = 4_683_072_384; // ~4.4GB

    // Qwen 2.5 VL CLIP Projector
    private const string Qwen25VLClipProjectorFileName = "mmproj-Qwen2.5-VL-7B-F16.gguf";
    private const string Qwen25VLClipProjectorUrl = "https://huggingface.co/unsloth/Qwen2.5-VL-7B-Instruct-GGUF/resolve/main/mmproj-F16.gguf";
    private const long ExpectedQwen25VLClipSizeBytes = 1_354_163_040; // ~1.3GB

    // Qwen 3 VL 8B Model (Official Qwen repo)
    private const string Qwen3VLModelFileName = "Qwen3VL-8B-Instruct-Q4_K_M.gguf";
    private const string Qwen3VLModelUrl = "https://huggingface.co/Qwen/Qwen3-VL-8B-Instruct-GGUF/resolve/main/Qwen3VL-8B-Instruct-Q4_K_M.gguf";
    private const long ExpectedQwen3VLSizeBytes = 5_027_784_800; // ~4.7GB

    // Qwen 3 VL CLIP Projector (mmproj)
    private const string Qwen3VLClipProjectorFileName = "mmproj-Qwen3VL-8B-Instruct-F16.gguf";
    private const string Qwen3VLClipProjectorUrl = "https://huggingface.co/Qwen/Qwen3-VL-8B-Instruct-GGUF/resolve/main/mmproj-Qwen3VL-8B-Instruct-F16.gguf";
    private const long ExpectedQwen3VLClipSizeBytes = 1_159_029_824; // ~1.1GB

    /// <summary>
    /// One row in the VRAM tier table for a downloadable captioning model.
    /// Mirrors the pair of files (base GGUF + matching mmproj) that need to
    /// land on disk for a given VRAM budget. Sizes are nominal HuggingFace
    /// figures used for status checks and progress totals; actual on-disk
    /// sizes may differ by a few percent due to LFS metadata.
    /// </summary>
    private sealed record VramTier(
        int VramGb,
        string ModelFileName, string ModelUrl, long ModelSizeBytes,
        string MmprojFileName, string MmprojUrl, long MmprojSizeBytes);

    private const string AbliteratedCaptionBase =
        "https://huggingface.co/mradermacher/Qwen3-VL-8B-Abliterated-Caption-it-GGUF/resolve/main/";
    private const string NsfwCaptionV4Base =
        "https://huggingface.co/mradermacher/Qwen3-VL-8B-NSFW-Caption-V4-GGUF/resolve/main/";

    /// <summary>
    /// VRAM tier lookup. Conservative quant picks per tier, leaving ~30% VRAM
    /// headroom for KV cache + Qwen3-VL's image-token budget. 32 GB stays on
    /// Q8_0 because Q8 is near-lossless and the jump to f16 doubles memory
    /// for negligible quality gain.
    /// </summary>
    private static readonly Dictionary<(CaptioningModelType, int), VramTier> _vramTiers = new()
    {
        // ── Abliterated-Caption-it ──────────────────────────────────────
        { (CaptioningModelType.Qwen3_VL_8B_Abliterated_Caption,  8), new VramTier( 8,
            "Qwen3-VL-8B-Abliterated-Caption-it.Q4_K_M.gguf",
            AbliteratedCaptionBase + "Qwen3-VL-8B-Abliterated-Caption-it.Q4_K_M.gguf",
            5_030_000_000,
            "Qwen3-VL-8B-Abliterated-Caption-it.mmproj-Q8_0.gguf",
            AbliteratedCaptionBase + "Qwen3-VL-8B-Abliterated-Caption-it.mmproj-Q8_0.gguf",
            752_000_000) },
        { (CaptioningModelType.Qwen3_VL_8B_Abliterated_Caption, 12), new VramTier(12,
            "Qwen3-VL-8B-Abliterated-Caption-it.Q5_K_M.gguf",
            AbliteratedCaptionBase + "Qwen3-VL-8B-Abliterated-Caption-it.Q5_K_M.gguf",
            5_850_000_000,
            "Qwen3-VL-8B-Abliterated-Caption-it.mmproj-f16.gguf",
            AbliteratedCaptionBase + "Qwen3-VL-8B-Abliterated-Caption-it.mmproj-f16.gguf",
            1_160_000_000) },
        { (CaptioningModelType.Qwen3_VL_8B_Abliterated_Caption, 16), new VramTier(16,
            "Qwen3-VL-8B-Abliterated-Caption-it.Q6_K.gguf",
            AbliteratedCaptionBase + "Qwen3-VL-8B-Abliterated-Caption-it.Q6_K.gguf",
            6_730_000_000,
            "Qwen3-VL-8B-Abliterated-Caption-it.mmproj-f16.gguf",
            AbliteratedCaptionBase + "Qwen3-VL-8B-Abliterated-Caption-it.mmproj-f16.gguf",
            1_160_000_000) },
        { (CaptioningModelType.Qwen3_VL_8B_Abliterated_Caption, 24), new VramTier(24,
            "Qwen3-VL-8B-Abliterated-Caption-it.Q8_0.gguf",
            AbliteratedCaptionBase + "Qwen3-VL-8B-Abliterated-Caption-it.Q8_0.gguf",
            8_710_000_000,
            "Qwen3-VL-8B-Abliterated-Caption-it.mmproj-f16.gguf",
            AbliteratedCaptionBase + "Qwen3-VL-8B-Abliterated-Caption-it.mmproj-f16.gguf",
            1_160_000_000) },
        { (CaptioningModelType.Qwen3_VL_8B_Abliterated_Caption, 32), new VramTier(32,
            "Qwen3-VL-8B-Abliterated-Caption-it.Q8_0.gguf",
            AbliteratedCaptionBase + "Qwen3-VL-8B-Abliterated-Caption-it.Q8_0.gguf",
            8_710_000_000,
            "Qwen3-VL-8B-Abliterated-Caption-it.mmproj-f16.gguf",
            AbliteratedCaptionBase + "Qwen3-VL-8B-Abliterated-Caption-it.mmproj-f16.gguf",
            1_160_000_000) },

        // ── NSFW-Caption-V4 ────────────────────────────────────────────
        { (CaptioningModelType.Qwen3_VL_8B_NSFW_Caption_V4,  8), new VramTier( 8,
            "Qwen3-VL-8B-NSFW-Caption-V4.Q4_K_M.gguf",
            NsfwCaptionV4Base + "Qwen3-VL-8B-NSFW-Caption-V4.Q4_K_M.gguf",
            5_027_785_824,
            "Qwen3-VL-8B-NSFW-Caption-V4.mmproj-Q8_0.gguf",
            NsfwCaptionV4Base + "Qwen3-VL-8B-NSFW-Caption-V4.mmproj-Q8_0.gguf",
            752_290_272) },
        { (CaptioningModelType.Qwen3_VL_8B_NSFW_Caption_V4, 12), new VramTier(12,
            "Qwen3-VL-8B-NSFW-Caption-V4.Q5_K_M.gguf",
            NsfwCaptionV4Base + "Qwen3-VL-8B-NSFW-Caption-V4.Q5_K_M.gguf",
            5_851_114_592,
            "Qwen3-VL-8B-NSFW-Caption-V4.mmproj-f16.gguf",
            NsfwCaptionV4Base + "Qwen3-VL-8B-NSFW-Caption-V4.mmproj-f16.gguf",
            1_159_030_368) },
        { (CaptioningModelType.Qwen3_VL_8B_NSFW_Caption_V4, 16), new VramTier(16,
            "Qwen3-VL-8B-NSFW-Caption-V4.Q6_K.gguf",
            NsfwCaptionV4Base + "Qwen3-VL-8B-NSFW-Caption-V4.Q6_K.gguf",
            6_725_901_408,
            "Qwen3-VL-8B-NSFW-Caption-V4.mmproj-f16.gguf",
            NsfwCaptionV4Base + "Qwen3-VL-8B-NSFW-Caption-V4.mmproj-f16.gguf",
            1_159_030_368) },
        { (CaptioningModelType.Qwen3_VL_8B_NSFW_Caption_V4, 24), new VramTier(24,
            "Qwen3-VL-8B-NSFW-Caption-V4.Q8_0.gguf",
            NsfwCaptionV4Base + "Qwen3-VL-8B-NSFW-Caption-V4.Q8_0.gguf",
            8_709_520_480,
            "Qwen3-VL-8B-NSFW-Caption-V4.mmproj-f16.gguf",
            NsfwCaptionV4Base + "Qwen3-VL-8B-NSFW-Caption-V4.mmproj-f16.gguf",
            1_159_030_368) },
        { (CaptioningModelType.Qwen3_VL_8B_NSFW_Caption_V4, 32), new VramTier(32,
            "Qwen3-VL-8B-NSFW-Caption-V4.Q8_0.gguf",
            NsfwCaptionV4Base + "Qwen3-VL-8B-NSFW-Caption-V4.Q8_0.gguf",
            8_709_520_480,
            "Qwen3-VL-8B-NSFW-Caption-V4.mmproj-f16.gguf",
            NsfwCaptionV4Base + "Qwen3-VL-8B-NSFW-Caption-V4.mmproj-f16.gguf",
            1_159_030_368) },
    };

    /// <summary>Canonical VRAM tiers offered for downloadable captioning models.</summary>
    private static readonly int[] DefaultVramTiers = { 8, 12, 16, 24, 32 };

    /// <summary>
    /// Default download/install directory, also the first search path.
    /// </summary>
    private readonly string _modelsBasePath;

    /// <summary>
    /// Static search paths known at construction time: the default base path
    /// plus anything from the <c>DIFFUSION_NEXUS_CAPTIONING_MODELS_DIR</c>
    /// environment variable. ComfyUI installation paths are added lazily via
    /// <see cref="_extraSearchPathsProvider"/>.
    /// </summary>
    private readonly IReadOnlyList<string> _staticSearchPaths;

    /// <summary>
    /// Lazily evaluated callback that returns additional roots to scan — used
    /// to wire ComfyUI installation directories (including paths from
    /// <c>extra_model_paths.yaml</c>) without making this project depend on
    /// the UI/data access layers.
    /// </summary>
    private readonly Func<IReadOnlyList<string>>? _extraSearchPathsProvider;

    private readonly HttpClient _httpClient;
    private readonly object _downloadLock = new();
    private readonly Dictionary<CaptioningModelType, bool> _downloadingModels = new();

    /// <summary>
    /// Reports the on-disk length of a file, in bytes. Defaults to
    /// <see cref="FileInfo.Length"/>; every "is this file the right size"
    /// check in this class goes through it so tests can inject fake sizes
    /// instead of writing real multi-gigabyte fixtures to disk.
    /// </summary>
    private readonly Func<string, long> _fileSizeProbe;

    /// <summary>
    /// Environment variable read at construction to add extra search paths.
    /// Separator is the platform's <see cref="Path.PathSeparator"/> (';' on Windows).
    /// </summary>
    public const string ExtraSearchPathsEnvVar = "DIFFUSION_NEXUS_CAPTIONING_MODELS_DIR";

    /// <summary>
    /// Creates a new CaptioningModelManager with the default models directory.
    /// </summary>
    public CaptioningModelManager() : this(null, null, null) { }

    /// <summary>
    /// Creates a new CaptioningModelManager.
    /// </summary>
    /// <param name="modelsBasePath">Optional custom path for model storage.</param>
    /// <param name="httpClient">Optional HttpClient for downloads.</param>
    /// <param name="extraSearchPathsProvider">
    /// Optional callback invoked at each resolution to obtain additional root
    /// directories to scan recursively. Wire this to a ComfyUI installation
    /// path provider so users' existing GGUF/mmproj files (including paths
    /// declared in <c>extra_model_paths.yaml</c>) are discovered automatically.
    /// The callback is invoked lazily, so it can return live results without
    /// requiring the manager to be reconstructed when installations change.
    /// </param>
    /// <param name="fileSizeProbe">
    /// Optional override for reading a file's length. Defaults to
    /// <see cref="FileInfo.Length"/> on the real filesystem. Exposed purely as
    /// a test seam — production callers should never need to pass this.
    /// </param>
    /// <param name="freeSpaceProbe">
    /// Optional override for reading free space on a path's volume. Defaults to
    /// <see cref="DiskSpace.TryGetAvailableSpace"/>. Test seam only.
    /// </param>
    public CaptioningModelManager(
        string? modelsBasePath,
        HttpClient? httpClient,
        Func<IReadOnlyList<string>>? extraSearchPathsProvider = null,
        Func<string, long>? fileSizeProbe = null,
        Func<string, FreeSpaceResult>? freeSpaceProbe = null)
    {
        _modelsBasePath = modelsBasePath ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "DiffusionNexus",
            ModelDirectory);

        _httpClient = httpClient ?? new HttpClient();
        _httpClient.Timeout = TimeSpan.FromHours(2); // Large model download timeout

        Directory.CreateDirectory(_modelsBasePath);
        SweepOrphanedPartials(_modelsBasePath);

        _staticSearchPaths = BuildStaticSearchPaths(_modelsBasePath);
        _extraSearchPathsProvider = extraSearchPathsProvider;
        _fileSizeProbe = fileSizeProbe ?? (static path => new FileInfo(path).Length);
        _freeSpaceProbe = freeSpaceProbe ?? (path => DiskSpace.TryGetAvailableSpace(path));
    }

    /// <summary>
    /// Safety margin the free-space preflight demands on top of a file's
    /// expected size, so a download can't grind the volume to zero bytes free
    /// (which destabilizes Windows when the volume is C:).
    /// </summary>
    /// <remarks>
    /// Public because the destination picker gates its OK button on the same question and must
    /// demand the same headroom. It compared bare size against free bytes, so a destination with
    /// 8.1 GB free showed a green "OK — need 8.0 GB" and the download refused one call later,
    /// after the user had committed.
    /// </remarks>
    public const long FreeSpaceMarginBytes = 256L * 1024 * 1024;

    /// <summary>
    /// Whether <paramref name="space"/> can take <paramref name="requiredBytes"/> with the
    /// preflight's headroom. The single answer the picker and
    /// <see cref="DownloadFileInternalAsync"/> both use, so they cannot disagree.
    /// </summary>
    public static bool HasRoomFor(FreeSpaceResult space, long requiredBytes) => space.Kind switch
    {
        FreeSpaceKind.Unreachable => false,
        FreeSpaceKind.Unknown => true,
        _ => requiredBytes <= 0 || space.FreeBytes >= requiredBytes + FreeSpaceMarginBytes,
    };

    private readonly Func<string, FreeSpaceResult> _freeSpaceProbe;

    /// <summary>
    /// Deletes leftover <c>*.download</c> partials in <paramref name="directory"/>.
    /// The in-download cleanup only runs for in-process failures — a crashed or
    /// killed app orphans its partial forever (seen in the field: a 3.7 GB GGUF
    /// partial sat in LocalAppData for months). An actively-written partial is
    /// protected by its exclusive <see cref="FileShare.None"/> handle: deleting
    /// it throws and the sweep skips it.
    /// </summary>
    private static void SweepOrphanedPartials(string directory)
    {
        try
        {
            foreach (var partial in Directory.EnumerateFiles(directory, "*.download", SearchOption.TopDirectoryOnly))
            {
                try
                {
                    File.Delete(partial);
                    Log.Information("Removed orphaned partial download: {Path}", partial);
                }
                catch (IOException) { /* actively written right now — leave it */ }
                catch (UnauthorizedAccessException) { /* not ours to delete */ }
            }
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Orphaned-partial sweep failed for {Directory}", directory);
        }
    }

    /// <summary>
    /// Builds the ordered list of directories to scan when resolving a model
    /// file. The base path comes first, followed by any directories listed in
    /// the <see cref="ExtraSearchPathsEnvVar"/> environment variable (separated
    /// by <see cref="Path.PathSeparator"/>). Duplicates are removed; missing
    /// directories are kept in the list so the order of preference stays
    /// stable if the user later creates them.
    /// </summary>
    private static IReadOnlyList<string> BuildStaticSearchPaths(string basePath)
    {
        var paths = new List<string> { basePath };

        var envValue = Environment.GetEnvironmentVariable(ExtraSearchPathsEnvVar);
        if (!string.IsNullOrWhiteSpace(envValue))
        {
            foreach (var raw in envValue.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (!paths.Contains(raw, StringComparer.OrdinalIgnoreCase))
                {
                    paths.Add(raw);
                }
            }
        }

        return paths;
    }

    /// <summary>
    /// All directories currently scanned when resolving a model — static paths
    /// plus the live result from <see cref="_extraSearchPathsProvider"/>.
    /// </summary>
    private IReadOnlyList<string> GetCurrentSearchPaths()
    {
        if (_extraSearchPathsProvider is null)
        {
            return _staticSearchPaths;
        }

        var merged = new List<string>(_staticSearchPaths);
        try
        {
            foreach (var extra in _extraSearchPathsProvider())
            {
                if (!string.IsNullOrWhiteSpace(extra) &&
                    !merged.Contains(extra, StringComparer.OrdinalIgnoreCase))
                {
                    merged.Add(extra);
                }
            }
        }
        catch (Exception ex)
        {
            // A misbehaving provider should never block the default resolution.
            Log.Warning(ex, "Extra captioning search-paths provider threw — falling back to static paths only.");
        }
        return merged;
    }

    /// <summary>
    /// Walks every search path looking for <paramref name="fileName"/>. Each
    /// path is checked as both a direct parent (file sits at <c>dir/fileName</c>)
    /// and as a root to scan recursively — that recursive walk is what lets us
    /// find a user-supplied GGUF stashed in ComfyUI's nested model tree (e.g.
    /// <c>ComfyUI/models/text_encoders/.../*.gguf</c>) without hardcoding every
    /// possible subfolder. Returns the first hit; falls back to the default
    /// base path so download targets remain stable when nothing exists yet.
    /// </summary>
    private string ResolveFile(string fileName)
    {
        // Fast path: check the exact paths we ourselves write files into —
        // the Core default folder, the per-install <models>/Captioning
        // subfolder, and the top of each search path. This covers every
        // download we initiate and is O(searchPaths × 3) file existence
        // checks, no directory enumeration. UI bindings query model status
        // a lot when the user changes the dropdown, so keeping this path
        // synchronous-but-cheap removes the multi-second hang.
        foreach (var dir in GetCurrentSearchPaths())
        {
            if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
                continue;

            var direct = Path.Combine(dir, fileName);
            if (File.Exists(direct))
                return direct;

            // Sibling we use as the default subfolder for ComfyUI roots.
            var inCaptioningSub = Path.Combine(dir, CaptioningSubfolderName, fileName);
            if (File.Exists(inCaptioningSub))
                return inCaptioningSub;
        }

        // Slow path: full recursive scan, but only when the fast path missed.
        // Cached for a short TTL so UI bindings querying the same filename
        // repeatedly (which they do — IsModelReady fires on every selector
        // change) don't keep walking the disk.
        if (TryResolveCached(fileName, out var cachedHit))
            return cachedHit ?? Path.Combine(_modelsBasePath, fileName);

        string? deepHit = null;
        foreach (var dir in GetCurrentSearchPaths())
        {
            if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
                continue;

            try
            {
                var match = Directory.EnumerateFiles(dir, fileName, SearchOption.AllDirectories).FirstOrDefault();
                if (match is not null)
                {
                    deepHit = match;
                    break;
                }
            }
            catch (UnauthorizedAccessException) { /* unreadable subtree — skip */ }
            catch (IOException)              { /* locked subtree — skip */ }
        }

        CacheResolution(fileName, deepHit);
        return deepHit ?? Path.Combine(_modelsBasePath, fileName);
    }

    private readonly object _resolveCacheLock = new();
    private readonly Dictionary<string, (string? Path, DateTime Expires)> _resolveCache =
        new(StringComparer.OrdinalIgnoreCase);
    private static readonly TimeSpan ResolveCacheTtl = TimeSpan.FromSeconds(10);

    private bool TryResolveCached(string fileName, out string? path)
    {
        lock (_resolveCacheLock)
        {
            if (_resolveCache.TryGetValue(fileName, out var entry) && entry.Expires > DateTime.UtcNow)
            {
                path = entry.Path;
                return true;
            }
        }
        path = null;
        return false;
    }

    private void CacheResolution(string fileName, string? path)
    {
        lock (_resolveCacheLock)
        {
            _resolveCache[fileName] = (path, DateTime.UtcNow + ResolveCacheTtl);
        }
    }

    /// <summary>
    /// Invalidates the file-resolution cache. Called from the download path
    /// so the next status check sees freshly-downloaded files immediately
    /// rather than waiting for the TTL.
    /// </summary>
    private void InvalidateResolveCache()
    {
        lock (_resolveCacheLock) _resolveCache.Clear();
    }

    /// <summary>
    /// True for models that support VRAM-tier-aware downloads (a row exists in
    /// <see cref="_vramTiers"/>). The legacy upstream-URL models and the
    /// user-supplied abliterated entry return false here.
    /// </summary>
    public static bool IsTieredDownloadable(CaptioningModelType modelType)
        => modelType is CaptioningModelType.Qwen3_VL_8B_Abliterated_Caption
                     or CaptioningModelType.Qwen3_VL_8B_NSFW_Caption_V4;

    /// <summary>
    /// True for any model the manager knows how to fetch. Drives whether the
    /// Captioning dialog row shows a Download button. Tiered models route
    /// through the VRAM-tier-aware overload; non-tiered models (LLaVA,
    /// Qwen2.5, Qwen3 vanilla) use the legacy single-file URL constants.
    /// </summary>
    public static bool IsDownloadable(CaptioningModelType modelType)
        => modelType is CaptioningModelType.LLaVA_v1_6_34B
                     or CaptioningModelType.Qwen2_5_VL_7B
                     or CaptioningModelType.Qwen3_VL_8B
                     or CaptioningModelType.Qwen3_VL_8B_Abliterated_Caption
                     or CaptioningModelType.Qwen3_VL_8B_NSFW_Caption_V4;

    /// <summary>
    /// VRAM tiers (in GB) available for a downloadable model. Empty array for
    /// models that don't support tiered downloads.
    /// </summary>
    public static int[] GetSupportedVramTiers(CaptioningModelType modelType)
        => IsTieredDownloadable(modelType) ? (int[])DefaultVramTiers.Clone() : Array.Empty<int>();

    /// <summary>
    /// Picks the largest VRAM tier whose budget is &lt;= <paramref name="requestedGb"/>.
    /// Mirrors the ComfyUI <c>VramProfileHelper</c> "best fitting profile"
    /// behaviour so a card with more VRAM than any defined tier still maps
    /// onto our top tier instead of erroring out.
    /// </summary>
    private static VramTier? PickFittingTier(CaptioningModelType modelType, int requestedGb)
    {
        VramTier? best = null;
        foreach (var ((t, gb), tier) in _vramTiers)
        {
            if (t != modelType || gb > requestedGb) continue;
            if (best is null || gb > best.VramGb) best = tier;
        }
        return best;
    }

    /// <summary>
    /// Returns the on-disk path to the tier-specific GGUF for a tiered model.
    /// </summary>
    public string GetModelPath(CaptioningModelType modelType, int vramGb)
    {
        if (!IsTieredDownloadable(modelType))
            return GetModelPath(modelType);

        var tier = PickFittingTier(modelType, vramGb)
            ?? throw new ArgumentOutOfRangeException(nameof(vramGb),
                $"No VRAM tier defined for {modelType} at or below {vramGb} GB.");
        return ResolveFile(tier.ModelFileName);
    }

    /// <summary>
    /// Returns the on-disk path to the tier-specific mmproj for a tiered model.
    /// </summary>
    public string GetClipProjectorPath(CaptioningModelType modelType, int vramGb)
    {
        if (!IsTieredDownloadable(modelType))
            return GetClipProjectorPath(modelType);

        var tier = PickFittingTier(modelType, vramGb)
            ?? throw new ArgumentOutOfRangeException(nameof(vramGb),
                $"No VRAM tier defined for {modelType} at or below {vramGb} GB.");
        return ResolveFile(tier.MmprojFileName);
    }

    /// <summary>
    /// For tiered models, finds the largest tier whose GGUF + mmproj pair is
    /// already present in the search paths. Lets the captioning service load
    /// whatever the user actually downloaded without forcing them to re-pick
    /// the VRAM tier every time.
    /// </summary>
    private VramTier? FindLargestPresentTier(CaptioningModelType modelType)
    {
        VramTier? best = null;
        foreach (var ((t, _), tier) in _vramTiers)
        {
            if (t != modelType) continue;
            var modelPath = ResolveFile(tier.ModelFileName);
            var mmprojPath = ResolveFile(tier.MmprojFileName);
            if (!File.Exists(modelPath) || !File.Exists(mmprojPath)) continue;
            if (best is null || tier.ModelSizeBytes > best.ModelSizeBytes) best = tier;
        }
        return best;
    }

    /// <summary>
    /// Gets the full path to the model file for a given model type. The file is
    /// resolved against the configured search paths so user-supplied GGUFs in a
    /// custom directory are picked up without copying. For tiered models,
    /// returns whichever quantization is already on disk (largest preferred),
    /// or the default 8 GB tier path as the download target if nothing exists.
    /// </summary>
    public string GetModelPath(CaptioningModelType modelType)
    {
        if (IsTieredDownloadable(modelType))
        {
            var present = FindLargestPresentTier(modelType);
            if (present is not null) return ResolveFile(present.ModelFileName);
            var defaultTier = PickFittingTier(modelType, DefaultVramTiers[0])!;
            return ResolveFile(defaultTier.ModelFileName);
        }

        return modelType switch
        {
            CaptioningModelType.LLaVA_v1_6_34B => ResolveFile(LLaVaModelFileName),
            CaptioningModelType.Qwen2_5_VL_7B => ResolveFile(Qwen25VLModelFileName),
            CaptioningModelType.Qwen3_VL_8B => ResolveFile(Qwen3VLModelFileName),
            _ => throw new ArgumentOutOfRangeException(nameof(modelType))
        };
    }

    /// <summary>
    /// Gets the full path to the CLIP/mmproj projector file for a given model type.
    /// </summary>
    public string GetClipProjectorPath(CaptioningModelType modelType)
    {
        if (IsTieredDownloadable(modelType))
        {
            var present = FindLargestPresentTier(modelType);
            if (present is not null) return ResolveFile(present.MmprojFileName);
            var defaultTier = PickFittingTier(modelType, DefaultVramTiers[0])!;
            return ResolveFile(defaultTier.MmprojFileName);
        }

        return modelType switch
        {
            CaptioningModelType.LLaVA_v1_6_34B => ResolveFile(LLaVaClipProjectorFileName),
            CaptioningModelType.Qwen2_5_VL_7B => ResolveFile(Qwen25VLClipProjectorFileName),
            CaptioningModelType.Qwen3_VL_8B => ResolveFile(Qwen3VLClipProjectorFileName),
            _ => throw new ArgumentOutOfRangeException(nameof(modelType))
        };
    }

    /// <summary>
    /// Gets the expected size of the model file in bytes. For tiered models we
    /// report the size of whichever tier is currently on disk (so the corruption
    /// check has a sensible target) or the smallest tier's size as a download
    /// estimate when nothing is present yet.
    /// </summary>
    public long GetExpectedModelSize(CaptioningModelType modelType)
    {
        if (IsTieredDownloadable(modelType))
        {
            var present = FindLargestPresentTier(modelType);
            if (present is not null) return present.ModelSizeBytes;
            var defaultTier = PickFittingTier(modelType, DefaultVramTiers[0])!;
            return defaultTier.ModelSizeBytes;
        }

        return modelType switch
        {
            CaptioningModelType.LLaVA_v1_6_34B => ExpectedLLaVaSizeBytes,
            CaptioningModelType.Qwen2_5_VL_7B => ExpectedQwen25VLSizeBytes,
            CaptioningModelType.Qwen3_VL_8B => ExpectedQwen3VLSizeBytes,
            _ => throw new ArgumentOutOfRangeException(nameof(modelType))
        };
    }

    /// <summary>
    /// Total bytes for a specific tier (model + mmproj). Used by the download
    /// dialog to report a meaningful total before bytes start flowing.
    /// </summary>
    public long GetExpectedTierTotalBytes(CaptioningModelType modelType, int vramGb)
    {
        var tier = PickFittingTier(modelType, vramGb)
            ?? throw new ArgumentOutOfRangeException(nameof(vramGb),
                $"No VRAM tier defined for {modelType} at or below {vramGb} GB.");
        return tier.ModelSizeBytes + tier.MmprojSizeBytes;
    }

    /// <summary>
    /// Total bytes a download fetches (model + mmproj) for a model without VRAM tiers. The
    /// counterpart of <see cref="GetExpectedTierTotalBytes"/>.
    /// </summary>
    public static long GetExpectedTotalBytes(CaptioningModelType modelType) => modelType switch
    {
        CaptioningModelType.LLaVA_v1_6_34B => ExpectedLLaVaSizeBytes + ExpectedLLaVaClipSizeBytes,
        CaptioningModelType.Qwen2_5_VL_7B => ExpectedQwen25VLSizeBytes + ExpectedQwen25VLClipSizeBytes,
        CaptioningModelType.Qwen3_VL_8B => ExpectedQwen3VLSizeBytes + ExpectedQwen3VLClipSizeBytes,
        _ => throw new ArgumentOutOfRangeException(nameof(modelType))
    };

    /// <summary>
    /// Gets the display name for a model type.
    /// </summary>
    public static string GetDisplayName(CaptioningModelType modelType) => modelType switch
    {
        CaptioningModelType.LLaVA_v1_6_34B => "LLaVA v1.6 34B",
        CaptioningModelType.Qwen2_5_VL_7B => "Qwen 2.5 VL 7B",
        CaptioningModelType.Qwen3_VL_8B => "Qwen 3 VL 8B",
        CaptioningModelType.Qwen3_VL_8B_Abliterated_Caption => "Qwen 3 VL 8B — Abliterated Caption-it",
        CaptioningModelType.Qwen3_VL_8B_NSFW_Caption_V4 => "Qwen 3 VL 8B — NSFW Caption V4",
        _ => modelType.ToString()
    };

    /// <summary>
    /// Gets the description for a model type.
    /// </summary>
    public static string GetDescription(CaptioningModelType modelType) => modelType switch
    {
        CaptioningModelType.LLaVA_v1_6_34B => "High quality vision-language model. Excellent for detailed descriptions. Requires ~20GB disk space and significant GPU VRAM.",
        CaptioningModelType.Qwen2_5_VL_7B => "Efficient vision-language model with strong performance. Good balance of quality and resource usage. Requires ~6GB disk space.",
        CaptioningModelType.Qwen3_VL_8B => "Most powerful Qwen VLM. Features 256K context, visual agent capabilities, 3D grounding, and 32-language OCR. Requires ~6GB disk space.",
        CaptioningModelType.Qwen3_VL_8B_Abliterated_Caption => "Uncensored Qwen3-VL 8B fine-tuned for general image captioning (mradermacher/Qwen3-VL-8B-Abliterated-Caption-it-GGUF). Picks a quantization based on your VRAM tier; 8 GB → Q4_K_M up to 24/32 GB → Q8_0.",
        CaptioningModelType.Qwen3_VL_8B_NSFW_Caption_V4 => "Qwen3-VL 8B fine-tuned specifically for NSFW image captioning (mradermacher/Qwen3-VL-8B-NSFW-Caption-V4-GGUF). Same VRAM-tier quantization picks as the Caption-it sibling.",
        _ => "Unknown model."
    };

    /// <summary>
    /// Configured search paths in resolution order. Exposed so the UI can show
    /// the user where files are looked up. Includes static (default + env var)
    /// and live (extra-paths-provider) entries.
    /// </summary>
    public IReadOnlyList<string> SearchPaths => GetCurrentSearchPaths();

    /// <summary>
    /// A potential download target for the user to pick from in the download
    /// options dialog.
    /// </summary>
    /// <param name="Path">
    /// The directory captioning files will actually be written into. For
    /// ComfyUI model roots this is a <c>Captioning</c> subfolder inside the
    /// install's <c>models/</c> directory; for the Core default it's the
    /// canonical Core folder. The caller passes this verbatim to
    /// <see cref="DownloadModelAsync(CaptioningModelType, int, string, IProgress{ModelDownloadProgress}?, CancellationToken)"/>.
    /// </param>
    /// <param name="Label">Multi-line display string for the picker row.</param>
    /// <param name="Space">
    /// Free disk space on the destination's volume, as a verdict. This used to be a bare
    /// <c>long</c> where 0 meant "unknown" — which the picker rendered as "free space unknown"
    /// and treated as confirmable, so an unreachable destination looked exactly like a network
    /// share and the user could start a multi-gigabyte pull into a drive that was gone (#581).
    /// </param>
    /// <param name="IsDefault">True for the Core default folder.</param>
    public sealed record DownloadDestination(string Path, string Label, FreeSpaceResult Space, bool IsDefault);

    /// <summary>
    /// Subfolder appended under each ComfyUI <c>models</c> root so captioning
    /// GGUFs don't pollute the top level of the user's model tree. The path
    /// resolver scans recursively, so files placed here remain discoverable.
    /// </summary>
    private const string CaptioningSubfolderName = "Captioning";

    /// <summary>
    /// Enumerates writable directories the user can choose as a download target.
    /// Only the Core default and each install's <c>models</c>/<c>Models</c>
    /// root are offered — never their per-model-type subfolders — so the user
    /// isn't forced to pick between a dozen near-identical paths like
    /// <c>D:\Matrix\Models\StableDiffusion</c>, <c>...\TextEncoders</c>,
    /// <c>...\Lora</c> etc. For ComfyUI roots the actual write target is
    /// the <c>Captioning</c> subfolder of that root.
    /// </summary>
    public IReadOnlyList<DownloadDestination> GetDownloadDestinations()
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var results = new List<DownloadDestination>();

        // Default Core folder — always first, always offered even if empty.
        results.Add(new DownloadDestination(
            _modelsBasePath,
            $"{LegacyEngineCore.Name} (default)\n{_modelsBasePath}",
            _freeSpaceProbe(_modelsBasePath),
            IsDefault: true));
        seen.Add(_modelsBasePath);

        // Walk the live search paths and keep only the canonical "models"
        // root for each install. Subfolders inside a models root (the
        // per-model-type entries declared in extra_model_paths.yaml) are
        // skipped because writing inside them is the wrong contract — those
        // folders are reserved for ComfyUI's own model-type categories.
        foreach (var rawPath in GetCurrentSearchPaths())
        {
            if (string.IsNullOrWhiteSpace(rawPath)) continue;
            if (!Directory.Exists(rawPath)) continue;

            // Trim trailing separators so basename comparison is stable.
            var path = rawPath.TrimEnd(System.IO.Path.DirectorySeparatorChar, System.IO.Path.AltDirectorySeparatorChar);
            var basename = System.IO.Path.GetFileName(path);

            if (!basename.Equals("models", StringComparison.OrdinalIgnoreCase))
            {
                // Skip per-type subdirs (text_encoders, clip_vision, loras, …).
                // The /models root will already be present in the same list.
                continue;
            }

            if (!seen.Add(path)) continue;

            var writeTarget = System.IO.Path.Combine(path, CaptioningSubfolderName);
            results.Add(new DownloadDestination(
                writeTarget,
                $"{path}\n→ {CaptioningSubfolderName} subfolder will be created",
                _freeSpaceProbe(path),
                IsDefault: false));
        }

        return results;
    }

    /// <summary>
    /// Gets the current status of a model.
    /// </summary>
    public CaptioningModelStatus GetModelStatus(CaptioningModelType modelType)
    {
        lock (_downloadLock)
        {
            if (_downloadingModels.TryGetValue(modelType, out var isDownloading) && isDownloading)
                return CaptioningModelStatus.Downloading;
        }

        var modelPath = GetModelPath(modelType);
        var clipPath = GetClipProjectorPath(modelType);

        if (!File.Exists(modelPath) || !File.Exists(clipPath))
            return CaptioningModelStatus.NotDownloaded;

        var modelLength = _fileSizeProbe(modelPath);
        var expectedSize = GetExpectedModelSize(modelType);

        // Basic size check - model should be at least 80% of expected size
        if (modelLength < expectedSize * 0.8)
            return CaptioningModelStatus.Corrupted;

        return CaptioningModelStatus.Ready;
    }

    /// <summary>
    /// Gets information about a model.
    /// </summary>
    public CaptioningModelInfo GetModelInfo(CaptioningModelType modelType)
    {
        var modelPath = GetModelPath(modelType);
        var status = GetModelStatus(modelType);
        var fileSize = File.Exists(modelPath) ? _fileSizeProbe(modelPath) : 0;
        var expectedSize = GetExpectedModelSize(modelType);

        return new CaptioningModelInfo(
            modelType,
            status,
            modelPath,
            fileSize,
            expectedSize,
            GetDisplayName(modelType),
            GetDescription(modelType));
    }

    /// <summary>
    /// Downloads a non-tiered captioning model and its mmproj into the default
    /// Core models folder.
    /// </summary>
    public Task<bool> DownloadModelAsync(
        CaptioningModelType modelType,
        IProgress<ModelDownloadProgress>? progress = null,
        CancellationToken cancellationToken = default)
        => DownloadModelAsync(modelType, _modelsBasePath, progress, cancellationToken);

    /// <summary>
    /// Downloads a non-tiered captioning model and its mmproj into a
    /// user-picked destination directory (e.g. a ComfyUI install's
    /// <c>Captioning</c> subfolder). Mirrors the behaviour of the
    /// VRAM-tiered overload so the dialog flow can treat both kinds of
    /// model uniformly.
    /// </summary>
    public async Task<bool> DownloadModelAsync(
        CaptioningModelType modelType,
        string destinationDirectory,
        IProgress<ModelDownloadProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationDirectory);

        // Tiered models need a VRAM budget to pick a quant; the no-tier
        // overload can't service them. Direct the caller to the (type,
        // vramGb, …) overload instead of guessing.
        if (IsTieredDownloadable(modelType))
        {
            progress?.Report(new ModelDownloadProgress(0, 0,
                $"{GetDisplayName(modelType)} requires a VRAM tier — call DownloadModelAsync(type, vramGb, …)."));
            Log.Warning("Non-tiered DownloadModelAsync called for tiered model {ModelType}; caller must pass vramGb.", modelType);
            return false;
        }

        Directory.CreateDirectory(destinationDirectory);
        SweepOrphanedPartials(destinationDirectory);

        var (modelFileName, modelUrl, modelSize) = modelType switch
        {
            CaptioningModelType.LLaVA_v1_6_34B => (LLaVaModelFileName, LLaVaModelUrl, ExpectedLLaVaSizeBytes),
            CaptioningModelType.Qwen2_5_VL_7B => (Qwen25VLModelFileName, Qwen25VLModelUrl, ExpectedQwen25VLSizeBytes),
            CaptioningModelType.Qwen3_VL_8B => (Qwen3VLModelFileName, Qwen3VLModelUrl, ExpectedQwen3VLSizeBytes),
            _ => throw new ArgumentOutOfRangeException(nameof(modelType))
        };

        var (clipFileName, clipUrl, clipSize) = modelType switch
        {
            CaptioningModelType.LLaVA_v1_6_34B => (LLaVaClipProjectorFileName, LLaVaClipProjectorUrl, ExpectedLLaVaClipSizeBytes),
            CaptioningModelType.Qwen2_5_VL_7B => (Qwen25VLClipProjectorFileName, Qwen25VLClipProjectorUrl, ExpectedQwen25VLClipSizeBytes),
            CaptioningModelType.Qwen3_VL_8B => (Qwen3VLClipProjectorFileName, Qwen3VLClipProjectorUrl, ExpectedQwen3VLClipSizeBytes),
            _ => throw new ArgumentOutOfRangeException(nameof(modelType))
        };

        // Resolve to "exists somewhere in search paths" first — if the user
        // already has the file in their tree we don't redownload. New files
        // land in the picked destination.
        var modelExistingPath = ResolveFile(modelFileName);
        var modelDestPath = File.Exists(modelExistingPath)
            ? modelExistingPath
            : Path.Combine(destinationDirectory, modelFileName);

        var clipExistingPath = ResolveFile(clipFileName);
        var clipDestPath = File.Exists(clipExistingPath)
            ? clipExistingPath
            : Path.Combine(destinationDirectory, clipFileName);

        var alreadyPresent =
            File.Exists(modelDestPath) && _fileSizeProbe(modelDestPath) >= modelSize * 0.8 &&
            File.Exists(clipDestPath) && _fileSizeProbe(clipDestPath) >= clipSize * 0.8;

        if (alreadyPresent)
        {
            progress?.Report(new ModelDownloadProgress(
                modelSize + clipSize, modelSize + clipSize,
                $"{GetDisplayName(modelType)} already downloaded"));
            return true;
        }

        lock (_downloadLock)
        {
            if (_downloadingModels.TryGetValue(modelType, out var isDownloading) && isDownloading)
            {
                Log.Warning("{ModelType} model download already in progress", modelType);
                return false;
            }
            _downloadingModels[modelType] = true;
        }

        try
        {
            var totalSize = modelSize + clipSize;
            var displayName = GetDisplayName(modelType);

            // CLIP/mmproj first — smaller, fails fast on connectivity issues.
            if (!File.Exists(clipDestPath) || _fileSizeProbe(clipDestPath) < clipSize * 0.8)
            {
                progress?.Report(new ModelDownloadProgress(0, totalSize, $"Downloading {displayName} CLIP projector..."));
                var clipSuccess = await DownloadFileInternalAsync(
                    clipUrl, clipDestPath, clipSize, $"{displayName} CLIP",
                    new Progress<ModelDownloadProgress>(p =>
                        progress?.Report(new ModelDownloadProgress(p.BytesDownloaded, totalSize, p.Status))),
                    cancellationToken);

                if (!clipSuccess)
                    return false;
            }

            if (!File.Exists(modelDestPath) || _fileSizeProbe(modelDestPath) < modelSize * 0.8)
            {
                progress?.Report(new ModelDownloadProgress(clipSize, totalSize, $"Downloading {displayName} model..."));
                var modelSuccess = await DownloadFileInternalAsync(
                    modelUrl, modelDestPath, modelSize, displayName,
                    new Progress<ModelDownloadProgress>(p =>
                        progress?.Report(new ModelDownloadProgress(clipSize + p.BytesDownloaded, totalSize, p.Status))),
                    cancellationToken);

                if (!modelSuccess)
                    return false;
            }

            progress?.Report(new ModelDownloadProgress(totalSize, totalSize, "Download complete"));
            return true;
        }
        finally
        {
            lock (_downloadLock)
            {
                _downloadingModels[modelType] = false;
            }
            // Files on disk may have changed; bust the resolution cache so
            // the next status check reflects the new state instead of the
            // 10s-old snapshot.
            InvalidateResolveCache();
        }
    }

    /// <summary>
    /// Downloads a VRAM-tiered captioning model and its matching mmproj to
    /// the default Core models folder. The tier table picks the quantization;
    /// if <paramref name="vramGb"/> exceeds any defined tier we fall back to
    /// the largest one defined (same policy as the ComfyUI
    /// <c>VramProfileHelper.SelectBestMatchingLinks</c>).
    /// </summary>
    public Task<bool> DownloadModelAsync(
        CaptioningModelType modelType,
        int vramGb,
        IProgress<ModelDownloadProgress>? progress = null,
        CancellationToken cancellationToken = default)
        => DownloadModelAsync(modelType, vramGb, _modelsBasePath, progress, cancellationToken);

    /// <summary>
    /// Downloads a VRAM-tiered captioning model into a specific destination
    /// directory. Use this overload to honour a user-picked target (e.g. a
    /// ComfyUI install's models folder or a path declared in extra_model_paths.yaml).
    /// The directory is created if missing; the resulting files are written
    /// directly there, not in the default Core folder.
    /// </summary>
    public async Task<bool> DownloadModelAsync(
        CaptioningModelType modelType,
        int vramGb,
        string destinationDirectory,
        IProgress<ModelDownloadProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (!IsTieredDownloadable(modelType))
        {
            // Forward to the non-tiered path for legacy models so callers can
            // safely use this overload unconditionally — including the
            // user-picked destination.
            return await DownloadModelAsync(modelType, destinationDirectory, progress, cancellationToken);
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(destinationDirectory);
        Directory.CreateDirectory(destinationDirectory);
        SweepOrphanedPartials(destinationDirectory);

        var tier = PickFittingTier(modelType, vramGb)
            ?? throw new ArgumentOutOfRangeException(nameof(vramGb),
                $"No VRAM tier defined for {modelType} at or below {vramGb} GB.");

        var totalSize = tier.ModelSizeBytes + tier.MmprojSizeBytes;
        var displayName = GetDisplayName(modelType);

        var modelDestPath = Path.Combine(destinationDirectory, tier.ModelFileName);
        var mmprojDestPath = Path.Combine(destinationDirectory, tier.MmprojFileName);

        // Resolve current presence via search paths (the user may already have
        // the files under a configured extra path). Only download what's
        // actually missing.
        var modelOnDisk = ResolveFile(tier.ModelFileName);
        var mmprojOnDisk = ResolveFile(tier.MmprojFileName);
        var modelPresent = File.Exists(modelOnDisk) && _fileSizeProbe(modelOnDisk) >= tier.ModelSizeBytes * 0.8;
        var mmprojPresent = File.Exists(mmprojOnDisk) && _fileSizeProbe(mmprojOnDisk) >= tier.MmprojSizeBytes * 0.8;

        if (modelPresent && mmprojPresent)
        {
            progress?.Report(new ModelDownloadProgress(totalSize, totalSize,
                $"{displayName} ({tier.VramGb} GB tier) already downloaded"));
            return true;
        }

        lock (_downloadLock)
        {
            if (_downloadingModels.TryGetValue(modelType, out var isDownloading) && isDownloading)
            {
                Log.Warning("{ModelType} download already in progress", modelType);
                return false;
            }
            _downloadingModels[modelType] = true;
        }

        try
        {
            // mmproj first (smaller — quicker feedback that the connection works).
            if (!mmprojPresent)
            {
                progress?.Report(new ModelDownloadProgress(0, totalSize,
                    $"Downloading {displayName} mmproj ({tier.VramGb} GB tier)..."));
                var mmprojSuccess = await DownloadFileInternalAsync(
                    tier.MmprojUrl, mmprojDestPath, tier.MmprojSizeBytes, $"{displayName} mmproj",
                    new Progress<ModelDownloadProgress>(p =>
                        progress?.Report(new ModelDownloadProgress(p.BytesDownloaded, totalSize, p.Status))),
                    cancellationToken);
                if (!mmprojSuccess) return false;
            }

            if (!modelPresent)
            {
                progress?.Report(new ModelDownloadProgress(tier.MmprojSizeBytes, totalSize,
                    $"Downloading {displayName} model ({tier.VramGb} GB tier)..."));
                var modelSuccess = await DownloadFileInternalAsync(
                    tier.ModelUrl, modelDestPath, tier.ModelSizeBytes, $"{displayName} model",
                    new Progress<ModelDownloadProgress>(p =>
                        progress?.Report(new ModelDownloadProgress(tier.MmprojSizeBytes + p.BytesDownloaded, totalSize, p.Status))),
                    cancellationToken);
                if (!modelSuccess) return false;
            }

            progress?.Report(new ModelDownloadProgress(totalSize, totalSize,
                $"{displayName} ({tier.VramGb} GB tier) download complete"));
            return true;
        }
        finally
        {
            lock (_downloadLock)
            {
                _downloadingModels[modelType] = false;
            }
            // Files on disk may have changed; bust the resolution cache so
            // the next status check reflects the new state instead of the
            // 10s-old snapshot.
            InvalidateResolveCache();
        }
    }

    /// <summary>
    /// Internal method to download a file with progress reporting.
    /// </summary>
    private async Task<bool> DownloadFileInternalAsync(
        string url,
        string destinationPath,
        long expectedSize,
        string modelName,
        IProgress<ModelDownloadProgress>? progress,
        CancellationToken cancellationToken)
    {
        try
        {
            progress?.Report(new ModelDownloadProgress(0, expectedSize, "Starting download..."));

            // Free-space preflight: refuse to start a multi-GB pull the volume
            // can't hold instead of grinding it to zero and failing mid-stream.
            // An unknowable reading proceeds; an unreachable destination does not —
            // this used to fail open on both (issue #581).
            var space = _freeSpaceProbe(destinationPath);
            if (space.Kind == FreeSpaceKind.Unreachable)
            {
                var message = $"Cannot reach the destination for {modelName}. " +
                    "The drive or folder is not available — pick another destination.";
                Log.Error("Download blocked — {Message} (target: {Path})", message, destinationPath);
                progress?.Report(new ModelDownloadProgress(0, expectedSize, message));
                return false;
            }

            if (!HasRoomFor(space, expectedSize))
            {
                var message =
                    $"Not enough free disk space for {modelName}: needs ~{(expectedSize + FreeSpaceMarginBytes) / (1024 * 1024):N0} MB, " +
                    $"volume has {space.FreeBytes / (1024 * 1024):N0} MB free. Free up space or pick another destination.";
                Log.Error("Download blocked — {Message} (target: {Path})", message, destinationPath);
                progress?.Report(new ModelDownloadProgress(0, expectedSize, message));
                return false;
            }

            var tempPath = destinationPath + ".download";

            using var response = await _httpClient.GetAsync(
                url,
                HttpCompletionOption.ResponseHeadersRead,
                cancellationToken);

            response.EnsureSuccessStatusCode();

            var totalBytes = response.Content.Headers.ContentLength ?? expectedSize;

            await using var contentStream = await response.Content.ReadAsStreamAsync(cancellationToken);
            await using var fileStream = new FileStream(
                tempPath,
                FileMode.Create,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 81920,
                useAsync: true);

            var buffer = new byte[81920];
            long bytesRead = 0;
            int read;
            var lastProgressUpdate = DateTime.UtcNow;

            while ((read = await contentStream.ReadAsync(buffer, cancellationToken)) > 0)
            {
                await fileStream.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                bytesRead += read;

                // Throttle progress updates
                if ((DateTime.UtcNow - lastProgressUpdate).TotalMilliseconds > 250)
                {
                    progress?.Report(new ModelDownloadProgress(
                        bytesRead,
                        totalBytes,
                        $"Downloading {modelName}... {bytesRead / 1024 / 1024}MB / {totalBytes / 1024 / 1024}MB"));
                    lastProgressUpdate = DateTime.UtcNow;
                }
            }

            await fileStream.FlushAsync(cancellationToken);
            fileStream.Close();

            // Rename temp file to final name
            if (File.Exists(destinationPath))
                File.Delete(destinationPath);

            File.Move(tempPath, destinationPath);

            progress?.Report(new ModelDownloadProgress(bytesRead, totalBytes, "Download complete"));

            Log.Information("{ModelName} downloaded successfully: {Path}", modelName, destinationPath);
            return true;
        }
        catch (OperationCanceledException)
        {
            progress?.Report(new ModelDownloadProgress(0, expectedSize, "Download cancelled"));
            CleanupPartialDownload(destinationPath);
            throw;
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Failed to download {ModelName}", modelName);
            progress?.Report(new ModelDownloadProgress(0, expectedSize, $"Download failed: {ex.Message}"));
            CleanupPartialDownload(destinationPath);
            return false;
        }
    }

    private static void CleanupPartialDownload(string filePath)
    {
        var tempPath = filePath + ".download";
        try
        {
            if (File.Exists(tempPath))
                File.Delete(tempPath);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Failed to cleanup partial download: {Path}", tempPath);
        }
    }

    /// <summary>
    /// Deletes a model and its CLIP projector files.
    /// </summary>
    public void DeleteModel(CaptioningModelType modelType)
    {
        try
        {
            var modelPath = GetModelPath(modelType);
            var clipPath = GetClipProjectorPath(modelType);

            if (File.Exists(modelPath))
            {
                File.Delete(modelPath);
                Log.Information("{ModelType} model deleted: {Path}", modelType, modelPath);
            }

            if (File.Exists(clipPath))
            {
                File.Delete(clipPath);
                Log.Information("{ModelType} CLIP projector deleted: {Path}", modelType, clipPath);
            }
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Failed to delete {ModelType} model files", modelType);
            throw;
        }
    }
}
