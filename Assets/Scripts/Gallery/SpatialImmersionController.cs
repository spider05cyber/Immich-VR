using System;
using System.Collections.Generic;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

/// <summary>
/// Runs the visionOS-style spatial photo experience for the photo viewer.
///
/// Three modes:
/// - Flat: the normal viewer (RawImage in the glass window).
/// - Window: the Spatial button was pressed. The flat photo and the glass
///   background are hidden and replaced by the depth-displaced mesh
///   (SpatialPhotoRenderer) with a soft blurred-colour edge
///   (PeripheralSurroundRenderer). Depth rises from flat to full so the
///   photo visibly "comes to life". Window controls stay visible.
/// - Immersive: a two-hand pinch-and-spread (TwoHandPinchGesture) grows the
///   spatial photo — same depth map, just larger — while the blurred colours
///   spread out and wrap around the front of you, the passthrough goes dark
///   behind, and the window controls fade away. The photo stays fixed in the
///   room. Pinching inward (hands together) shrinks it back to Window mode
///   with the controls returned; the Spatial button then returns to Flat.
///
/// The gesture scrubs the transition live (hands apart = more immersive);
/// on release it settles to whichever end you were closer to, with a
/// commit threshold so a short spread is enough to commit.
///
/// Lives on the SpatialPresenter object (parent of SpatialPhotoRenderer and
/// SurroundRenderer). PhotoViewerController adds it automatically if it's
/// missing and calls Initialize with the viewer window; all other parts are
/// found by name/type, so no scene wiring is required.
/// </summary>
public class SpatialImmersionController : MonoBehaviour
{
    public enum Mode { Flat, Window, Immersive }

    [Header("Parts (found automatically if left empty)")]
    [SerializeField] private SpatialPhotoRenderer photoRenderer;
    [SerializeField] private PeripheralSurroundRenderer surround;
    [SerializeField] private TwoHandPinchGesture pinchGesture;
    [Tooltip("The viewer window's glass background (the Image on Window Viewer). Hidden in spatial modes.")]
    [SerializeField] private Graphic windowBackground;
    [Tooltip("Holds the flat photo, frame and shadow. Hidden in spatial modes.")]
    [SerializeField] private RectTransform displayRoot;
    [Tooltip("Buttons, grab bar and resize handle. Faded out in immersive mode.")]
    [SerializeField] private RectTransform controlsRoot;
    [Tooltip("Location/date labels. Faded out in immersive mode.")]
    [SerializeField] private RectTransform infoRoot;

    [Header("Come to life")]
    [SerializeField, Min(0.05f)] private float depthRiseSeconds = 0.8f;
    [SerializeField, Min(0.05f)] private float depthFallSeconds = 0.4f;

    [Header("Window (3D) look")]
    [Tooltip("Soft blurred edge around the photo in window mode, in photo-widths.")]
    [SerializeField, Min(0.01f)] private float windowSurroundExtent = 0.12f;
    [SerializeField, Min(0f)] private float windowSurroundBend = 0.02f;

    [Header("Immersive look")]
    [Tooltip("How wide the photo should appear when fully immersive, as a horizontal field of view.")]
    [SerializeField, Range(40f, 110f)] private float immersiveFovDegrees = 85f;
    [Tooltip("How far the photo moves away from you as it grows, so near objects in it don't end up in your face.")]
    [SerializeField, Min(0f)] private float immersivePushBackMetres = 0.5f;
    [Tooltip("How far the blurred colours reach past the photo edge when immersive, in photo-widths.")]
    [SerializeField, Min(0.1f)] private float immersiveSurroundExtent = 1.3f;
    [Tooltip("How far the outer rim of the blur curls toward you, as a fraction of your distance to the photo. ~0.9 wraps it around the front of you.")]
    [SerializeField, Range(0f, 1.2f)] private float immersiveRimBendFraction = 0.9f;
    [SerializeField, Min(0.05f)] private float immersionSeconds = 0.6f;
    [Tooltip("Width of the photo's soft edge when fully immersive, in photo heights (window mode uses SpatialPhotoRenderer's Edge Feather). Bigger = the rectangle dissolves further into the blur.")]
    [SerializeField, Range(0.01f, 0.5f)] private float immersiveEdgeFeather = 0.22f;
    [Tooltip("How far in from the edge the depth flattens when fully immersive, in photo heights.")]
    [SerializeField, Range(0.01f, 0.5f)] private float immersiveEdgeTaper = 0.22f;

