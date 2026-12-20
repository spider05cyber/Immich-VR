using System;
using System.Collections.Generic;
using TMPro;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;

/// <summary>
/// Runs the viewer for 360 (equirectangular) photos.
///
/// - Window mode: the viewer window shows the panorama (PanoramaRenderer)
///   instead of the stretched flat image, with the window's rounded corners.
///   The view holds still as you move your head; drag left/right on the
///   photo to spin the panorama around (horizon stays level), with a little
///   coasting after you let go. The Immersive button replaces Spatial.
/// - Immersive mode: the Immersive button, or a two-hand pinch-and-spread
///   (TwoHandPinchGesture), opens the window out into a full sphere around
///   you: a soft-edged circle grows from the window's size until it wraps
///   all around, while the room goes dark and the window's controls and
///   labels fade away. The panorama stays fixed in the room.
///   The Immersive button stays visible and clickable (so you can always get
///   out, with or without hand tracking); pinching inward also comes back.
///
/// The gesture scrubs the transition live; on release it settles to the end
/// you were closer to (with a commit threshold), like the spatial photo view.
///
/// Added automatically by PhotoViewerController; finds the window parts by
/// name (Display, Controls, Info) and needs no scene wiring.
/// </summary>
public class Pano360ViewController : MonoBehaviour
{
    public enum Mode { Hidden, Window, Immersive }

    [Header("Transition")]
    [SerializeField, Min(0.05f)] private float immersionSeconds = 0.9f;
    [Tooltip("How far apart (metres) you spread your hands for a full transition.")]
    [SerializeField, Min(0.05f)] private float gestureFullDistance = 0.3f;
    [Tooltip("On release, how far through the transition counts as 'commit' (0.3 = 30%).")]
    [SerializeField, Range(0.05f, 0.95f)] private float commitFraction = 0.3f;

    [Header("Spin (drag in the window)")]
    [Tooltip("1 = the panorama follows your drag exactly; higher spins further per drag.")]
    [SerializeField, Range(0.25f, 4f)] private float dragSensitivity = 1f;
    [Tooltip("How quickly the spin coasts to a stop after you let go. Higher = stops sooner; 0 = no coasting.")]
    [SerializeField, Min(0f)] private float spinDamping = 4f;

    [Header("Spin hint")]
    [Tooltip("Shown along the top of the window so people know they can drag to spin.")]
    [SerializeField] private bool showSpinHint = true;
    [SerializeField] private string spinHintText = "Drag left or right to spin";
    [Tooltip("Seconds the hint stays before fading out. 0 = until the first drag.")]
    [SerializeField, Min(0f)] private float spinHintSeconds = 6f;
    [SerializeField, Min(0f)] private float spinHintDelay = 0.6f;
    [Tooltip("Stop showing the hint for the rest of the session once the person has spun a panorama.")]
    [SerializeField] private bool hideSpinHintOnceUsed = true;
    [Tooltip("Hint text height (window units) when it can't be matched to the top buttons.")]
    [SerializeField, Min(8f)] private float spinHintHeight = 26f;
    [Tooltip("How far (window units) the hint sits in front of the window, toward you.")]
    [SerializeField, Min(0f)] private float spinHintDepthOffset = 10f;

    public Mode CurrentMode { get; private set; } = Mode.Hidden;
    public event Action<Mode> ModeChanged;

    private PanoramaRenderer _renderer;
    private TwoHandPinchGesture _gesture;
    private Button _immersiveButton;
    private CanvasGroup _immersiveButtonGroup;
    private Graphic _windowBackground;
    private CanvasGroup _displayGroup;
    private CanvasGroup _controlsGroup;
    private CanvasGroup _infoGroup;
    private readonly List<GameObject> _labelObjects = new List<GameObject>();
    private readonly List<bool> _labelWasActive = new List<bool>();
    private bool _labelsHidden;
    private bool _initialized;

    private float _immersion;          // 0..1 linear progress
    private float _immersionTarget;
    private float _lastApplied = -1f;
    private bool _gestureDriving;
    private float _gestureStartImmersion;
    private float _startConeAngle;
    private float _lastDimSent;

