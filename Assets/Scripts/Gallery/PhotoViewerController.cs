using System;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Oculus.Interaction.Surfaces;
using TMPro;
using UnityEngine;
using UnityEngine.UI;
using UnityEngine.Video;

/// <summary>
/// Full-screen photo/video viewer popup. PhotoViewerPresenter owns showing/
/// hiding this panel and dimming Passthrough; this class only loads and
/// displays one asset's image/video and metadata, and reports back-button
/// presses.
///
/// Deliberately does NOT fetch Immich's /original route — decoding raw HEIC
/// on-device froze the headset. Uses the "fullsize" derivative instead,
/// which Immich guarantees comes back as JPEG/WebP. See GetFullsizeBytesAsync.
///
/// VIDEO assets download in full and play from a local temp file rather than
/// streaming directly from /video/playback — see PlayVideoAsync for why.
/// </summary>
public class PhotoViewerController : MonoBehaviour
{
    [Header("UI")]
    [SerializeField] private RawImage previewImage;
    [SerializeField] private Button backButton;
    // Shown only for VIDEO assets (see LoadAsync). isLooping is false, so a
    // finished clip needs this to play again.
    [SerializeField] private Button replayButton;
    // Shown only for PHOTO assets (see LoadAsync) — spatialisation is
    // photo-only, existing video behavior is untouched. Toggles between the
    // flat photo and the 3D spatial window (see HandleSpatialButtonClicked
    // and SpatialImmersionController).
    [SerializeField] private Button spatialButton;
    // Runs the spatial window / immersive view. Left empty, it's found (or
    // added) on the "SpatialPresenter" child in Awake.
    [SerializeField] private SpatialImmersionController spatialImmersion;
    // Shown only for 360 (equirectangular) photos, in place of the Spatial
    // button: opens the panorama out into the immersive sphere and back.
    // See Pano360ViewController.
    [SerializeField] private Button immersiveButton;

    [Header("Depth loading effect")]
    // While a depth map is generated for the Spatial button, a blurred copy
    // of the photo fades in over it and gently "breathes" (opacity pulse).
    // The blur is made once on the GPU; per frame only one image's opacity
    // changes, so it doesn't slow the depth calculation.
    [SerializeField, Min(0.2f)] private float depthLoadingPulseSeconds = 1.6f;
    [SerializeField, Range(0f, 1f)] private float depthLoadingMinAlpha = 0.35f;
    [SerializeField, Range(0f, 1f)] private float depthLoadingMaxAlpha = 0.9f;
    [SerializeField, Min(0.05f)] private float depthLoadingFadeSeconds = 0.25f;
    [SerializeField] private Texture loadingTexture;
    [SerializeField] private TMP_Text locationText;
  [SerializeField] private TMP_Text dateTimeText;
    [SerializeField] private TMP_Text errorMessage;

    [Header("Video playback")]
    // targetTexture is intentionally NOT assigned here — see
    // _currentVideoTexture, it's created fresh per video instead.
    [SerializeField] private VideoPlayer videoPlayer;

    [Header("Video loading progress")]
    // Shown only while a VIDEO's bytes are downloading (see PlayVideoAsync).
    // Leave unassigned to skip showing any progress UI.
    [SerializeField] private GameObject loadingProgressContainer;
    [SerializeField] private Slider loadingProgressSlider;
    [SerializeField] private TMP_Text loadingProgressText;

    [Header("Window sizing")]
    // Window is resized to match each photo's real aspect ratio, fitted
    // within this bounding box.
    [SerializeField, Min(1f)] private float maxWindowDimension = 900f;
    // Floors the smaller dimension for extreme aspect ratios so the window
    // doesn't collapse to a sliver.
    [SerializeField, Min(1f)] private float minWindowDimension = 400f;

    // The RectTransform that bounds the visible photo with no padding of its
    // own (Viewport). Lets this script measure the fixed margin between it
    // and this window (glass-frame border) and compensate for it — without
    // this, a constant margin subtracted unevenly from width/height squashes
    // the visible content's aspect ratio.
    [SerializeField] private RectTransform contentViewport;

    [Header("Ray interaction")]
    // The physics collider Meta's Interaction SDK raycasts against for this
    // window (ISDK_RayCanvasInteraction/Surface). A plain BoxCollider has no
    // built-in way to track RectTransform changes — it just sits at whatever
    // size/center was last hand-set in the Inspector. Left unassigned,
    // syncing is skipped and the collider stays wherever it was last set
    // (see SyncRayInteractionCollider).
    [SerializeField] private BoxCollider rayInteractionCollider;
    // The BoundsClipper on the SAME Surface object, feeding ClippedPlaneSurface.
    // NOTE: ClippedPlaneSurface's RectTransformBoundsClipperDriver looks like
    // it keeps this in sync automatically, but it only watches Surface's OWN
    // RectTransform (see its Resize()), not this window's — and this window
    // is resized by script (ResizeWindowToAspectRatio), not by anchors/layout,
    // so that driver's OnRectTransformDimensionsChange does not reliably fire
    // in step with it. That's why hand-edited Size values in the Inspector
    // get silently reverted. Remove the RectTransformBoundsClipperDriver
    // component from this window's Surface object and let this script drive
    // the clip directly instead — same computed bounds as the collider above,
    // so the ray-hit area and the clip region never disagree.
    [SerializeField] private BoundsClipper rayInteractionBoundsClipper;
    // CalculateRelativeRectTransformBounds (below) only walks RectTransforms
    // — Window Bottom's grab bar (WindowGrabMover) and Window Controls'
    // resize handle (ISDKResizer) are plain Transforms, so they're never
    // included in that computed size no matter how big they visually are.
    // This pads the collider out symmetrically on top, in world units, so
    // the ray covers them too without needing their exact dimensions.
    //
    // CAUTION: these are RectTransform units, not meters — this canvas's
    // world scale determines what a given padding value actually means in
    // real space. Too large and the padded box can grow enough to enclose
    // the point the ray is cast FROM, and Physics.Raycast never registers a
    // hit for a ray that starts inside the collider it's testing against —
    // symptom: the pointer only works right at the window's edge, nowhere
    // else. Start at 0, confirm the base case works, then increase in small
    // steps (10-20 at a time) while retesting, rather than guessing big.
    [SerializeField, Min(0f)] private float rayColliderPadding = 0f;