    [Header("Gesture")]
    [Tooltip("How far apart (metres) you spread your hands for a full transition.")]
    [SerializeField, Min(0.05f)] private float gestureFullDistance = 0.3f;
    [Tooltip("On release, how far through the transition counts as 'commit' (0.3 = 30%).")]
    [SerializeField, Range(0.05f, 0.95f)] private float commitFraction = 0.3f;

    [Header("Expand hint")]
    [Tooltip("Shown in the blur above the photo once it has come to life, so people know they can pinch to expand.")]
    [SerializeField] private bool showExpandHint = true;
    [SerializeField] private string expandHintText = "Pinch with both hands and pull apart to expand";
    [Tooltip("Seconds the hint stays before fading out. 0 = until the gesture starts or the view closes.")]
    [SerializeField, Min(0f)] private float expandHintSeconds = 8f;
    [SerializeField, Min(0f)] private float expandHintDelay = 0.3f;
    [Tooltip("Stop showing the hint for the rest of the session once the person has expanded a photo.")]
    [SerializeField] private bool hideExpandHintOnceUsed = true;
    [Tooltip("Hint text height as a share of the blur band above the photo.")]
    [SerializeField, Range(0.2f, 1f)] private float expandHintBandFill = 0.5f;
    [Tooltip("How far (window units) the hint sits in front of the photo, toward you.")]
    [SerializeField, Min(0f)] private float expandHintDepthOffset = 10f;

    public Mode CurrentMode { get; private set; } = Mode.Flat;
    public bool IsSpatial => CurrentMode != Mode.Flat;
    public event Action<Mode> ModeChanged;

    private CanvasGroup _displayGroup;
    private CanvasGroup _controlsGroup;
    private CanvasGroup _infoGroup;
    private bool _initialized;
    private bool _subscribed;

    private Transform _hintParent;
    private ViewerHint _expandHint;
    private bool _expandHintShownThisEntry;
    private static bool s_expandHintLearned; // true once someone has expanded a photo this session

    // 3D TextMeshPro labels (date/location) drawn through OVROverlayCanvas:
    // a CanvasGroup can't fade those, so they're switched off instead.
    private readonly List<GameObject> _labelObjects = new List<GameObject>();
    private readonly List<bool> _labelWasActive = new List<bool>();
    private bool _labelsHidden;

    private float _depth;              // 0..1 linear progress
    private float _depthTarget;
    private float _immersion;          // 0..1 linear progress
    private float _immersionTarget;
    private float _lastAppliedImmersion = -1f;
    private bool _gestureDriving;
    private float _gestureStartImmersion;
    private bool _exitingToFlat;
    private float _lastDimSent;

    // Captured when the transition into immersive starts from window mode.
    private bool _baseCaptured;
    private Vector3 _baseLocalPosition;
    private Vector3 _baseLocalScale;
    private Vector3 _baseWorldPosition;
    private Vector3 _photoCentre;
    private Vector3 _pushDirection;
    private float _targetScale = 1f;
    private float _rimBendWidths;

