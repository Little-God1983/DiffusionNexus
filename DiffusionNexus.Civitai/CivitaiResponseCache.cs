using System.Collections.Concurrent;

namespace DiffusionNexus.Civitai;

/// <summary>
/// Lets a caller drop what the gateway remembers about a model or version, for the paths where
/// the user has explicitly asked for fresh data.
/// </summary>
public interface ICivitaiApiCache
{
    /// <summary>Forgets the model page for <paramref name="modelId"/> (a Civitai model id).</summary>
    void InvalidateModel(int modelId);

    /// <summary>Forgets the version record for <paramref name="modelVersionId"/> (a Civitai version id).</summary>
    void InvalidateVersion(int modelVersionId);

    /// <summary>Forgets the by-hash lookup for <paramref name="hash"/> (a file's SHA256).</summary>
    void InvalidateHash(string hash);

    /// <summary>Forgets everything.</summary>
    void Clear();
}

/// <summary>
/// A small bounded store of Civitai responses, with single-flight so N concurrent callers asking
/// for the same model page make one request rather than N.
/// </summary>
/// <remarks>
/// In-memory and process-lifetime on purpose. A disk cache would have to answer questions about
/// staleness that <c>ModelSyncState</c> already answers for the long term; what is missing is
/// only the short window in which several surfaces ask for the same page within seconds — a
/// download's persist and its completion sync, or the tags and images steps of one sync run both
/// asking about the same model page. (The detail panel's own re-open used to be an example here
/// too, but it now invalidates the model it is about to show on every open — see
/// <c>ModelDetailViewModel.FetchCivitaiDataAsync</c> — so a re-open is deliberately never a cache
/// hit any more.)
/// </remarks>
public sealed class CivitaiResponseCache : ICivitaiApiCache
{
    /// <summary>
    /// <paramref name="Generation"/> and <paramref name="KeyVersion"/> are the generation/key-version
    /// a fetch had captured when it STARTED — not necessarily what is current now. Stamping them
    /// onto the entry (rather than trusting the pre-write check in <see cref="RunAsync{T}"/> alone)
    /// is what closes the race that check cannot: <see cref="TryGet"/> re-validates both against
    /// what is current at READ time, so a write that lands after an <c>Invalidate*</c>/<see cref="Clear"/>
    /// slipped in between that check and this write is harmless — stale on arrival — rather than
    /// merely rare.
    /// </summary>
    private sealed record Entry(object? Value, long ExpiresAt, long InsertedSequence, long Generation, long KeyVersion);

    private readonly int _capacity;
    private readonly Func<long> _clock;
    private readonly ConcurrentDictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Lazy<Task<object?>>> _inFlight = new(StringComparer.Ordinal);
    private long _sequence;

    /// <summary>
    /// Per-key counterpart to <see cref="_generation"/>. <see cref="InvalidateModel"/>,
    /// <see cref="InvalidateVersion"/> and <see cref="InvalidateHash"/> bump a key's entry here
    /// instead of touching <see cref="_inFlight"/> — removing that dictionary entry out from under
    /// a fetch that is still running is what let a caller's own cancellation start a duplicate
    /// request before (see <see cref="RunAsync{T}"/>'s remark), and per-key invalidation must not
    /// reintroduce that. A fetch captures its key's version when it starts, the same way it
    /// captures <see cref="_generation"/>, and re-checks both before writing — so a fetch already
    /// in flight when its key is invalidated still runs to completion and still answers whoever is
    /// waiting on it. That pre-write re-check is a narrowing, not a guarantee (it can itself race
    /// an invalidation landing in the gap between the check and the write) — the actual guarantee
    /// is that the entry, if written at all, carries the version captured at fetch start, and
    /// <see cref="TryGet"/> rejects it as stale the moment that no longer matches this dictionary's
    /// current value for the key, so a late write is never SERVED even on the rare run where it
    /// does land in <see cref="_entries"/>. Missing keys default to version 0, so a key that has
    /// never been invalidated needs no entry here at all.
    /// </summary>
    private readonly ConcurrentDictionary<string, long> _keyVersions = new(StringComparer.Ordinal);

    /// <summary>
    /// Bumped by <see cref="Clear"/>. A fetch captures the generation in effect when it starts and
    /// re-checks it before writing its answer back — a fetch that began in an older generation must
    /// not resurrect an entry the newer generation's <see cref="Clear"/> just erased.
    /// </summary>
    private long _generation;

    private readonly object _apiKeyLock = new();
    private string? _lastApiKey;
    private bool _apiKeySeen;

