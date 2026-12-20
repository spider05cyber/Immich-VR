using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;

/// <summary>
/// App-wide LRU thumbnail cache.
///
/// It limits both network concurrency and retained decoded textures, so a
/// large Immich library does not create one Texture2D per photo. GalleryCell
/// passes a cancellation token whenever it binds an asset; if that cell is
/// recycled during a fast scroll, its pending request is stopped safely.
///
/// Requests and decodes both go through plain Queue&lt;T&gt; buffers drained
/// by a small fixed number of workers/per-frame budget, rather than an
/// unbounded number of suspended async continuations — see Awake's comment
/// for why that distinction matters under a big scroll jump.
/// </summary>
public class ThumbnailCache : MonoBehaviour
{
    public static ThumbnailCache Instance { get; private set; }

    [Header("Resource limits")]
    [SerializeField, Min(1)] private int maxCachedTextures = 180;
    [SerializeField, Min(1)] private int maxConcurrentDownloads = 6;
    // Texture2D.LoadImage / the WebP decode are synchronous main-thread CPU
    // work. Decoding the instant each download finishes lets several land in
    // the same frame; draining only this many per frame instead spreads that
    // cost out, at the cost of thumbnails appearing a frame or two later
    // under heavy load.
    [SerializeField, Min(1)] private int maxDecodesPerFrame = 2;

    [Header("Preview fallback")]
    // Some assets have no thumbnail file on the server (Immich answers 404
    // "Asset media not found"). For those we fall back to the much larger
    // preview image and shrink it to at most this many pixels on its longest
    // side, so a fallback costs about the same memory as a normal thumbnail.
    [SerializeField, Min(64)] private int fallbackMaxDimension = 512;

    private readonly Dictionary<string, Texture2D> _textures = new Dictionary<string, Texture2D>();
    private readonly LinkedList<string> _lru = new LinkedList<string>();
    private readonly Dictionary<string, LinkedListNode<string>> _lruNodes =
        new Dictionary<string, LinkedListNode<string>>();

    // Requests sit here as plain data while waiting for a worker — not as
    // suspended async continuations — until a worker is free to handle them.
    private readonly Queue<ThumbnailRequest> _pendingRequests = new Queue<ThumbnailRequest>();
    private readonly Queue<PendingDecode> _decodeQueue = new Queue<PendingDecode>();

    // Assets whose thumbnail AND preview both returned 404. Remembered so
    // scrolling past them again doesn't re-send two doomed requests each time.
    private readonly HashSet<string> _unavailable = new HashSet<string>();

    private bool _shuttingDown;

    private class ThumbnailRequest
    {
        public string AssetId;
        public CancellationToken CancellationToken;
        public TaskCompletionSource<Texture2D> Completion;
    }

    private class PendingDecode
    {
        public byte[] Bytes;
        // 0 = keep the decoded size. Otherwise shrink to fit this size.
        public int MaxDimension;
        public CancellationToken CancellationToken;
        public TaskCompletionSource<Texture2D> Completion;
    }

    private void Awake()
    {
        if (Instance != null && Instance != this)
        {
            Destroy(gameObject);
            return;
        }

        Instance = this;
        DontDestroyOnLoad(gameObject);

        // A fixed pool of long-lived worker loops pulling from a plain
        // Queue<T> — this replaced a SemaphoreSlim that used to gate
        // concurrency here. The difference matters under a big scroll jump:
        // SemaphoreSlim.WaitAsync turns every blocked caller into its own
        // suspended async continuation, so 40 cells rebinding at once meant
        // 40 live continuations all draining through Unity's
        // SynchronizationContext.ExecuteTasks() as slots freed up — that
        // showed up in the profiler as a sustained multi-frame CPU plateau
        // (Update.ScriptRunDelayedTasks), not a single spike. An item
        // sitting in a plain queue costs nothing; only exactly
        // maxConcurrentDownloads workers are ever alive.
        for (int i = 0; i < maxConcurrentDownloads; i++)
            _ = WorkerLoopAsync();
    }