    private Transform _window;
    private RectTransform _controlsRoot;
    private ViewerHint _spinHint;
    private readonly List<RectTransform> _topButtons = new List<RectTransform>();
    private static bool s_spinHintLearned; // true once someone has spun a panorama this session

    private RawImage _photoImage;
    private Color _photoImageColor = Color.white;
    private PanoramaDragSurface _dragSurface;
    private float _spinVelocity;   // degrees per second, after a drag
    private bool _dragging;

    /// <summary>Called by PhotoViewerController with its window root and Immersive button.</summary>
    public void Initialize(Transform window, Button immersiveButton)
    {
        if (_initialized)
            return;

        // The renderer and its gesture live on their own child object,
        // separate from the spatial photo's gesture (on SpatialPresenter).
        // Uses a "Pano360" child (or any child PanoramaRenderer) placed in the
        // scene, so its settings can be edited and saved; otherwise creates one.
        _renderer = GetComponentInChildren<PanoramaRenderer>(true);
        GameObject holder;
        if (_renderer != null)
        {
            holder = _renderer.gameObject;
        }
        else
        {
            Transform existing = transform.Find("Pano360");
            holder = existing != null ? existing.gameObject : new GameObject("Pano360");
            if (existing == null)
                holder.transform.SetParent(transform, false);
            _renderer = holder.AddComponent<PanoramaRenderer>();
        }

        // Only the gesture on the same object — not the spatial photo's.
        _gesture = holder.GetComponent<TwoHandPinchGesture>();
        if (_gesture == null)
            _gesture = holder.AddComponent<TwoHandPinchGesture>();
        _gesture.enabled = false;
        _gesture.Began += HandlePinchBegan;
        _gesture.Updated += HandlePinchUpdated;
        _gesture.Ended += HandlePinchEnded;

        _immersiveButton = immersiveButton;
        if (_immersiveButton != null)
        {
            _immersiveButton.onClick.AddListener(ToggleImmersive);
            _immersiveButtonGroup = GetOrAddCanvasGroup(_immersiveButton.transform);
        }

        _window = window;
        if (window != null)
        {
            _controlsRoot = window.Find("Controls") as RectTransform;
            _windowBackground = window.GetComponent<Graphic>();
            _displayGroup = GetOrAddCanvasGroup(window.Find("Display"));
            _controlsGroup = GetOrAddCanvasGroup(window.Find("Controls"));
            _infoGroup = GetOrAddCanvasGroup(window.Find("Info"));

            Transform info = window.Find("Info");
            if (info != null)
            {
                foreach (TextMeshPro label in info.GetComponentsInChildren<TextMeshPro>(true))
                    _labelObjects.Add(label.gameObject);
            }
        }

        SetImmersiveButtonVisible(false);
        _initialized = true;
    }

    private void OnDestroy()
    {
        if (_spinHint != null)
            Destroy(_spinHint.gameObject);

        if (_gesture != null)
        {
            _gesture.Began -= HandlePinchBegan;
            _gesture.Updated -= HandlePinchUpdated;
            _gesture.Ended -= HandlePinchEnded;
        }

        if (_immersiveButton != null)
            _immersiveButton.onClick.RemoveListener(ToggleImmersive);
    }

    /// <summary>
    /// Shows the panorama in the viewer window and offers the Immersive
    /// button. photoImage is the viewer's photo RawImage: it's kept enabled
    /// but fully transparent, so it still catches drags for spinning.
    /// </summary>
    public bool ShowWindow(Texture panorama, RawImage photoImage)
    {
        ResetImmediate();

        if (_renderer == null || photoImage == null || !_renderer.Show(panorama, photoImage.rectTransform))
            return false;

        _photoImage = photoImage;
        _photoImageColor = photoImage.color;
        photoImage.texture = null;
        photoImage.color = new Color(_photoImageColor.r, _photoImageColor.g, _photoImageColor.b, 0f);
        photoImage.raycastTarget = true;
        photoImage.enabled = true;

        if (_dragSurface == null)
            _dragSurface = photoImage.GetComponent<PanoramaDragSurface>();
        if (_dragSurface == null)
            _dragSurface = photoImage.gameObject.AddComponent<PanoramaDragSurface>();
        _dragSurface.Owner = this;
        _dragSurface.enabled = true;
        _spinVelocity = 0f;
        _dragging = false;

        _immersion = _immersionTarget = 0f;
        _lastApplied = -1f;
        SetImmersiveButtonVisible(true);
        _gesture.enabled = true;
        SetMode(Mode.Window);
        ShowSpinHint();
        return true;
    }