    public event Action OnBackRequested;

    private const string VideoAssetType = "VIDEO";

    // Current asset's id — kept so SpatialButton (and anything async, like
    // PhotoDepthService requests) can check whether the user has already
    // switched photos by the time it gets a result back.
    private string _currentAssetId;
    // True while a depth map is being generated for the Spatial button.
    private bool _spatialBusy;

    // Depth loading effect (see the "Depth loading effect" settings).
    private BlurredSurroundGenerator _loadingBlurGenerator;
    private RawImage _loadingBlurImage;
    private bool _loadingBlurActive;
    private float _loadingBlurStartTime;
    private float _loadingBlurAlpha;

    private Texture2D _currentTexture;
    // GPU copy of the current 360 photo (mipmapped, at most 8192 wide), owned
    // here; the decoded Texture2D is freed once this exists.
    private RenderTexture _panoramaTexture;
    private Pano360ViewController _panoramaView;
    // Created fresh per video at its own resolution; destroyed alongside it.
    private RenderTexture _currentVideoTexture;
    // Local copy of the currently-playing video, downloaded by PlayVideoAsync.
    private string _currentVideoTempFilePath;
    private CancellationTokenSource _loadCancellation;
    private bool _videoSubscribed;

    // Diagnostics for the "video starts then stops" symptom: VideoPlayer can
    // go silent (isPlaying flips false) with no errorReceived and no
    // loopPointReached if Immich's transcode stalls. Update() watches for
    // that combination to distinguish a real stall from reaching the end.
    private bool _watchingVideoPlayback;
    private bool _videoWasPlayingLastFrame;
    private bool _videoReachedNaturalEnd;

    // Captured once in Awake — the fixed-pixel margin between this window
    // and contentViewport (see its comment above).
    private Vector2 _fixedContentMargin;

    private void Awake()
    {
        if (backButton != null)
            backButton.onClick.AddListener(() => OnBackRequested?.Invoke());

        if (replayButton != null)
            replayButton.onClick.AddListener(HandleReplayClicked);

        if (spatialButton != null)
            spatialButton.onClick.AddListener(HandleSpatialButtonClicked);

        if (spatialImmersion == null)
        {
            spatialImmersion = GetComponentInChildren<SpatialImmersionController>(true);
            if (spatialImmersion == null)
            {
                Transform presenter = transform.Find("SpatialPresenter");
                if (presenter != null)
                    spatialImmersion = presenter.gameObject.AddComponent<SpatialImmersionController>();
            }
        }

        if (spatialImmersion != null)
            spatialImmersion.Initialize(transform);
        else
            Debug.LogWarning("[PhotoViewerController] No SpatialPresenter child found; the Spatial button won't work.");

        _panoramaView = GetComponent<Pano360ViewController>();
        if (_panoramaView == null)
            _panoramaView = gameObject.AddComponent<Pano360ViewController>();
        _panoramaView.Initialize(transform, immersiveButton);

        if (videoPlayer != null && !_videoSubscribed)
        {
            videoPlayer.prepareCompleted += HandleVideoPrepared;
            videoPlayer.errorReceived += HandleVideoError;
            videoPlayer.loopPointReached += HandleVideoLoopPointReached;
            _videoSubscribed = true;
        }

        if (contentViewport != null && transform is RectTransform windowRect)
        {
            _fixedContentMargin = new Vector2(
                windowRect.rect.width - contentViewport.rect.width,
                windowRect.rect.height - contentViewport.rect.height);
        }
    }

    private void Update()
    {
        if (_loaderActive && !_loaderGotRealProgress && loadingProgressSlider != null)
            loadingProgressSlider.value = Mathf.PingPong(Time.unscaledTime * 0.6f, 1f);

        UpdateLoadingBlur();

        if (!_watchingVideoPlayback || videoPlayer == null)
            return;

        bool isPlayingNow = videoPlayer.isPlaying;

        if (_videoWasPlayingLastFrame && !isPlayingNow && !_videoReachedNaturalEnd)
        {
            Debug.LogWarning(
                $"[PhotoViewerController] Video stopped at {videoPlayer.time:F2}s/{videoPlayer.length:F2}s " +
                "without reaching its end and without an errorReceived event — most likely a network/" +
                "buffering stall from Immich's video/playback stream rather than app-side code. " +
                "If this reproduces, check the Immich server logs for that asset's transcode.");
            _watchingVideoPlayback = false;
        }

        _videoWasPlayingLastFrame = isPlayingNow;
    }

