using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using UnityEngine;

/// <summary>
/// Scene-level singleton (same Instance pattern as ImmichManager/GroqManager
/// /PhotoViewerPresenter) that turns "give me depth for this photo" into a
/// cached Texture2D. Owns a single DepthModelRunner plus the cache and
/// cancellation policy around it — DepthModelRunner itself knows nothing
/// about either, so it stays swappable if you change models/backends later.
///
/// Cache is in-memory only for now, keyed on asset id + model/preprocess
/// version. That's enough to test against real Immich photos without
/// re-running inference every time you flip back to a photo you already
/// viewed this session — add a disk-backed cache later if depth needs to
/// survive between app launches (see the original spec's caching
/// requirement).
/// </summary>
public class PhotoDepthService : MonoBehaviour
{
    public static PhotoDepthService Instance { get; private set; }

    [Tooltip("The imported Depth Anything V2 Small ONNX model asset.")]
    [SerializeField] private Unity.InferenceEngine.ModelAsset depthModelAsset;

    [Tooltip("How many depth maps to keep in memory. The oldest is freed when this is exceeded.")]
    [SerializeField, Min(1)] private int maxCachedDepthMaps = 10;

    // Bump either of these if you change the model or the preprocessing
    // (letterbox size, normalization, etc.) — invalidates old cache entries
    // without having to clear anything by hand.
    private const string ModelVersion = "depth-anything-v2-small-1";
    // 2: percentile normalisation + foreground dilation + smoothing.
    private const string PreprocessVersion = "2";

    private DepthModelRunner _runner;
    private readonly Dictionary<string, Texture2D> _cache = new Dictionary<string, Texture2D>();
    private readonly List<string> _cacheOrder = new List<string>(); // oldest first
    private CancellationTokenSource _currentRequest;

    private void Awake()
    {
        if (Instance != null && Instance != this)
        {
            Destroy(gameObject);
            return;
        }

        Instance = this;

        if (depthModelAsset == null)
        {
            Debug.LogWarning("[PhotoDepthService] No depth ModelAsset assigned — depth requests will fail until one is.");
            return;
        }

        _runner = new DepthModelRunner(depthModelAsset);
        WarmUpInBackground();
    }

    /// Fire-and-forget: pays whatever one-time backend init cost Sentis has
    /// right away, at scene load, instead of on the user's first button
    /// press. Failures here are logged, never shown to the user — a failed
    /// warm-up doesn't mean the real request will fail too.
    private async void WarmUpInBackground()
    {
        try
        {
            await _runner.WarmUpAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            Debug.LogWarning($"[PhotoDepthService] Warm-up inference failed (non-fatal): {ex.Message}");
        }
    }

    private void OnDestroy()
    {
        if (Instance == this)
            Instance = null;

        CancelCurrent();
        _runner?.Dispose();

        foreach (Texture2D cached in _cache.Values)
        {
            if (cached != null)
                Destroy(cached);
        }
        _cache.Clear();
        _cacheOrder.Clear();
    }

    private void TouchCacheEntry(string key)
    {
        _cacheOrder.Remove(key);
        _cacheOrder.Add(key);
    }

    // The newest entry (the one being shown) is always last, so it's never evicted.
    private void EvictOldDepthMaps()
    {
        while (_cacheOrder.Count > maxCachedDepthMaps)
        {
            string oldest = _cacheOrder[0];
            _cacheOrder.RemoveAt(0);

            if (_cache.TryGetValue(oldest, out Texture2D texture))
            {
                _cache.Remove(oldest);
                if (texture != null)
                    Destroy(texture);
            }
        }
    }

    /// <summary>
    /// Returns the depth texture for assetId/sourceTexture, from cache if
    /// available. Cancels any previous in-flight depth request first — only
    /// one is ever in flight at a time, same single-flight shape as
    /// PhotoViewerController's own image/video loads.
    /// </summary>
    public async Task<DepthResult> GetDepthAsync(string assetId, Texture2D sourceTexture)
    {
        CancelCurrent();

        if (_runner == null)
            return DepthResult.Failed(assetId, "Depth model not configured (no ModelAsset assigned).");

        if (string.IsNullOrEmpty(assetId) || sourceTexture == null)
            return DepthResult.Failed(assetId, "No asset/texture to generate depth for.");

        string cacheKey = BuildCacheKey(assetId);
        if (_cache.TryGetValue(cacheKey, out Texture2D cachedDepth) && cachedDepth != null)
        {
            TouchCacheEntry(cacheKey);
            return DepthResult.Ok(assetId, cachedDepth);
        }

        _currentRequest = new CancellationTokenSource();
        CancellationToken token = _currentRequest.Token;

        try
        {
            Texture2D depth = await _runner.RunAsync(sourceTexture, token);
            token.ThrowIfCancellationRequested();

            _cache[cacheKey] = depth;
            TouchCacheEntry(cacheKey);
            EvictOldDepthMaps();
            return DepthResult.Ok(assetId, depth);
        }
        catch (OperationCanceledException)
        {
            // Normal when the viewer is closed/reopened, or the photo is
            // switched, before this finished.
            return DepthResult.Failed(assetId, "Cancelled.");
        }
        catch (Exception ex)
        {
            Debug.LogError($"[PhotoDepthService] Depth generation failed for {assetId}: {ex.Message}");
            return DepthResult.Failed(assetId, ex.Message);
        }
    }

    /// Cancels whatever depth request is currently in flight, if any. Call
    /// this when the viewer closes or the user switches photos before a
    /// request finishes.
    public void CancelCurrent()
    {
        if (_currentRequest == null)
            return;

        _currentRequest.Cancel();
        _currentRequest.Dispose();
        _currentRequest = null;
    }

    private static string BuildCacheKey(string assetId) =>
        $"{assetId}:{ModelVersion}:{PreprocessVersion}";
}