    private void ShowSpinHint()
    {
        if (!showSpinHint || (hideSpinHintOnceUsed && s_spinHintLearned) || _photoImage == null)
            return;

        Transform parent = _window != null ? _window : _photoImage.rectTransform.parent;
        if (_spinHint == null)
            _spinHint = ViewerHint.Create(parent, "SpinHint");

        // Buttons in the top strip of the window, so the hint fits between them.
        _topButtons.Clear();
        if (_controlsRoot != null)
        {
            foreach (Button button in _controlsRoot.GetComponentsInChildren<Button>(true))
                _topButtons.Add((RectTransform)button.transform);
        }

        _spinHint.Show(spinHintText, LayoutSpinHint, spinHintDelay, spinHintSeconds);
    }

    // Along the top of the window: on the same row as the top buttons and
    // between them if there's room, otherwise just under the top edge.
    private ViewerHint.Layout? LayoutSpinHint()
    {
        Transform space = _spinHint != null ? _spinHint.transform.parent : null;
        RectTransform area = _photoImage != null ? _photoImage.rectTransform : null;
        if (!ViewerHint.TryGetRectIn(space, area, out Rect window, out float z))
            return null;

        const float margin = 12f;
        float left = window.xMin + margin;
        float right = window.xMax - margin;
        float rowY = 0f;
        float rowHeight = 0f;
        int rowCount = 0;
        float topStrip = window.yMax - window.height * 0.25f;

        foreach (RectTransform button in _topButtons)
        {
            if (button == null || !button.gameObject.activeInHierarchy)
                continue;
            if (!ViewerHint.TryGetRectIn(space, button, out Rect b, out _))
                continue;
            if (b.center.y < topStrip || b.center.y > window.yMax)
                continue; // not in the window's top strip

            if (b.center.x < window.center.x)
                left = Mathf.Max(left, b.xMax + margin);
            else
                right = Mathf.Min(right, b.xMin - margin);

            rowY += b.center.y;
            rowHeight += b.height;
            rowCount++;
        }

        float height = spinHintHeight;
        float centreY = window.yMax - margin - height * 0.5f;
        if (rowCount > 0)
        {
            centreY = rowY / rowCount;
            height = Mathf.Min(spinHintHeight, rowHeight / rowCount * 0.7f);
        }

        float width = right - left;
        if (width < window.width * 0.3f)
        {
            // Not enough room between the buttons: sit just below them.
            left = window.xMin + margin;
            right = window.xMax - margin;
            width = right - left;
            if (rowCount > 0)
                centreY -= height * 1.6f;
        }

        return new ViewerHint.Layout
        {
            Centre = new Vector3((left + right) * 0.5f, centreY, z - spinHintDepthOffset),
            Size = new Vector2(width, height)
        };
    }

    /// <summary>Immersive button: opens the window out into the sphere, or back.</summary>
    public void ToggleImmersive()
    {
        if (CurrentMode == Mode.Hidden)
            return;

        _gestureDriving = false;
        _immersionTarget = _immersionTarget >= 0.5f ? 0f : 1f;
    }

    /// <summary>Instantly returns to nothing shown. Use when the photo changes or the viewer closes.</summary>
    public void ResetImmediate()
    {
        _spinHint?.HideImmediate();
        _gestureDriving = false;
        _immersion = _immersionTarget = 0f;
        _lastApplied = -1f;

        if (_gesture != null)
            _gesture.enabled = false;

        _renderer?.Hide();
        _renderer?.LockOrientation(false);

        if (_dragSurface != null)
            _dragSurface.enabled = false;
        _spinVelocity = 0f;
        _dragging = false;

        if (_photoImage != null)
        {
            _photoImage.color = _photoImageColor;
            _photoImage = null;
        }

        SetGroup(_controlsGroup, 1f, true);
        SetGroup(_infoGroup, 1f, true);
        SetGroup(_displayGroup, 1f, true);
        if (_windowBackground != null)
            _windowBackground.enabled = true;
        SetLabelsHidden(false);
        SetImmersiveButtonVisible(false);
        SendDim(0f);

        if (CurrentMode != Mode.Hidden)
            SetMode(Mode.Hidden);
    }