    /// <summary>Called by PhotoViewerController with its window root.</summary>
    public void Initialize(Transform window)
    {
        if (photoRenderer == null)
            photoRenderer = GetComponentInChildren<SpatialPhotoRenderer>(true);

        if (surround == null)
            surround = GetComponentInChildren<PeripheralSurroundRenderer>(true);

        if (surround == null)
        {
            Transform surroundObject = transform.Find("SurroundRenderer");
            if (surroundObject != null && surroundObject.GetComponent<MeshRenderer>() != null)
                surround = surroundObject.gameObject.AddComponent<PeripheralSurroundRenderer>();
        }

        if (surround != null && surround.PhotoRect == null && photoRenderer != null)
            surround.SetPhotoRect(photoRenderer.PhotoRect);

        if (pinchGesture == null)
            pinchGesture = GetComponent<TwoHandPinchGesture>();
        if (pinchGesture == null)
            pinchGesture = gameObject.AddComponent<TwoHandPinchGesture>();

        if (window != null)
        {
            if (displayRoot == null) displayRoot = window.Find("Display") as RectTransform;
            if (controlsRoot == null) controlsRoot = window.Find("Controls") as RectTransform;
            if (infoRoot == null) infoRoot = window.Find("Info") as RectTransform;
            if (windowBackground == null) windowBackground = window.GetComponent<Graphic>();
        }

        CollectLabelObjects(infoRoot);
        CollectLabelObjects(controlsRoot);

        if (window != null)
            _hintParent = window;
        else if (_hintParent == null)
            _hintParent = transform.parent;

        _displayGroup = GetOrAddCanvasGroup(displayRoot);
        _controlsGroup = GetOrAddCanvasGroup(controlsRoot);
        _infoGroup = GetOrAddCanvasGroup(infoRoot);

        if (!_subscribed && pinchGesture != null)
        {
            pinchGesture.Began += HandlePinchBegan;
            pinchGesture.Updated += HandlePinchUpdated;
            pinchGesture.Ended += HandlePinchEnded;
            _subscribed = true;
        }

        if (pinchGesture != null)
            pinchGesture.enabled = false;

        if (photoRenderer == null)
            Debug.LogWarning("[SpatialImmersionController] No SpatialPhotoRenderer found under " + name + ".");
        if (surround == null)
            Debug.LogWarning("[SpatialImmersionController] No surround renderer found; spatial photos will have hard edges.");

        _initialized = true;
    }

    private void OnDestroy()
    {
        if (_expandHint != null)
            Destroy(_expandHint.gameObject);

        if (_subscribed && pinchGesture != null)
        {
            pinchGesture.Began -= HandlePinchBegan;
            pinchGesture.Updated -= HandlePinchUpdated;
            pinchGesture.Ended -= HandlePinchEnded;
        }
    }

    /// <summary>
    /// Switches from the flat photo to the 3D window view and animates the
    /// depth in. Returns false if the spatial view couldn't be built.
    /// </summary>
    public bool EnterSpatial(Texture2D colorTexture, Texture2D depthTexture, string assetKey)
    {
        if (!_initialized)
            Initialize(null);

        if (photoRenderer == null || colorTexture == null || depthTexture == null)
            return false;

        ResetImmediate();

        bool surroundBuilt = surround != null && surround.Build(colorTexture, assetKey);
        if (surroundBuilt)
        {
            surround.SetShape(windowSurroundExtent, windowSurroundBend);
            surround.SetOpacity(0f);
        }

        photoRenderer.AutoFitToRect = true;
        photoRenderer.SetDepthAmount(0f);

        if (!photoRenderer.Show(colorTexture, depthTexture, surroundBuilt ? surround.BlurredTexture : null))
        {
            surround?.Clear();
            return false;
        }

        _depth = 0f;
        _depthTarget = 1f;
        _immersion = 0f;
        _immersionTarget = 0f;
        _lastAppliedImmersion = -1f;
        _exitingToFlat = false;

        SetFlatPhotoVisible(false);
        SetMode(Mode.Window);

        if (pinchGesture != null)
            pinchGesture.enabled = true;

        return true;
    }