    /// Activates the panel and starts loading the given asset's image/video and metadata.
    public void Show(ImmichAsset asset)
    {
        gameObject.SetActive(true);
        SyncRayInteractionCollider();
        LoadAsync(asset);
    }

    /// Deactivates the panel, cancels any in-flight load, and frees the current texture/video.
    public void Hide()
    {
        CancelLoad();
        StopVideo();
        PhotoDepthService.Instance?.CancelCurrent();
        spatialImmersion?.ResetImmediate();
        ResetPanorama();
        HideLoadingBlur();
        gameObject.SetActive(false);
        ReleaseTexture();
    }

    private async void LoadAsync(ImmichAsset asset)
    {
        CancelLoad();
        StopVideo();
        PhotoDepthService.Instance?.CancelCurrent();
        spatialImmersion?.ResetImmediate();
        ResetPanorama();
        HideLoadingBlur();

        if (previewImage != null)
            previewImage.texture = loadingTexture;

        // Without this, the window sits at whatever size the PREVIOUS photo
        // left it at while this one is still downloading — invisible before
        // the Display/Controls/Info/Loader anchor fix (everything was stuck
        // in a small fixed box regardless), very visible now: a large
        // previous photo leaves a large gray loading placeholder behind.
        // Reset to a small neutral square now; ResizeWindowToAspectRatio
        // corrects it once the real dimensions are known.
        ResetWindowToLoadingSize();

        ClearMetadataLabels();
        HideLoadingProgress();
        HideErrorMessage();

        _currentAssetId = null;

        if (replayButton != null)
            replayButton.gameObject.SetActive(false);

        if (spatialButton != null)
            spatialButton.gameObject.SetActive(false);

        if (asset == null || string.IsNullOrWhiteSpace(asset.id))
            return;

        _currentAssetId = asset.id;

        if (ImmichManager.Instance == null || !ImmichManager.Instance.IsConfigured)
        {
            ShowErrorMessage("Immich is not configured. Check Settings.");
            return;
        }

        _loadCancellation = new CancellationTokenSource();
        CancellationToken token = _loadCancellation.Token;
        string requestedAssetId = asset.id;

        // Date comes straight off the asset we already have — no need to
        // wait on a network call.
        if (dateTimeText != null)
            dateTimeText.text = FormatDateTime(asset.CapturedAt);

        // Location needs exifInfo, only returned by the single-asset detail
        // endpoint — fired in parallel, not awaited, so it doesn't block the
        // image/video load.
        LoadLocationAsync(requestedAssetId, token);

        bool isVideo = string.Equals(asset.type, VideoAssetType, StringComparison.OrdinalIgnoreCase);

        if (replayButton != null)
            replayButton.gameObject.SetActive(isVideo);

        // For photos, Spatial vs Immersive is decided once the image is
        // loaded and we know whether it's a 360 panorama.
        if (spatialButton != null)
            spatialButton.gameObject.SetActive(false);

        if (isVideo)
        {
            await PlayVideoAsync(requestedAssetId, token);
            return;
        }

        ShowLoadingProgress();

        try
        {
            var progress = new Progress<float>(SetLoadingProgress);
            byte[] bytes = await ImmichManager.Instance.Api.GetFullsizeBytesAsync(requestedAssetId, progress: progress);
            token.ThrowIfCancellationRequested();

            Texture2D texture = ThumbnailDecoder.Decode(bytes);
            token.ThrowIfCancellationRequested();

            ReleaseTexture();

            if (asset.Is360 || IsTwoToOne(texture.width, texture.height))
            {
                ShowPanorama(texture);
            }
            else
            {
                _currentTexture = texture;

                if (previewImage != null)
                    previewImage.texture = texture;

                ResizeWindowToAspectRatio(texture.width, texture.height);

                if (spatialButton != null)
                    spatialButton.gameObject.SetActive(true);
            }

            HideLoadingProgress();
        }
        catch (OperationCanceledException)
        {
            // Normal when the viewer is closed/reopened before this finished.
            // Don't hide the loader here — a newer load may have just shown it.
        }
        catch (Exception ex)
        {
            ShowErrorMessage($"Failed to load image: {ex.Message}");
            HideLoadingProgress();
        }
    }