    private void Update()
    {
        if (CurrentMode == Mode.Hidden)
            return;

        if (!_gestureDriving)
            _immersion = Mathf.MoveTowards(_immersion, _immersionTarget, Time.deltaTime / immersionSeconds);

        // Coast after a drag, slowing to a stop.
        if (!_dragging && Mathf.Abs(_spinVelocity) > 0.5f)
        {
            _renderer.Yaw += _spinVelocity * Time.deltaTime;
            _spinVelocity *= Mathf.Exp(-spinDamping * Time.deltaTime);
        }
        else if (!_dragging)
        {
            _spinVelocity = 0f;
        }

        ApplyImmersion(_immersion);

        if (!_gestureDriving)
        {
            if (_immersion >= 1f && CurrentMode != Mode.Immersive)
                SetMode(Mode.Immersive);
            else if (_immersion <= 0f && CurrentMode == Mode.Immersive)
                SetMode(Mode.Window);
        }
    }

    private void ApplyImmersion(float t)
    {
        if (Mathf.Approximately(t, _lastApplied))
            return;

        bool leavingWindow = _lastApplied <= 0f && t > 0f;
        _lastApplied = t;

        float e = Mathf.SmoothStep(0f, 1f, t);

        // Viewpoint glides from the window's fixed eye to your head.
        _renderer.OriginBlend = e;

        if (e <= 0f)
        {
            _renderer.LockOrientation(false);
            _renderer.SetReveal(0f, 0f);
            SetGroup(_controlsGroup, 1f, true);
            SetGroup(_infoGroup, 1f, true);
            SetGroup(_displayGroup, 1f, true);
            if (_windowBackground != null)
                _windowBackground.enabled = true;
            SetLabelsHidden(false);
            SetImmersiveButtonIgnoresFade(false);
            SendDim(0f);
            return;
        }

        _spinHint?.Hide();

        if (leavingWindow)
        {
            // Freeze the panorama's facing and start the reveal circle just
            // inside the window, so it opens out from exactly where you were looking.
            _renderer.LockOrientation(true);
            _startConeAngle = Mathf.Max(0.01f, _renderer.WindowEdgeAngle - _renderer.FeatherRadians);
        }

        // Grow the circle past straight behind you (PI) plus its soft edge.
        float endConeAngle = Mathf.PI + _renderer.FeatherRadians;
        _renderer.SetReveal(e, Mathf.Lerp(_startConeAngle, endConeAngle, e));

        // Window chrome fades over the first half; the Immersive button stays.
        float uiAlpha = 1f - Mathf.Clamp01(e * 2f);
        bool uiUsable = e < 0.05f;
        SetGroup(_controlsGroup, uiAlpha, uiUsable);
        SetGroup(_infoGroup, uiAlpha, uiUsable);
        SetGroup(_displayGroup, uiAlpha, uiUsable);
        if (_windowBackground != null)
            _windowBackground.enabled = e < 0.5f;
        SetLabelsHidden(e > 0.02f);
        SetImmersiveButtonIgnoresFade(true);

        SendDim(e);
    }

    // Called by PanoramaDragSurface. deltaFraction = horizontal drag as a
    // fraction of the window width (right = positive).
    internal void HandleDragBegin()
    {
        _dragging = true;
        _spinVelocity = 0f;
        _spinHint?.Hide();
        if (hideSpinHintOnceUsed)
            s_spinHintLearned = true;
    }

