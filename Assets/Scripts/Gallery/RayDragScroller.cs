using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;

/// <summary>
/// Replaces ScrollRect's own drag for controller-ray and hand-ray input.
///
/// ScrollRect moves the content exactly as far as the ray's hit point moves
/// across the window. In VR that makes scrolling depend on things that
/// should not matter: a window that is further away, or scaled up with the
/// resizer, needs a different hand movement for the same scroll.
///
/// This component measures the drag as an ANGLE seen from the headset
/// instead, and scrolls a fixed number of content units per degree. The
/// same hand movement then scrolls the same amount whatever the window's
/// distance or size. On release it hands its own measured speed to the
/// ScrollRect, so ScrollRect's inertia and elastic edges still apply.
///
/// It must sit on a GameObject between the cells and the ScrollRect (the
/// Viewport): Unity sends a drag to the nearest handler above the object
/// under the pointer, so ScrollRect never sees the drag. RecyclableGridView
/// adds and configures it at runtime.
/// </summary>
[DisallowMultipleComponent]
public class RayDragScroller : MonoBehaviour,
    IInitializePotentialDragHandler, IBeginDragHandler, IDragHandler, IEndDragHandler
{
    [Tooltip("Content units scrolled per degree of ray movement. Higher is faster.")]
    [SerializeField, Min(1f)] private float unitsPerDegree = 22f;
    [Tooltip("Multiplies the release speed, so flicks carry further.")]
    [SerializeField, Min(0f)] private float flingMultiplier = 1.0f;
    [Tooltip("Release speeds below this (units per second) stop dead instead of drifting.")]
    [SerializeField, Min(0f)] private float minFlingSpeed = 150f;
    [Tooltip("Upper limit on release speed, in units per second.")]
    [SerializeField, Min(0f)] private float maxFlingSpeed = 12000f;
    [Tooltip("How quickly the measured speed follows the hand (per second). Higher reacts faster, lower is smoother.")]
    [SerializeField, Min(1f)] private float velocitySmoothing = 18f;

    private ScrollRect _scrollRect;
    private RectTransform _planeRect;
    private PointerEventData _dragEvent;
    private bool _dragging;
    private float _lastElevation;
    private float _velocity;

    public bool IsDragging => _dragging;

    public void Configure(ScrollRect scrollRect, float unitsPerDegreeValue, float flingMultiplierValue)
    {
        _scrollRect = scrollRect;
        unitsPerDegree = Mathf.Max(1f, unitsPerDegreeValue);
        flingMultiplier = Mathf.Max(0f, flingMultiplierValue);
    }

    private void Awake()
    {
        _planeRect = transform as RectTransform;
        if (_scrollRect == null)
            _scrollRect = GetComponentInParent<ScrollRect>();

        // Empty space between cells must also start a drag here. The
        // Viewport only has a RectMask2D, so give it an invisible raycast
        // target. cullTransparentMesh keeps it from drawing anything.
        if (GetComponent<Graphic>() == null)
        {
            var hitArea = gameObject.AddComponent<Image>();
            hitArea.color = new Color(1f, 1f, 1f, 0f);
            hitArea.raycastTarget = true;
            GetComponent<CanvasRenderer>().cullTransparentMesh = true;
        }
    }

    public void OnInitializePotentialDrag(PointerEventData eventData)
    {
        // Grabbing the list stops any fling in progress, like a touchscreen.
        if (_scrollRect != null)
            _scrollRect.StopMovement();
        eventData.useDragThreshold = true;
    }

    public void OnBeginDrag(PointerEventData eventData)
    {
        if (eventData.button != PointerEventData.InputButton.Left || !CanScroll())
            return;
        if (!TryGetElevation(eventData, out _lastElevation))
            return;

        _scrollRect.StopMovement();
        _dragEvent = eventData;
        _velocity = 0f;
        _dragging = true;
    }

    // Movement is read every frame in Update, not here, so the measured
    // speed also drops to zero when the hand holds still before release.
    public void OnDrag(PointerEventData eventData) { }

    public void OnEndDrag(PointerEventData eventData)
    {
        if (!_dragging)
            return;
        Step(); // include the final bit of movement
        _dragging = false;
        _dragEvent = null;

        float fling = _velocity * flingMultiplier;
        if (Mathf.Abs(fling) < minFlingSpeed)
            fling = 0f;
        fling = Mathf.Clamp(fling, -maxFlingSpeed, maxFlingSpeed);

        if (_scrollRect != null)
        {
            _scrollRect.StopMovement();
            if (_scrollRect.inertia)
                _scrollRect.velocity = new Vector2(0f, fling);
        }
    }

    private void OnDisable()
    {
        _dragging = false;
        _dragEvent = null;
    }

    private void Update()
    {
        if (_dragging)
            Step();
    }

    private void Step()
    {
        if (_dragEvent == null || !CanScroll())
            return;
        if (!TryGetElevation(_dragEvent, out float elevation))
            return;

        float deltaDegrees = elevation - _lastElevation;
        _lastElevation = elevation;

        RectTransform content = _scrollRect.content;
        RectTransform viewport = _scrollRect.viewport != null
            ? _scrollRect.viewport
            : (RectTransform)_scrollRect.transform;

        // Pointer up = content up, like grabbing the list (same direction
        // as ScrollRect). Hard clamp while dragging; elasticity applies to
        // flings once released.
        float maxY = Mathf.Max(0f, content.rect.height - viewport.rect.height);
        Vector2 pos = content.anchoredPosition;
        float before = pos.y;
        pos.y = Mathf.Clamp(pos.y + deltaDegrees * unitsPerDegree, 0f, maxY);
        content.anchoredPosition = pos;

        float dt = Time.unscaledDeltaTime;
        if (dt > 0f)
        {
            float instant = (pos.y - before) / dt;
            float t = 1f - Mathf.Exp(-velocitySmoothing * dt);
            _velocity = Mathf.Lerp(_velocity, instant, t);
        }
    }

    private bool CanScroll()
    {
        return _scrollRect != null && _scrollRect.vertical && _scrollRect.content != null;
    }

    /// <summary>
    /// Vertical angle (degrees) of the pointer's hit point as seen from the
    /// headset, measured along the window's up direction. Using an angle,
    /// not a distance on the window, is what makes the speed independent of
    /// window distance and scale.
    /// </summary>
    private bool TryGetElevation(PointerEventData eventData, out float degrees)
    {
        degrees = 0f;
        if (_planeRect == null)
            return false;

        if (!RectTransformUtility.ScreenPointToWorldPointInRectangle(
                _planeRect, eventData.position, eventData.pressEventCamera, out Vector3 hit))
            return false;

        Camera head = Camera.main;
        if (head == null)
            return false;

        Vector3 toHit = hit - head.transform.position;
        float length = toHit.magnitude;
        if (length < 0.001f)
            return false;

        float sin = Vector3.Dot(toHit / length, _planeRect.up);
        degrees = Mathf.Asin(Mathf.Clamp(sin, -1f, 1f)) * Mathf.Rad2Deg;
        return true;
    }
}