    /// <summary>
    /// Downloads a VIDEO asset's playback stream in full, then plays it from
    /// a local temp file — direct streaming from GetVideoPlaybackUrl caused
    /// stalls/skips whenever Immich transcodes on the fly faster than the
    /// player can consume it, with no errorReceived event since nothing
    /// actually failed. Downloading first trades instant-start for smooth,
    /// stall-free playback once VideoPlayer is reading a real local file.
    /// </summary>
    private async Task PlayVideoAsync(string assetId, CancellationToken token)
    {
        if (videoPlayer == null)
        {
            Debug.LogWarning("[PhotoViewerController] No VideoPlayer assigned; cannot play video assets.");
            return;
        }

        ShowLoadingProgress();

        try
        {
            var progress = new Progress<float>(SetLoadingProgress);
            byte[] bytes = await ImmichManager.Instance.Api.GetVideoPlaybackBytesAsync(assetId, progress: progress);
            token.ThrowIfCancellationRequested();

            // Unique filename per load, not keyed on assetId — avoids
            // writing over a file the OS may not have released yet.
            string tempFilePath = Path.Combine(
                Application.temporaryCachePath,
                $"immich_video_{Guid.NewGuid():N}.mp4");

            File.WriteAllBytes(tempFilePath, bytes);
            token.ThrowIfCancellationRequested();

            ReleaseVideoTempFile();
            _currentVideoTempFilePath = tempFilePath;

            videoPlayer.playOnAwake = false;
            videoPlayer.waitForFirstFrame = true;
            videoPlayer.isLooping = false;
            videoPlayer.renderMode = VideoRenderMode.RenderTexture;
            videoPlayer.source = VideoSource.Url;
            videoPlayer.url = "file://" + tempFilePath;

            videoPlayer.Prepare();
        }
        catch (OperationCanceledException)
        {
            // Normal when the viewer is closed/reopened before the download finished.
            HideLoadingProgress();
        }
        catch (Exception ex)
        {
      ShowErrorMessage($"Failed to load video: {ex.Message}");
            HideLoadingProgress();
        }
    }

    /// <summary>
    /// Fires once VideoPlayer knows the stream's real pixel dimensions.
    /// Builds a RenderTexture sized to exactly that resolution, assigns it to
    /// both the VideoPlayer and the RawImage, resizes the window to match,
    /// then starts playback.
    /// </summary>
    private void HandleVideoPrepared(VideoPlayer vp)
    {
        int width = (int)vp.width;
        int height = (int)vp.height;

        if (width <= 0 || height <= 0)
        {
            ShowErrorMessage("Video reported invalid dimensions; cannot play.");
            return;
        }

        ReleaseVideoTexture();

        _currentVideoTexture = new RenderTexture(width, height, depth: 0)
        {
            name = $"VideoViewer_{width}x{height}"
        };

        vp.targetTexture = _currentVideoTexture;

        if (previewImage != null)
            previewImage.texture = _currentVideoTexture;

        ResizeWindowToAspectRatio(width, height);

        HideLoadingProgress();
        vp.Play();

        _watchingVideoPlayback = true;
        _videoWasPlayingLastFrame = false;
        _videoReachedNaturalEnd = false;
    }

    private void HandleVideoError(VideoPlayer vp, string message)
    {
        ShowErrorMessage($"Video playback failed: {message}");
        _watchingVideoPlayback = false;
    }

    private void HandleVideoLoopPointReached(VideoPlayer vp)
    {
        // Confirms this was a real end, not a stall — suppresses the
        // Update() watchdog warning.
        _videoReachedNaturalEnd = true;
        _watchingVideoPlayback = false;
    }

    /// <summary>
    /// Restarts the current video from the beginning. Only wired to a button
    /// active for VIDEO assets — videoPlayer should already be prepared, so
    /// this just rewinds and plays the same local file, no re-download.
    /// </summary>
    private void HandleReplayClicked()
    {
        if (videoPlayer == null || !videoPlayer.isPrepared)
            return;

        // Clears a stale error left over from HandleVideoError.
        HideErrorMessage();

        videoPlayer.time = 0;
        videoPlayer.Play();

        _watchingVideoPlayback = true;
        _videoWasPlayingLastFrame = false;
        _videoReachedNaturalEnd = false;
    }

    /// <summary>
    /// Spatial button: from the flat photo, generates (or reuses) the depth
    /// map and switches to the 3D spatial window; from the spatial window,
    /// returns to the flat photo. The immersive view is entered and left
    /// with the two-hand pinch gesture (see SpatialImmersionController); the
    /// button is hidden while immersive.
    /// </summary>
    private async void HandleSpatialButtonClicked()
    {
        if (_spatialBusy || _currentTexture == null || string.IsNullOrEmpty(_currentAssetId))
            return;

        if (spatialImmersion == null)
        {
            ShowErrorMessage("Spatial view isn't set up in this scene.");
            return;
        }

        if (spatialImmersion.IsSpatial)
        {
            spatialImmersion.ExitToFlat();
            return;
        }

        if (PhotoDepthService.Instance == null)
        {
            ShowErrorMessage("Depth service not available in this scene.");
            return;
        }

        string requestedAssetId = _currentAssetId;
        _spatialBusy = true;
        if (spatialButton != null)
            spatialButton.interactable = false;

        StartLoadingBlur(requestedAssetId);

        try
        {
            DepthResult result = await PhotoDepthService.Instance.GetDepthAsync(requestedAssetId, _currentTexture);

            // Bail out quietly if the user switched photos while this was running.
            if (requestedAssetId != _currentAssetId || _currentTexture == null)
                return;

            // Let the blur fade away before the photo rises into 3D.
            await FadeOutLoadingBlurAsync();
            if (requestedAssetId != _currentAssetId || _currentTexture == null)
                return;

            if (!result.Success)
            {
                if (result.ErrorMessage != "Cancelled.")
                    ShowErrorMessage($"Depth generation failed: {result.ErrorMessage}");
                return;
            }

            HideErrorMessage();

            if (!spatialImmersion.EnterSpatial(_currentTexture, result.DepthTexture, requestedAssetId))
                ShowErrorMessage("Couldn't build the 3D view for this photo.");
        }
        finally
        {
            HideLoadingBlur();
            _spatialBusy = false;
            if (spatialButton != null)
                spatialButton.interactable = true;
        }
    }