    private async Task WorkerLoopAsync()
    {
        while (!_shuttingDown)
        {
            try
            {
                if (_pendingRequests.Count == 0)
                {
                    await Task.Yield();
                    continue;
                }

                ThumbnailRequest request = _pendingRequests.Dequeue();

                if (request.CancellationToken.IsCancellationRequested)
                {
                    request.Completion.TrySetCanceled();
                    continue;
                }

                if (_unavailable.Contains(request.AssetId))
                {
                    request.Completion.TrySetResult(null);
                    continue;
                }

                // Another worker may have already cached this asset while
                // this request sat in the queue behind it.
                if (TryGetCached(request.AssetId, out Texture2D cached))
                {
                    request.Completion.TrySetResult(cached);
                    continue;
                }

                await DownloadAndDecodeAsync(request);
            }
            catch (Exception ex)
            {
                // A worker loop must never die silently — an unhandled
                // exception here would permanently reduce effective
                // concurrency by one with no visible symptom.
                Debug.LogError($"[ThumbnailCache] Worker loop error: {ex}");
            }
        }
    }

    private async Task DownloadAndDecodeAsync(ThumbnailRequest request)
    {
        try
        {
            if (ImmichManager.Instance == null || !ImmichManager.Instance.IsConfigured)
                throw new InvalidOperationException("Immich is not configured. Check Settings.");

            ImmichApiClient api = ImmichManager.Instance.Api;
            byte[] imageData;
            int maxDimension = 0;

            try
            {
                imageData = await api.GetThumbnailBytesAsync(request.AssetId);
            }
            catch (ImmichRequestException ex) when (ex.ResponseCode == 404)
            {
                // No thumbnail file on the server: try the preview instead.
                request.CancellationToken.ThrowIfCancellationRequested();

                try
                {
                    imageData = await api.GetPreviewBytesAsync(request.AssetId);
                    maxDimension = fallbackMaxDimension;
                }
                catch (ImmichRequestException previewEx) when (previewEx.ResponseCode == 404)
                {
                    MarkUnavailable(request.AssetId);
                    request.Completion.TrySetResult(null);
                    return;
                }
            }

            request.CancellationToken.ThrowIfCancellationRequested();

            var decodeCompletion = new TaskCompletionSource<Texture2D>(TaskCreationOptions.RunContinuationsAsynchronously);
            _decodeQueue.Enqueue(new PendingDecode
            {
                Bytes = imageData,
                MaxDimension = maxDimension,
                CancellationToken = request.CancellationToken,
                Completion = decodeCompletion
            });

            Texture2D texture = await decodeCompletion.Task;
            request.CancellationToken.ThrowIfCancellationRequested();

            Store(request.AssetId, texture);
            request.Completion.TrySetResult(texture);
        }
        catch (OperationCanceledException)
        {
            request.Completion.TrySetCanceled();
        }
        catch (Exception ex)
        {
            request.Completion.TrySetException(ex);
        }
    }

    private void Update()
    {
        int processed = 0;

        while (processed < maxDecodesPerFrame && _decodeQueue.Count > 0)
        {
            PendingDecode pending = _decodeQueue.Dequeue();

            // The cell that requested this may have scrolled away and
            // cancelled while this was queued — skip the decode entirely
            // rather than spending CPU on a texture nothing will use.
            if (pending.CancellationToken.IsCancellationRequested)
            {
                pending.Completion.TrySetCanceled();
                continue;
            }

            try
            {
                Texture2D texture = ThumbnailDecoder.Decode(pending.Bytes);
                if (pending.MaxDimension > 0)
                    texture = DownscaleIfLarger(texture, pending.MaxDimension);

                pending.Completion.TrySetResult(texture);
            }
            catch (Exception ex)
            {
                pending.Completion.TrySetException(ex);
            }

            processed++;
        }
    }