    internal void HandleDrag(float deltaFraction)
    {
        if (CurrentMode == Mode.Hidden || _renderer == null)
            return;

        // Dragging right turns your view to the right (the picture moves left).
        float deltaYaw = deltaFraction * _renderer.WindowFovDegrees * dragSensitivity;
        _renderer.Yaw += deltaYaw;

        float dt = Mathf.Max(Time.unscaledDeltaTime, 1e-3f);
        _spinVelocity = Mathf.Lerp(_spinVelocity, deltaYaw / dt, 0.5f);
    }

    internal void HandleDragEnd()
    {
        _dragging = false;
        if (spinDamping <= 0f)
            _spinVelocity = 0f;
    }

    private void HandlePinchBegan()
    {
        if (CurrentMode == Mode.Hidden)
            return;

        _gestureDriving = true;
        _gestureStartImmersion = _immersion;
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
            _immersionTarget = _immersion > commitFraction ? 1f : 0f;        // spread to go in
        else
            _immersionTarget = _immersion < 1f - commitFraction ? 0f : 1f;   // pinch in to come out
    }

    private void SetImmersiveButtonVisible(bool visible)
    {
        if (_immersiveButton != null)
            _immersiveButton.gameObject.SetActive(visible);
        SetImmersiveButtonIgnoresFade(false);
    }

    // While immersive, the Immersive button ignores the Controls fade so it
    // stays visible and clickable as the way out.
    private void SetImmersiveButtonIgnoresFade(bool ignore)
    {
        if (_immersiveButtonGroup == null)
            return;

        _immersiveButtonGroup.ignoreParentGroups = ignore;
        _immersiveButtonGroup.alpha = 1f;
        _immersiveButtonGroup.interactable = true;
        _immersiveButtonGroup.blocksRaycasts = true;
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
                if (_labelObjects[i] != null)
                    _labelObjects[i].SetActive(i < _labelWasActive.Count ? _labelWasActive[i] : true);
            }
        }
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

    private static CanvasGroup GetOrAddCanvasGroup(Transform target)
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

/// <summary>
/// Added to the viewer's (transparent) photo image while a 360 photo is shown:
/// turns horizontal drags across the window into panorama spin. Works with
/// the Interaction SDK ray pointer like any UI drag (e.g. ScrollRect).
/// </summary>
public class PanoramaDragSurface : MonoBehaviour,
    IInitializePotentialDragHandler, IBeginDragHandler, IDragHandler, IEndDragHandler
{
    internal Pano360ViewController Owner;

    private RectTransform _rect;
    private bool _hasLast;
    private float _lastX;

    private void Awake() => _rect = transform as RectTransform;

    public void OnInitializePotentialDrag(PointerEventData eventData)
    {
        // Start spinning immediately rather than after the drag threshold.
        eventData.useDragThreshold = false;
    }

    public void OnBeginDrag(PointerEventData eventData)
    {
        if (!enabled || Owner == null)
            return;

        _hasLast = TryGetLocalX(eventData, out _lastX);
        Owner.HandleDragBegin();
    }

    public void OnDrag(PointerEventData eventData)
    {
        if (!enabled || Owner == null || !TryGetLocalX(eventData, out float x))
            return;

        if (_hasLast && _rect.rect.width > 0f)
            Owner.HandleDrag((x - _lastX) / _rect.rect.width);

        _lastX = x;
        _hasLast = true;
    }

    public void OnEndDrag(PointerEventData eventData)
    {
        _hasLast = false;
        if (Owner != null)
            Owner.HandleDragEnd();
    }

    // Horizontal pointer position in this rect's local units. Prefers the
    // ray's actual hit point (reliable with world-space canvases), falling
    // back to the screen position if the ray has slid off the window.
    private bool TryGetLocalX(PointerEventData eventData, out float x)
    {
        x = 0f;
        if (_rect == null)
            return false;

        RaycastResult hit = eventData.pointerCurrentRaycast;
        if (hit.gameObject != null)
        {
            x = _rect.InverseTransformPoint(hit.worldPosition).x;
            return true;
        }

        Camera cam = eventData.pressEventCamera != null ? eventData.pressEventCamera : eventData.enterEventCamera;
        if (cam != null && RectTransformUtility.ScreenPointToLocalPointInRectangle(_rect, eventData.position, cam, out Vector2 local))
        {
            x = local.x;
            return true;
        }

        return false;
    }
}