    // Shows a blurred copy of the photo over it, fading in from nothing (so
    // an instant, cached result shows no blur at all) and then breathing.
    private void StartLoadingBlur(string assetId)
    {
        if (previewImage == null || _currentTexture == null)
            return;

        if (_loadingBlurGenerator == null)
            _loadingBlurGenerator = new BlurredSurroundGenerator(
                outputLongSide: 256, maxCachedEntries: 2, workLongSide: 64, blurPasses: 3, blurSpread: 1.5f);

        RenderTexture blurred = _loadingBlurGenerator.GetOrCreate("loading:" + assetId, _currentTexture);
        if (blurred == null)
            return;

        if (_loadingBlurImage == null)
        {
            var overlay = new GameObject("DepthLoadingBlur", typeof(RectTransform));
            var rect = (RectTransform)overlay.transform;
            rect.SetParent(previewImage.rectTransform, false);
            rect.anchorMin = Vector2.zero;
            rect.anchorMax = Vector2.one;
            rect.offsetMin = Vector2.zero;
            rect.offsetMax = Vector2.zero;
            _loadingBlurImage = overlay.AddComponent<RawImage>();
            _loadingBlurImage.raycastTarget = false;
        }

        _loadingBlurImage.texture = blurred;
        _loadingBlurImage.uvRect = previewImage.uvRect;
        _loadingBlurImage.transform.SetAsLastSibling();
        _loadingBlurImage.gameObject.SetActive(true);
        SetLoadingBlurAlpha(0f);

        _loadingBlurStartTime = Time.unscaledTime;
        _loadingBlurActive = true;
    }

    // Breathing: opacity eases between the min and max alpha, ramping in
    // over the first moments.
    private void UpdateLoadingBlur()
    {
        if (!_loadingBlurActive || _loadingBlurImage == null)
            return;

        float elapsed = Time.unscaledTime - _loadingBlurStartTime;
        float wave = 0.5f - 0.5f * Mathf.Cos(2f * Mathf.PI * elapsed / depthLoadingPulseSeconds);
        float ramp = Mathf.Clamp01(elapsed / (depthLoadingPulseSeconds * 0.5f));
        SetLoadingBlurAlpha(Mathf.Lerp(depthLoadingMinAlpha, depthLoadingMaxAlpha, wave) * ramp);
    }

    private async System.Threading.Tasks.Task FadeOutLoadingBlurAsync()
    {
        if (!_loadingBlurActive || _loadingBlurImage == null)
            return;

        _loadingBlurActive = false;
        float start = _loadingBlurAlpha;
        if (start <= 0.01f)
        {
            HideLoadingBlur();
            return;
        }

        float elapsed = 0f;
        while (elapsed < depthLoadingFadeSeconds && _loadingBlurImage != null)
        {
            elapsed += Time.unscaledDeltaTime;
            SetLoadingBlurAlpha(Mathf.Lerp(start, 0f, elapsed / depthLoadingFadeSeconds));
            await System.Threading.Tasks.Task.Yield();
        }

        HideLoadingBlur();
    }

    private void HideLoadingBlur()
    {
        _loadingBlurActive = false;
        _loadingBlurAlpha = 0f;

        if (_loadingBlurImage != null)
        {
            _loadingBlurImage.texture = null;
            _loadingBlurImage.gameObject.SetActive(false);
        }
    }

    private void SetLoadingBlurAlpha(float alpha)
    {
        _loadingBlurAlpha = alpha;
        if (_loadingBlurImage != null)
            _loadingBlurImage.color = new Color(1f, 1f, 1f, alpha);
    }

    // 360 (equirectangular) photos are always 2:1 (see ImmichAsset.Is360).
    private static bool IsTwoToOne(int width, int height) =>
        width > 0 && height > 0 && Mathf.Abs(width / (float)height - 2f) < 0.02f;

    /// <summary>
    /// Shows a 360 photo: copies it into a mipmapped GPU panorama (freeing the
    /// decoded image), shows it through the window as a portal, and offers the
    /// Immersive button instead of Spatial.
    /// </summary>
    private void ShowPanorama(Texture2D decoded)
    {
        ReleasePanoramaTexture();
        _panoramaTexture = PanoramaRenderer.CreatePanoramaTexture(decoded);
        Destroy(decoded);

        // A comfortable landscape window rather than a very wide 2:1 strip.
        ResizeWindowToAspectRatio(16, 9);

        // The photo image stays enabled but transparent (handled by the
        // panorama view) so it still catches drags for spinning.
        if (_panoramaView == null || previewImage == null ||
            !_panoramaView.ShowWindow(_panoramaTexture, previewImage))
        {
            ShowErrorMessage("Couldn't show this 360 photo.");
        }
    }