    /// <summary>Animates back to the flat photo (depth falls, then the flat view returns).</summary>
    public void ExitToFlat()
    {
        if (CurrentMode == Mode.Flat || _exitingToFlat)
            return;

        _exitingToFlat = true;
        _gestureDriving = false;
        _immersionTarget = 0f;
        _depthTarget = 0f;
        _expandHint?.Hide();

        if (pinchGesture != null)
            pinchGesture.enabled = false;
    }

    /// <summary>Instantly returns to the flat view. Use when the photo changes or the viewer closes.</summary>
    public void ResetImmediate()
    {
        _expandHint?.HideImmediate();
        _expandHintShownThisEntry = false;
        _gestureDriving = false;
        _exitingToFlat = false;
        _depth = _depthTarget = 0f;
        _immersion = _immersionTarget = 0f;
        _lastAppliedImmersion = -1f;

        if (pinchGesture != null)
            pinchGesture.enabled = false;

        RestoreBaseTransform();

        if (photoRenderer != null)
        {
            photoRenderer.Clear();
            photoRenderer.AutoFitToRect = true;
        }

        surround?.Clear();

        SetGroup(_controlsGroup, 1f, true);
        SetGroup(_infoGroup, 1f, true);
        SetLabelsHidden(false);
        SetFlatPhotoVisible(true);
        SendDim(0f);

        if (CurrentMode != Mode.Flat)
            SetMode(Mode.Flat);
    }

    private void Update()
    {
        if (CurrentMode == Mode.Flat)
            return;

        float dt = Time.deltaTime;

        // Depth: rise when entering, fall when exiting.
        float depthSeconds = _depthTarget > _depth ? depthRiseSeconds : depthFallSeconds;
        _depth = Mathf.MoveTowards(_depth, _depthTarget, dt / depthSeconds);
        float depthEased = Mathf.SmoothStep(0f, 1f, _depth);
        photoRenderer?.SetDepthAmount(depthEased);
        surround?.SetOpacity(depthEased);

        // Immersion: the gesture drives it directly; otherwise settle to target.
        if (!_gestureDriving)
            _immersion = Mathf.MoveTowards(_immersion, _immersionTarget, dt / immersionSeconds);

        ApplyImmersion(_immersion);

        if (_exitingToFlat)
        {
            if (_immersion <= 0f && _depth <= 0f)
                FinishExitToFlat();
            return;
        }

        if (!_gestureDriving)
        {
            if (_immersion >= 1f && CurrentMode != Mode.Immersive)
            {
                SetMode(Mode.Immersive);
                if (hideExpandHintOnceUsed)
                    s_expandHintLearned = true;
            }
            else if (_immersion <= 0f && CurrentMode == Mode.Immersive)
            {
                SetMode(Mode.Window);
            }
        }

        // Once the photo has fully come to life in the window, offer the hint
        // (once per time the spatial view is opened).
        if (CurrentMode == Mode.Window && !_expandHintShownThisEntry &&
            _depth >= 1f && _immersion <= 0f && !_gestureDriving)
        {
            _expandHintShownThisEntry = true;
            ShowExpandHint();
        }
    }

    private void ShowExpandHint()
    {
        if (!showExpandHint || (hideExpandHintOnceUsed && s_expandHintLearned) ||
            pinchGesture == null || photoRenderer == null || photoRenderer.PhotoRect == null)
            return;

        if (_hintParent == null)
            _hintParent = photoRenderer.PhotoRect.parent;
        if (_expandHint == null)
            _expandHint = ViewerHint.Create(_hintParent, "ExpandHint");

        _expandHint.Show(expandHintText, LayoutExpandHint, expandHintDelay, expandHintSeconds);
    }

    // Centred in the band of blur just above the photo's top edge.
    private ViewerHint.Layout? LayoutExpandHint()
    {
        RectTransform rect = photoRenderer != null ? photoRenderer.PhotoRect : null;
        if (!ViewerHint.TryGetRectIn(_hintParent, rect, out Rect photo, out float z))
            return null;

        float band = windowSurroundExtent * photo.width;
        return new ViewerHint.Layout
        {
            Centre = new Vector3(photo.center.x, photo.yMax + band * 0.5f, z - expandHintDepthOffset),
            Size = new Vector2(photo.width * 0.92f, band * expandHintBandFill)
        };
    }