    /// <summary>
    /// Test seam: invoked in <see cref="RunAsync{T}"/> right after the pre-write generation/
    /// key-version check passes, before the write itself — lets a test deterministically land an
    /// invalidation in that otherwise-thread-timing-dependent gap. See the finding-B regression
    /// test in <c>CivitaiResponseCacheTests</c>.
    /// </summary>
    internal Action<string>? BeforeCacheWrite;

    /// <summary>
    /// Test seam: invoked in <see cref="GetOrAddAsync{T}"/> right after the caller's own cache
    /// lookup missed, before it looks for a fetch in flight — lets a test finish another caller's
    /// whole fetch in that gap (#686). Never set outside tests.
    /// </summary>
    internal Action<string>? AfterCacheMiss;

    /// <param name="capacity">Maximum entries before the oldest-inserted are evicted.</param>
    /// <param name="clock">Monotonic millisecond clock. Test seam.</param>
    public CivitaiResponseCache(int capacity = 1000, Func<long>? clock = null)
    {
        if (capacity <= 0) throw new ArgumentOutOfRangeException(nameof(capacity));
        _capacity = capacity;
        _clock = clock ?? (() => Environment.TickCount64);
    }

    public static string ModelKey(int modelId) => $"model:{modelId}";
    public static string VersionKey(int modelVersionId) => $"version:{modelVersionId}";
    public static string HashKey(string hash) => $"hash:{hash.ToUpperInvariant()}";
    public static string SearchKey(string queryString) => $"search:{queryString}";

    /// <summary>
    /// Records the API key a caller is about to use. Lives here — not on whichever caller happens
    /// to invoke it — because the cache is the shared object multiple lanes read from; tracking
    /// the last-seen key anywhere else lets one lane clear on a change the other lane has already
    /// accounted for, or miss a change the other lane made. Cache keys deliberately omit the API
    /// key — an authenticated and an anonymous request for the same public model return the same
    /// page, and keying by secret would halve the hit rate for nothing — so what must not happen
    /// is an anonymous answer being served to a caller that has since supplied a key (gated models
    /// answer differently). A change of key therefore empties the store.
    /// </summary>
    /// <remarks>
    /// The key is normalised before comparing or storing: <see cref="CivitaiClient"/> treats
    /// <c>null</c>, <c>""</c> and whitespace-only as identically unauthenticated (it only attaches
    /// an Authorization header when the key is non-whitespace), and these values genuinely
    /// alternate call to call — they come from settings, where a not-yet-typed key is <c>""</c> in
    /// one code path and <c>null</c> in another. Comparing them as literally different strings
    /// would make every such alternation look like a real key change: each call would
    /// <see cref="Clear"/> the shared cache, and because <see cref="Clear"/> also bumps the
    /// generation, the concurrent in-flight write from the previous call would be suppressed too
    /// — the cache could end up never actually populating.
    /// </remarks>
    public void NoteApiKey(string? apiKey)
    {
        var normalized = NormalizeApiKey(apiKey);
        lock (_apiKeyLock)
        {
            if (_apiKeySeen && string.Equals(_lastApiKey, normalized, StringComparison.Ordinal)) return;
            if (_apiKeySeen) Clear();
            _lastApiKey = normalized;
            _apiKeySeen = true;
        }
    }

    /// <summary>Collapses every unauthenticated spelling (<c>null</c>, <c>""</c>, whitespace) to one canonical value.</summary>
    private static string? NormalizeApiKey(string? apiKey) => string.IsNullOrWhiteSpace(apiKey) ? null : apiKey;