    private void ResetPanorama()
    {
        _panoramaView?.ResetImmediate();
        ReleasePanoramaTexture();

        if (previewImage != null)
            previewImage.enabled = true;
    }

    private void ReleasePanoramaTexture()
    {
        if (_panoramaTexture == null)
            return;

        _panoramaTexture.Release();
        Destroy(_panoramaTexture);
        _panoramaTexture = null;
    }

    private void StopVideo()
    {
        if (videoPlayer != null)
        {
            videoPlayer.Stop();
            videoPlayer.url = string.Empty;
            videoPlayer.targetTexture = null;
        }

        ReleaseVideoTexture();
        ReleaseVideoTempFile();
        HideLoadingProgress();
        _watchingVideoPlayback = false;
    }

    // Immich transcodes video on the fly and often sends no Content-Length,
    // so UnityWebRequest progress can sit at 0 until the very end. While no
    // real progress has arrived, Update() pulses the slider so the loader
    // visibly does something instead of looking frozen.
    private bool _loaderActive;
    private bool _loaderGotRealProgress;

    private void ShowLoadingProgress()
    {
        _loaderActive = true;
        _loaderGotRealProgress = false;

        if (loadingProgressContainer != null)
            loadingProgressContainer.SetActive(true);

        if (loadingProgressSlider != null)
            loadingProgressSlider.value = 0f;

        if (loadingProgressText != null)
            loadingProgressText.text = "Loading…";
    }

    private void HideLoadingProgress()
    {
        _loaderActive = false;

        if (loadingProgressContainer != null)
            loadingProgressContainer.SetActive(false);
    }

  private void SetLoadingProgress(float value01)
  {
    if (value01 <= 0f && !_loaderGotRealProgress)
      return;

    _loaderGotRealProgress = true;

    if (loadingProgressSlider != null)
      loadingProgressSlider.value = value01;

    if (loadingProgressText != null)
      loadingProgressText.text = $"{Mathf.RoundToInt(value01 * 100f)}%";
  }

  private void ShowErrorMessage(string message)
  {
    Debug.LogError($"[PhotoViewerController] {message}");

    if (errorMessage != null)
    {
      errorMessage.text = message;
      errorMessage.gameObject.SetActive(true);
    }
  }

    private void HideErrorMessage()
    {
        if (errorMessage != null)
            errorMessage.gameObject.SetActive(false);
    }

    private void ReleaseVideoTexture()
    {
        if (_currentVideoTexture == null)
            return;

        _currentVideoTexture.Release();
        Destroy(_currentVideoTexture);
        _currentVideoTexture = null;
    }

    private void ReleaseVideoTempFile()
    {
        if (string.IsNullOrEmpty(_currentVideoTempFilePath))
            return;

        try
        {
            if (File.Exists(_currentVideoTempFilePath))
                File.Delete(_currentVideoTempFilePath);
        }
        catch (Exception ex)
        {
            // Non-fatal — a leaked temp file just costs disk space.
            Debug.LogWarning($"[PhotoViewerController] Failed to delete temp video file: {ex.Message}");
        }

        _currentVideoTempFilePath = null;
    }

    private async void LoadLocationAsync(string assetId, CancellationToken token)
    {
        try
        {
            ImmichAsset detail = await ImmichManager.Instance.Api.GetAssetDetailAsync(assetId);
            token.ThrowIfCancellationRequested();

            if (locationText != null)
                locationText.text = FormatLocation(detail);
        }
        catch (OperationCanceledException)
        {
            // Normal when the viewer is closed/reopened before this finished.
        }
        catch (Exception ex)
        {
            // Non-fatal — a failed location lookup shouldn't block or error
            // out the photo/video itself; just leave the label blank.
            Debug.LogWarning($"[PhotoViewerController] Failed to load location for asset {assetId}: {ex.Message}");
        }
    }

    /// Resets the window to a small neutral square while a new asset's
    /// bytes are still downloading — see the comment at its call site in
    /// LoadAsync for why this exists.
    private void ResetWindowToLoadingSize()
    {
        RectTransform windowRect = transform as RectTransform;
        if (windowRect == null)
            return;

        float side = minWindowDimension;
        windowRect.sizeDelta = new Vector2(side + _fixedContentMargin.x, side + _fixedContentMargin.y);

        SyncRayInteractionCollider();
    }

    /// <summary>
    /// Resizes this window to the media's real aspect ratio, fit within
    /// maxWindowDimension with minWindowDimension flooring the shorter side.
    /// Shared by both the image and video paths — don't duplicate this logic
    /// for video.
    /// </summary>
    private void ResizeWindowToAspectRatio(int pixelWidth, int pixelHeight)
    {
        if (pixelWidth <= 0 || pixelHeight <= 0)
            return;

        RectTransform windowRect = transform as RectTransform;
        if (windowRect == null)
            return;

        float aspect = pixelWidth / (float)pixelHeight;
        float width, height;

        if (aspect >= 1f)
        {
            width = maxWindowDimension;
            height = maxWindowDimension / aspect;
        }
        else
        {
            height = maxWindowDimension;
            width = maxWindowDimension * aspect;
        }

        // Scale BOTH dimensions together to enforce the floor — clamping
        // them independently breaks the aspect ratio whenever only one side
        // dips below minWindowDimension (e.g. panoramas, narrow crops).
        float smallerDimension = Mathf.Min(width, height);
        if (smallerDimension < minWindowDimension)
        {
            float scale = minWindowDimension / smallerDimension;
            width *= scale;
            height *= scale;
        }

        // width/height above are the target CONTENT size. If contentViewport
        // is wired up, add back its fixed margin so the visible content
        // stays aspect-correct instead of the outer window.
        float windowWidth = width + _fixedContentMargin.x;
        float windowHeight = height + _fixedContentMargin.y;

        windowRect.sizeDelta = new Vector2(windowWidth, windowHeight);

        SyncRayInteractionCollider();
    }