    private void FinishExitToFlat()
    {
        _exitingToFlat = false;
        RestoreBaseTransform();
        photoRenderer?.Clear();
        surround?.Clear();
        SetFlatPhotoVisible(true);
        SetMode(Mode.Flat);
    }

    private void ApplyImmersion(float t)
    {
        if (Mathf.Approximately(t, _lastAppliedImmersion))
            return;
        _lastAppliedImmersion = t;

        float e = Mathf.SmoothStep(0f, 1f, t);

        if (e <= 0f)
        {
            RestoreBaseTransform();
            if (photoRenderer != null)
                photoRenderer.AutoFitToRect = true;
            surround?.SetShape(windowSurroundExtent, windowSurroundBend);
            if (photoRenderer != null)
                photoRenderer.SetEdges(photoRenderer.EdgeFeather, photoRenderer.EdgeTaper);
            SetGroup(_controlsGroup, 1f, true);
            SetGroup(_infoGroup, 1f, true);
            SetLabelsHidden(false);
            SendDim(0f);
            return;
        }

        if (!_baseCaptured)
            CaptureBaseTransform();

        // Same depth map, just larger: scale the whole presenter (photo mesh
        // + surround) around the photo's centre, pushed slightly away.
        if (photoRenderer != null)
        {
            photoRenderer.AutoFitToRect = false;
            photoRenderer.SetEdges(
                Mathf.Lerp(photoRenderer.EdgeFeather, immersiveEdgeFeather, e),
                Mathf.Lerp(photoRenderer.EdgeTaper, immersiveEdgeTaper, e));
        }

        float scale = Mathf.Lerp(1f, _targetScale, e);
        transform.localScale = _baseLocalScale * scale;
        Vector3 centre = _photoCentre + _pushDirection * (immersivePushBackMetres * e);
        transform.position = centre - (_photoCentre - _baseWorldPosition) * scale;

        surround?.SetShape(
            Mathf.Lerp(windowSurroundExtent, immersiveSurroundExtent, e),
            Mathf.Lerp(windowSurroundBend, _rimBendWidths, e));

        // The hint has done its job as soon as the photo starts to grow.
        _expandHint?.Hide();

        // Controls fade out over the first half of the transition.
        float uiAlpha = 1f - Mathf.Clamp01(e * 2f);
        bool uiUsable = e < 0.05f;
        SetGroup(_controlsGroup, uiAlpha, uiUsable);
        SetGroup(_infoGroup, uiAlpha, uiUsable);
        SetLabelsHidden(e > 0.02f);

        SendDim(e);
    }

    private void CaptureBaseTransform()
    {
        _baseLocalPosition = transform.localPosition;
        _baseLocalScale = transform.localScale;
        _baseWorldPosition = transform.position;

        RectTransform rect = photoRenderer != null ? photoRenderer.PhotoRect : null;
        float photoWidthWorld = 0.5f;
        if (rect != null)
        {
            var corners = new Vector3[4];
            rect.GetWorldCorners(corners);
            _photoCentre = (corners[0] + corners[2]) * 0.5f;
            photoWidthWorld = Mathf.Max(0.01f, Vector3.Distance(corners[0], corners[3]));
        }
        else
        {
            _photoCentre = transform.position;
        }

        Camera head = Camera.main;
        Vector3 toPhoto = head != null ? _photoCentre - head.transform.position : transform.forward;
        float distance = Mathf.Max(0.3f, toPhoto.magnitude);
        _pushDirection = toPhoto.sqrMagnitude > 1e-6f ? toPhoto.normalized : transform.forward;

        float targetDistance = distance + immersivePushBackMetres;
        float targetWidth = 2f * targetDistance * Mathf.Tan(immersiveFovDegrees * 0.5f * Mathf.Deg2Rad);
        _targetScale = Mathf.Max(1f, targetWidth / photoWidthWorld);

        // Bend is given in (scaled) photo-widths; aim the outer rim at about
        // immersiveRimBendFraction of the way back toward your head.
        _rimBendWidths = immersiveRimBendFraction * targetDistance / (photoWidthWorld * _targetScale);

        _baseCaptured = true;
    }