    /// <summary>
    /// Returns the cached value for <paramref name="key"/>, or awaits <paramref name="factory"/>
    /// once and caches its result. A <c>null</c> result IS cached — a 404 is an answer. An
    /// exception is not: a transient failure must not become a fifteen-minute one.
    /// </summary>
    /// <remarks>
    /// <paramref name="ct"/> governs only THIS caller's wait on the shared result. A caller that
    /// joins an in-flight fetch (rather than starting it) does not inherit the leader's token or
    /// its cancellation — <see cref="Task.WaitAsync(CancellationToken)"/> lets a joiner abandon its
    /// own wait without tearing down the fetch other callers, including the leader, are still
    /// waiting on. Removing the <c>_inFlight</c> entry is likewise owned by the fetch itself (see
    /// <see cref="RunAsync{T}"/>'s <c>finally</c>), not by this method — a caller cancelling its own
    /// <c>WaitAsync(ct)</c> must not evict an entry a still-running fetch, and every other caller
    /// waiting on it, still depends on. <see cref="InvalidateModel"/>, <see cref="InvalidateVersion"/>
    /// and <see cref="InvalidateHash"/> honour the same rule — see <see cref="_keyVersions"/> — so a
    /// per-key invalidation racing an in-flight fetch for that key never evicts it either; it only
    /// keeps that fetch's eventual answer from being SERVED — see <see cref="Entry"/> and
    /// <see cref="TryGet"/> for how a late write is made harmless rather than merely rare.
    /// </remarks>
    public async Task<T?> GetOrAddAsync<T>(string key, TimeSpan ttl, Func<Task<T?>> factory, CancellationToken ct = default)
        where T : class
    {
        if (TryGet(key, out var cached)) return (T?)cached;

        AfterCacheMiss?.Invoke(key);

        var generation = Interlocked.Read(ref _generation);
        var keyVersion = CurrentKeyVersion(key);

        // ConcurrentDictionary.GetOrAdd can invoke its value factory on more than one racing
        // thread even though only one result is ever stored — so the value factory here must not
        // do any work itself beyond constructing the Lazy. The Lazy captures a reference to
        // ITSELF (the `self` local, assigned before the factory can possibly be invoked, since
        // Lazy is — by definition — not evaluated until something later reads .Value) so that
        // RunAsync can remove its own _inFlight entry without racing whichever caller happens to
        // trigger the fetch first. Whichever Lazy instance GetOrAdd ends up publishing is decided
        // atomically; only that one is ever forced (via .Value, below), so factory() runs exactly
        // once even under a genuine race, and every caller — winner and losers alike — awaits the
        // same task.
        var lazy = _inFlight.GetOrAdd(key, ignoredKey =>
        {
            Lazy<Task<object?>>? self = null;
            self = new Lazy<Task<object?>>(() =>
            {
                var task = RunAsync(key, ttl, factory, generation, keyVersion, self!);

                // The fetch can outlive every caller (each caller only owns its own WaitAsync(ct)
                // wait, per the remark above) and can still fault after the last one has abandoned
                // it — a rate limit, a DNS blip, a bad JSON shape. Touch .Exception so a fault
                // nobody is left to await does not surface as an UNOBSERVED TASK EXCEPTION at GC
                // time (App.axaml.cs logs those as errors); it should stay a quiet, uncached miss.
                // TaskScheduler.Default, explicitly: ExecuteSynchronously means this almost always
                // runs inline off SetException/SetResult regardless, but leaving the scheduler
                // implicit would capture whatever TaskScheduler.Current happens to be at the moment
                // this Lazy is first forced — a detail this continuation has no business depending on.
                task.ContinueWith(observeTask => { _ = observeTask.Exception; }, CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);

                return task;
            }, LazyThreadSafetyMode.ExecutionAndPublication);
            return self;
        });

        return (T?)await lazy.Value.WaitAsync(ct).ConfigureAwait(false);
    }

    private async Task<object?> RunAsync<T>(string key, TimeSpan ttl, Func<Task<T?>> factory, long generation,
        long keyVersion, Lazy<Task<object?>> self)
        where T : class
    {
        try
        {
            // The caller that started this fetch missed the cache before it looked in _inFlight.
            // In between, another fetch for this key can have finished: it writes its entry
            // BEFORE it leaves _inFlight (see the finally below), so looking once more here finds
            // that answer instead of asking Civitai a second time (#686). TryGet still rejects an
            // entry that has expired or been invalidated since.
            if (TryGet(key, out var cached)) return cached;

            var value = await factory().ConfigureAwait(false);

            // A Clear() while this fetch was in flight (an API key change, an explicit reset) means
            // the world moved on before this answer arrived. Writing it now would put a stale value
            // back into a store that was just emptied specifically to get rid of stale values. A
            // per-key InvalidateModel/InvalidateVersion/InvalidateHash for THIS key while the fetch
            // was in flight is the same situation at a narrower scope — the key version check below
            // catches that even when the global generation never moved.
            //
            // This check is a cheap narrowing, not the actual guarantee: it can itself race an
            // Invalidate*/Clear that lands between the read above and the write below (both run on
            // this thread with no await between them, but another thread can still bump _generation
            // or _keyVersions in that window). The entry is stamped with the GENERATION and
            // KEYVERSION THIS FETCH CAPTURED AT START regardless, and TryGet re-validates both
            // against what is current at read time — so a write that slips through this narrow
            // window is stale on arrival and gets dropped there instead of sticking for the full TTL.
            if (Interlocked.Read(ref _generation) == generation && CurrentKeyVersion(key) == keyVersion)
            {
                // Test seam only: lets a test land an Invalidate*/Clear exactly here — after the
                // check above has already passed, before the write below — to prove that window is
                // now harmless rather than merely narrow. Never set outside tests.
                BeforeCacheWrite?.Invoke(key);

                var now = _clock();
                var sequence = Interlocked.Increment(ref _sequence);
                _entries[key] = new Entry(value, now + (long)ttl.TotalMilliseconds, sequence, generation, keyVersion);
                Trim();
            }

            return value;
        }
        finally
        {
            // Owned by the fetch, not by any individual awaiter (see the remark on
            // GetOrAddAsync). The KeyValuePair overload only removes THIS fetch's own entry, so a
            // newer fetch for the same key that has since replaced it (e.g. after a Clear(),
            // whose blanket _inFlight.Clear() may already have dropped this one) is left alone.
            _inFlight.TryRemove(new KeyValuePair<string, Lazy<Task<object?>>>(key, self));
        }
    }