    private void OnDestroy()
    {
        if (Instance == this)
            Instance = null;

        _shuttingDown = true;

        // Anything still queued would otherwise leave its caller awaiting a
        // Task that can now never complete.
        while (_pendingRequests.Count > 0)
            _pendingRequests.Dequeue().Completion.TrySetCanceled();

        while (_decodeQueue.Count > 0)
            _decodeQueue.Dequeue().Completion.TrySetCanceled();

        Clear();
    }

    public bool TryGetCached(string assetId, out Texture2D texture)
    {
        if (!string.IsNullOrEmpty(assetId) && _textures.TryGetValue(assetId, out texture))
        {
            Touch(assetId);
            return texture != null;
        }

        texture = null;
        return false;
    }

    public Task<Texture2D> GetOrLoadAsync(string assetId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(assetId))
            throw new ArgumentException("An asset ID is required.", nameof(assetId));

        if (TryGetCached(assetId, out Texture2D cached))
            return Task.FromResult(cached);

        // Null = known to have no image on the server; the cell keeps its placeholder.
        if (_unavailable.Contains(assetId))
            return Task.FromResult<Texture2D>(null);

        var completion = new TaskCompletionSource<Texture2D>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pendingRequests.Enqueue(new ThumbnailRequest
        {
            AssetId = assetId,
            CancellationToken = cancellationToken,
            Completion = completion
        });

        return completion.Task;
    }

    public void Clear()
    {
        foreach (Texture2D texture in _textures.Values)
        {
            if (texture != null)
                Destroy(texture);
        }

        _textures.Clear();
        _lru.Clear();
        _lruNodes.Clear();
        _unavailable.Clear();
    }

    private void MarkUnavailable(string assetId)
    {
        if (_unavailable.Add(assetId))
            Debug.LogWarning($"[ThumbnailCache] Asset {assetId} has no thumbnail or preview on the server; showing the placeholder.");
    }

    /// <summary>
    /// Shrinks a decoded preview on the GPU so its longest side is at most
    /// maxDimension. Returns the source unchanged if it is already small
    /// enough, or if the GPU conversion isn't supported on this device.
    /// </summary>
    private static Texture2D DownscaleIfLarger(Texture2D source, int maxDimension)
    {
        if (source == null)
            return null;

        int longest = Mathf.Max(source.width, source.height);
        if (longest <= maxDimension)
            return source;

        float scale = maxDimension / (float)longest;
        int width = Mathf.Max(1, Mathf.RoundToInt(source.width * scale));
        int height = Mathf.Max(1, Mathf.RoundToInt(source.height * scale));

        var target = new Texture2D(width, height, TextureFormat.RGBA32, mipChain: false, linear: false);
        if (!Graphics.ConvertTexture(source, target))
        {
            Destroy(target);
            return source;
        }

        Destroy(source);
        return target;
    }

    private void Store(string assetId, Texture2D texture)
    {
        // Defensive handling in case a duplicate asset is stored after an
        // unusually timed concurrent response.
        if (_textures.TryGetValue(assetId, out Texture2D existing))
        {
            if (existing != texture && texture != null)
                Destroy(texture);

            Touch(assetId);
            return;
        }

        _textures.Add(assetId, texture);
        LinkedListNode<string> node = _lru.AddFirst(assetId);
        _lruNodes.Add(assetId, node);

        while (_textures.Count > maxCachedTextures)
        {
            LinkedListNode<string> leastRecent = _lru.Last;
            if (leastRecent == null)
                break;

            string evictedId = leastRecent.Value;
            _lru.RemoveLast();
            _lruNodes.Remove(evictedId);

            if (_textures.TryGetValue(evictedId, out Texture2D evictedTexture))
            {
                _textures.Remove(evictedId);
                if (evictedTexture != null)
                    Destroy(evictedTexture);
            }
        }
    }

    private void Touch(string assetId)
    {
        if (!_lruNodes.TryGetValue(assetId, out LinkedListNode<string> node))
            return;

        _lru.Remove(node);
        _lru.AddFirst(node);
    }
}
