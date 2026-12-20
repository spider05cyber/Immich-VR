using System.Collections;
using UnityEngine;

/// <summary>
/// Single shared photo-viewer popup, reused by every tab that shows a
/// RecyclableGridView (Gallery, Search, ...). A tab controller only needs to
/// call Open(asset, itsOwnPanel) when its grid's OnAssetClicked fires; this
/// class owns hiding that panel, dimming the real-world Passthrough behind
/// the viewer (the same effect visionOS's own Photos app has, done here via
/// Meta's OVRPassthroughLayer brightness control rather than a UI overlay —
/// a Canvas scrim only darkens rendered UI, not the camera feed itself), and
/// restoring whichever panel asked for it when the viewer's back button
/// fires. There is exactly one of these in the scene, and exactly one
/// PhotoViewerController beneath it — tabs never get their own.
/// </summary>
public class PhotoViewerPresenter : MonoBehaviour
{
  public static PhotoViewerPresenter Instance { get; private set; }

  [Header("Viewer")]
  [SerializeField] private PhotoViewerController photoViewer;

  [Header("Passthrough dimming")]
  // The OVRPassthroughLayer on the OVRCameraRig (Underlay). Its brightness
  // is animated toward dimmedBrightness while the viewer is open — this
  // darkens the actual camera feed the compositor blends in, not a UI
  // element drawn on top of it.
  [SerializeField] private OVRPassthroughLayer passthroughLayer;
  [SerializeField, Range(-1f, 0f)] private float dimmedBrightness = -0.35f;
  [SerializeField, Min(0f)] private float dimFadeSeconds = 0.15f;
  // Brightness when a spatial photo is fully immersive ("dark behind").
  [SerializeField, Range(-1f, 0f)] private float immersiveBrightness = -1f;

  private GameObject _callerPanel;
  private Coroutine _dimFadeRoutine;
  private float _currentBrightness;

  private void Awake()
  {
    if (Instance != null && Instance != this)
    {
      Destroy(gameObject);
      return;
    }

    Instance = this;

    if (photoViewer != null)
      photoViewer.OnBackRequested += HandleBackRequested;
  }

  private void OnDestroy()
  {
    if (Instance == this)
      Instance = null;

    if (photoViewer != null)
      photoViewer.OnBackRequested -= HandleBackRequested;
  }

  /// <summary>
  /// Opens the viewer over 'asset' and hides 'callerPanel' — the calling
  /// tab's own window — until the back button restores it. Safe to call
  /// from any tab controller (Gallery, Search, ...).
  /// </summary>
  public void Open(ImmichAsset asset, GameObject callerPanel)
  {
    if (photoViewer == null || asset == null)
      return;

    _callerPanel = callerPanel;

    photoViewer.Show(asset);
    SetPanelVisible(callerPanel, false);
    FadePassthroughDim(show: true);
  }

  /// <summary>
  /// Driven every frame by SpatialImmersionController while a spatial photo
  /// grows into (or shrinks out of) the immersive view: 0 = the normal
  /// viewer dim, 1 = fully dark behind the photo. Takes over from any
  /// running open/close fade.
  /// </summary>
  public void SetImmersionDim(float immersion01)
  {
    if (passthroughLayer == null)
      return;

    if (_dimFadeRoutine != null)
    {
      StopCoroutine(_dimFadeRoutine);
      _dimFadeRoutine = null;
    }

    ApplyBrightness(Mathf.Lerp(dimmedBrightness, immersiveBrightness, Mathf.Clamp01(immersion01)));
  }

  private void HandleBackRequested()
  {
    photoViewer?.Hide();
    SetPanelVisible(_callerPanel, true);
    FadePassthroughDim(show: false);
    _callerPanel = null;
  }

  private static void SetPanelVisible(GameObject panel, bool visible)
  {
    if (panel != null)
      panel.SetActive(visible);
  }

  private void FadePassthroughDim(bool show)
  {
    if (passthroughLayer == null)
      return;

    if (_dimFadeRoutine != null)
      StopCoroutine(_dimFadeRoutine);

    _dimFadeRoutine = StartCoroutine(FadePassthroughDimRoutine(show));
  }

  private IEnumerator FadePassthroughDimRoutine(bool show)
  {
    float targetBrightness = show ? dimmedBrightness : 0f;
    float startBrightness = _currentBrightness;

    if (dimFadeSeconds <= 0f)
    {
      ApplyBrightness(targetBrightness);
    }
    else
    {
      float elapsed = 0f;
      while (elapsed < dimFadeSeconds)
      {
        elapsed += Time.deltaTime;
        ApplyBrightness(Mathf.Lerp(startBrightness, targetBrightness, elapsed / dimFadeSeconds));
        yield return null;
      }

      ApplyBrightness(targetBrightness);
    }

    _dimFadeRoutine = null;
  }

  private void ApplyBrightness(float brightness)
  {
    _currentBrightness = brightness;
    // contrast/saturation are left at their default (0 = unchanged) —
    // only brightness moves, per SetBrightnessContrastSaturation's
    // [-1, 1] range where 0 means "leave as-is".
    passthroughLayer.SetBrightnessContrastSaturation(brightness: brightness);
  }
}