    private long CurrentKeyVersion(string key) => _keyVersions.TryGetValue(key, out var version) ? version : 0;

    /// <summary>
    /// Forgets <paramref name="key"/>'s cached entry and bumps its version so a fetch already in
    /// flight for it — one that started before this call — cannot write its answer back once it
    /// completes. Deliberately does NOT touch <c>_inFlight</c>: a still-running fetch for this key
    /// keeps every caller already waiting on it (including whichever caller triggered THIS
    /// invalidation, if it goes on to call <see cref="GetOrAddAsync{T}"/> and joins that same
    /// fetch), and any caller arriving after that fetch's own <c>finally</c> removes it gets a
    /// genuine cache miss — a fresh fetch, captured under the bumped version.
    /// </summary>
    private void Invalidate(string key)
    {
        _entries.TryRemove(key, out _);
        _keyVersions.AddOrUpdate(key, 1, static (_, current) => current + 1);
    }

    /// <summary>
    /// A hit requires the entry to be unexpired AND stamped with the generation/key-version that
    /// are current right now — not just what they were when the fetch that produced it started
    /// (see <see cref="Entry"/>). That second check is what actually closes the
    /// check-then-write race in <see cref="RunAsync{T}"/>: an entry that slipped through that
    /// race's narrow window carries an older stamp than what is current, so it is treated as a
    /// miss and removed here, exactly like an expired one.
    /// </summary>
    private bool TryGet(string key, out object? value)
    {
        value = null;
        if (!_entries.TryGetValue(key, out var entry)) return false;
        if (_clock() >= entry.ExpiresAt ||
            entry.Generation != Interlocked.Read(ref _generation) ||
            entry.KeyVersion != CurrentKeyVersion(key))
        {
            _entries.TryRemove(key, out _);
            return false;
        }

        value = entry.Value;
        return true;
    }

    /// <summary>
    /// Oldest-inserted eviction rather than least-recently-used: entries expire on their own
    /// within minutes, so recency buys nothing an LRU's extra bookkeeping would pay for.
    /// Ordered by a monotonic insertion sequence number owned by the cache, not by the clock —
    /// the clock is a test seam that can stand still across many inserts, which would otherwise
    /// leave ties broken by non-deterministic ConcurrentDictionary enumeration order.
    /// </summary>
    private void Trim()
    {
        if (_entries.Count <= _capacity) return;

        foreach (var key in _entries
                     .OrderBy(kv => kv.Value.InsertedSequence)
                     .Take(_entries.Count - _capacity)
                     .Select(kv => kv.Key)
                     .ToList())
        {
            _entries.TryRemove(key, out _);
        }
    }

    /// <inheritdoc />
    public void InvalidateModel(int modelId) => Invalidate(ModelKey(modelId));

    /// <inheritdoc />
    public void InvalidateVersion(int modelVersionId) => Invalidate(VersionKey(modelVersionId));

    /// <inheritdoc />
    public void InvalidateHash(string hash) => Invalidate(HashKey(hash));

    /// <inheritdoc />
    /// <remarks>
    /// Bumps the generation before clearing so any fetch already in flight — whose result has not
    /// been written yet — is stamped as stale and will not repopulate the store it started
    /// against. In-flight entries are dropped too: a caller that arrives after this Clear() must
    /// start its own fetch (able to see whatever changed, e.g. a new API key) rather than join a
    /// fetch that began before the change and carries the old answer. <c>_keyVersions</c> is
    /// cleared for hygiene, not correctness — the generation bump alone already invalidates every
    /// key — so it does not grow unbounded across a long session's worth of individual
    /// invalidations.
    /// </remarks>
    public void Clear()
    {
        Interlocked.Increment(ref _generation);
        _entries.Clear();
        _inFlight.Clear();
        _keyVersions.Clear();
    }
}