    private void RestoreBaseTransform()
    {
        if (!_baseCaptured)
            return;

        transform.localPosition = _baseLocalPosition;
        transform.localScale = _baseLocalScale;
        _baseCaptured = false;
    }

    private void HandlePinchBegan()
    {
        // Only once the photo has fully come to life, and not while leaving.
        if (CurrentMode == Mode.Flat || _exitingToFlat || _depth < 0.99f)
            return;

        _gestureDriving = true;
        _gestureStartImmersion = _immersion;
        _expandHint?.Hide();
    }

    private void HandlePinchUpdated(float deltaMetres)
    {
        if (!_gestureDriving)
            return;

        _immersion = Mathf.Clamp01(_gestureStartImmersion + deltaMetres / gestureFullDistance);
    }

    private void HandlePinchEnded(float deltaMetres)
    {
        if (!_gestureDriving)
            return;

        _gestureDriving = false;

        if (_gestureStartImmersion < 0.5f)
            _immersionTarget = _immersion > commitFraction ? 1f : 0f;        // started in window: spread to go in
        else
            _immersionTarget = _immersion < 1f - commitFraction ? 0f : 1f;   // started immersive: pinch in to come out
    }

    private void SetFlatPhotoVisible(bool visible)
    {
        if (_displayGroup != null)
        {
            _displayGroup.alpha = visible ? 1f : 0f;
            _displayGroup.blocksRaycasts = visible;
        }

        if (windowBackground != null)
            windowBackground.enabled = visible;
    }

    private void SendDim(float value01)
    {
        if (Mathf.Abs(value01 - _lastDimSent) < 0.001f)
            return;

        _lastDimSent = value01;
        PhotoViewerPresenter.Instance?.SetImmersionDim(value01);
    }

    private void SetMode(Mode mode)
    {
        CurrentMode = mode;
        ModeChanged?.Invoke(mode);
    }

    private void CollectLabelObjects(Transform root)
    {
        if (root == null)
            return;

        foreach (TextMeshPro label in root.GetComponentsInChildren<TextMeshPro>(true))
        {
            if (label != null && !_labelObjects.Contains(label.gameObject))
                _labelObjects.Add(label.gameObject);
        }
    }

    private void SetLabelsHidden(bool hidden)
    {
        if (hidden == _labelsHidden)
            return;
        _labelsHidden = hidden;

        if (hidden)
        {
            _labelWasActive.Clear();
            foreach (GameObject label in _labelObjects)
            {
                _labelWasActive.Add(label != null && label.activeSelf);
                if (label != null)
                    label.SetActive(false);
            }
        }
        else
        {
            for (int i = 0; i < _labelObjects.Count; i++)
            {
                GameObject label = _labelObjects[i];
                bool wasActive = i < _labelWasActive.Count ? _labelWasActive[i] : true;
                if (label != null)
                    label.SetActive(wasActive);
            }
        }
    }

    private static CanvasGroup GetOrAddCanvasGroup(RectTransform target)
    {
        if (target == null)
            return null;

        CanvasGroup group = target.GetComponent<CanvasGroup>();
        if (group == null)
            group = target.gameObject.AddComponent<CanvasGroup>();
        return group;
    }

    private static void SetGroup(CanvasGroup group, float alpha, bool usable)
    {
        if (group == null)
            return;

        group.alpha = alpha;
        group.interactable = usable;
        group.blocksRaycasts = usable;
    }
}