    /// <summary>
    /// Keeps rayInteractionCollider's AND rayInteractionBoundsClipper's X/Y
    /// size and center matched to this window's full visual footprint — not
    /// just this window's own RectTransform, but everything under it:
    /// BackButton/ReplayButton/SpatialButton, Window Bottom's grab bar,
    /// Window Controls' resize handle, anything that pokes out past the
    /// window's own edges. Matching only the window's own rect (the previous
    /// version of this method) leaves those protruding controls outside the
    /// ray's hit area, which is exactly where the pointer was disappearing.
    ///
    /// Neither target can be left to track this on its own: a plain
    /// BoxCollider has no built-in way to follow RectTransform changes at
    /// all, and ClippedPlaneSurface's RectTransformBoundsClipperDriver looks
    /// like it would but doesn't — it only re-reads its OWN GameObject's
    /// (Surface's) RectTransform, not this window's, so it goes stale the
    /// moment this window is resized by script instead of by anchors/layout.
    /// That staleness is why the clip used to only cover a small leftover
    /// region (matching whatever Surface's rect happened to be at the last
    /// time the driver's Awake/OnRectTransformDimensionsChange fired) while
    /// the collider — synced here, every resize — covered the real window.
    /// Remove RectTransformBoundsClipperDriver from this window's Surface and
    /// let this method drive both, so they can't disagree again.
    ///
    /// Z size/center (depth) is left exactly as configured in the Inspector
    /// for both; only X/Y are touched.
    ///
    /// NOTE: this only picks up protruding chrome that is itself a
    /// RectTransform under this window (CalculateRelativeRectTransformBounds
    /// walks RectTransforms, not arbitrary Transforms). If the grab bar or
    /// resize handle are plain world-space objects positioned by script
    /// rather than UI children, they won't be included here and will need
    /// their bounds folded in explicitly instead.
    /// </summary>
    private void SyncRayInteractionCollider()
    {
        Transform surfaceTransform = rayInteractionCollider != null
            ? rayInteractionCollider.transform
            : rayInteractionBoundsClipper?.transform;

        RectTransform surfaceRect = surfaceTransform as RectTransform;
        RectTransform windowRect = transform as RectTransform;
        if (surfaceRect == null || windowRect == null)
            return;

        SnapRaySurfaceToWindow(surfaceRect, windowRect);
        FaceRaySurfaceTowardViewer(surfaceRect);

        // Bounds of every RectTransform under this window, expressed in
        // surfaceRect's local space — i.e. exactly what rayInteractionCollider
        // and rayInteractionBoundsClipper need, already in the right
        // coordinate frame.
        Bounds bounds = RectTransformUtility.CalculateRelativeRectTransformBounds(surfaceRect, windowRect);

        if (rayInteractionCollider != null)
        {
            Vector3 size = rayInteractionCollider.size;
            size.x = bounds.size.x + rayColliderPadding * 2f;
            size.y = bounds.size.y + rayColliderPadding * 2f;
            rayInteractionCollider.size = size;

            Vector3 center = rayInteractionCollider.center;
            center.x = bounds.center.x;
            center.y = bounds.center.y;
            rayInteractionCollider.center = center;

            // Surface has no Rigidbody, so PhysX can lag behind a
            // script-driven size/center change on a static collider until
            // something forces a sync — without this, the ray can test
            // against a half-stale collider for a window that changes size
            // as often as this one does. Cheap, and only runs when the
            // window actually resizes.
            Physics.SyncTransforms();
        }

        if (rayInteractionBoundsClipper != null)
        {
            // Same bounds as the collider above, so the ray-canvas clip
            // region and the physical collider always agree — see the field
            // comment for why this can't be left to
            // RectTransformBoundsClipperDriver.
            Vector3 clipSize = rayInteractionBoundsClipper.Size;
            clipSize.x = bounds.size.x + rayColliderPadding * 2f;
            clipSize.y = bounds.size.y + rayColliderPadding * 2f;
            // A little depth tolerance: the Interaction SDK rejects any hit
            // whose local z falls outside this box, and 0.01 units (~0.02 mm)
            // leaves no room for float rounding once the window is turned.
            clipSize.z = Mathf.Max(clipSize.z, 2f);
            rayInteractionBoundsClipper.Size = clipSize;

            Vector3 clipPosition = rayInteractionBoundsClipper.Position;
            clipPosition.x = bounds.center.x;
            clipPosition.y = bounds.center.y;
            rayInteractionBoundsClipper.Position = clipPosition;
        }
    }

    /// <summary>
    /// Puts the ray interaction object (the Surface's parent,
    /// ISDK_RayCanvasInteraction) back on top of this window.
    ///
    /// In the scene it had been dragged about 19 million units away. The
    /// clip bounds above are measured relative to it, so the pointer area
    /// still lined up, but the Interaction SDK only accepts a ray hit that
    /// lies inside a very thin box measured from that far-away origin.
    /// While the window faced straight ahead the depth part of that check
    /// stayed exact; once WindowGrabMover turns the window toward you, the
    /// huge offset feeds into it, millimetres of float rounding exceed the
    /// box, and every hit on the window is rejected (only the grab bar,
    /// which has its own collider, kept working). With the object on the
    /// window, all the numbers stay small.
    /// </summary>
    private static void SnapRaySurfaceToWindow(RectTransform surfaceRect, RectTransform windowRect)
    {
        RectTransform area = surfaceRect.parent as RectTransform;
        if (area == null || area == windowRect || !area.IsChildOf(windowRect))
            area = null;

        if (area != null)
            SnapToParent(area);
        SnapToParent(surfaceRect);
    }

    /// <summary>
    /// Makes the ray surface's normal point toward the viewer.
    ///
    /// The ray cursor (dot) is drawn a few millimetres along that normal
    /// from the hit point, and it is depth tested. This canvas faces +Z,
    /// away from the viewer, so with Facing = Forward the dot sat 5 mm
    /// BEHIND the window. Normally nothing there writes depth, so it still
    /// showed, but the 360 window view draws a depth-writing portal quad
    /// just in front of the window, which hid the dot completely. Facing
    /// Backward (-Z, toward the viewer) puts the dot in front of everything
    /// on the window. Double-sided stays on, so hits are accepted as before.
    /// </summary>
    private static void FaceRaySurfaceTowardViewer(RectTransform surfaceRect)
    {
        var plane = surfaceRect.GetComponent<Oculus.Interaction.Surfaces.PlaneSurface>();
        if (plane == null)
            return;

        if (plane.Facing != Oculus.Interaction.Surfaces.PlaneSurface.NormalFacing.Backward)
            plane.Facing = Oculus.Interaction.Surfaces.PlaneSurface.NormalFacing.Backward;
        if (!plane.DoubleSided)
            plane.DoubleSided = true;
    }

    private static void SnapToParent(RectTransform rect)
    {
        bool offPlace =
            rect.anchorMin != Vector2.zero || rect.anchorMax != Vector2.one ||
            rect.offsetMin != Vector2.zero || rect.offsetMax != Vector2.zero ||
            Mathf.Abs(rect.localPosition.z) > 0.001f || rect.localRotation != Quaternion.identity;
        if (!offPlace)
            return;

        rect.anchorMin = Vector2.zero;
        rect.anchorMax = Vector2.one;
        rect.pivot = new Vector2(0.5f, 0.5f);
        rect.localRotation = Quaternion.identity;
        rect.offsetMin = Vector2.zero;
        rect.offsetMax = Vector2.zero;
        Vector3 p = rect.localPosition;
        rect.localPosition = new Vector3(p.x, p.y, 0f);
    }

    private void ClearMetadataLabels()
    {
        if (dateTimeText != null)
            dateTimeText.text = string.Empty;

        if (locationText != null)
            locationText.text = string.Empty;
    }

    private static string FormatDateTime(DateTime? dateTime)
    {
        if (dateTime == null)
            return string.Empty;

        // e.g. "12 Aug 2025, 3:45 PM"
        return dateTime.Value.ToString("dd MMM yyyy, h:mm tt", CultureInfo.InvariantCulture);
    }

    private static string FormatLocation(ImmichAsset asset)
    {
        ImmichExifInfo exif = asset?.exifInfo;
        if (exif == null)
            return string.Empty;

        // "City, State"; falls back to Country when State is missing; drops
        // whichever half is absent rather than leaving a dangling comma.
        string primary = string.IsNullOrWhiteSpace(exif.city) ? null : exif.city;
        string secondary = !string.IsNullOrWhiteSpace(exif.state)
            ? exif.state
            : (string.IsNullOrWhiteSpace(exif.country) ? null : exif.country);

        if (primary != null && secondary != null)
            return $"{primary}, {secondary}";

        return primary ?? secondary ?? string.Empty;
    }

    private void CancelLoad()
    {
        if (_loadCancellation == null)
            return;

        _loadCancellation.Cancel();
        _loadCancellation.Dispose();
        _loadCancellation = null;
    }

    private void ReleaseTexture()
    {
        if (_currentTexture == null)
            return;

        Destroy(_currentTexture);
        _currentTexture = null;
    }

  private void OnDestroy()
  {
    CancelLoad();
    ReleaseTexture();
    ReleasePanoramaTexture();
    _loadingBlurGenerator?.Dispose();
    ReleaseVideoTexture();
    ReleaseVideoTempFile();

    if (videoPlayer != null && _videoSubscribed)
    {
      videoPlayer.prepareCompleted -= HandleVideoPrepared;
      videoPlayer.errorReceived -= HandleVideoError;
      videoPlayer.loopPointReached -= HandleVideoLoopPointReached;
      _videoSubscribed = false;
    }
  }
}