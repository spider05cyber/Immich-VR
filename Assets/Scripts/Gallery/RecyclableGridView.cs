using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;

/// <summary>
/// A vertically scrolling fixed-size grid that recycles a small pool of
/// GalleryCell objects. It can display any IAssetSource: the full chronological
/// library or an LLM/typed search result set.
///
/// Do not add GridLayoutGroup, ContentSizeFitter or manual image children to
/// the Content assigned here. This class positions and sizes cells itself.
/// </summary>
[RequireComponent(typeof(ScrollRect))]
public class RecyclableGridView : MonoBehaviour
{
    [Header("Ray Drag Feel")]
    [Tooltip("Content units scrolled per degree of ray movement, seen from the headset. The same hand movement scrolls the same amount whatever the window's distance or size. One row is cell height + spacing (228 by default).")]
    [SerializeField, Min(1f)] private float dragUnitsPerDegree = 22f;
    [Tooltip("Multiplies the speed at release, so flicks carry further.")]
    [SerializeField, Min(0f)] private float flingMultiplier = 1.0f;
    [Tooltip("ScrollRect deceleration rate applied at startup: the share of fling speed kept after one second. Higher glides further. Unity's default is 0.135.")]
    [SerializeField, Range(0.01f, 0.95f)] private float flingDecelerationRate = 0.2f;

    [Header("Scroll View References")]
    [SerializeField] private RectTransform viewport;
    [SerializeField] private RectTransform content;
    [SerializeField] private GalleryCell cellPrefab;

    [Header("Grid Layout")]
    [SerializeField, Min(1)] private int columns = 4;
    [SerializeField] private Vector2 cellSize = new Vector2(220f, 220f);
    [SerializeField] private Vector2 spacing = new Vector2(8f, 8f);
    [SerializeField, Min(0)] private int bufferRows = 2;

    private readonly List<GalleryCell> _cellPool = new List<GalleryCell>();
    // Reused across every RefreshVisibleCells call instead of allocating a
    // fresh array per scroll frame — see the modulo-mapping comment there.
    private bool[] _slotUsedThisPass = Array.Empty<bool>();
    private ScrollRect _scrollRect;
    private IAssetSource _source;
    private int _itemCount;

    private int _lastReportedFirstIndex = -1;
    private int _lastReportedLastIndex = -1;

    /// <summary>
    /// Fires with the (inclusive) asset index range that is actually inside
    /// the viewport bounds right now — unlike the recycling pool, this does
    /// NOT include the off-screen buffer rows. A timeline/date header can
    /// subscribe to this and look up GetAssetAt(firstIndex/lastIndex) on the
    /// active source to know what's on screen. Fires with (-1, -1) when
    /// nothing is visible.
    /// </summary>
    public event Action<int, int> OnVisibleRangeChanged;

    /// <summary>
    /// Raised when a cell bound to a real asset is clicked/tapped. The photo
    /// viewer subscribes through GalleryUIController to know which asset to
    /// open.
    /// </summary>
    public event Action<ImmichAsset> OnAssetClicked;

    private float RowHeight => cellSize.y + spacing.y;
    private float ColumnWidth => cellSize.x + spacing.x;

    private void Awake()
    {
        _scrollRect = GetComponent<ScrollRect>();
        _scrollRect.onValueChanged.AddListener(HandleScrollChanged);
        SetUpRayDrag();

        // Cell Prefab may be a template cell placed in the scene (inside
        // Content) rather than a prefab asset. Left active, that template
        // shows up as an empty white box — most visibly on the Search tab
        // before the first search. Hide it; pooled copies are switched on
        // individually in RefreshVisibleCells. (A prefab asset has no valid
        // scene, so this leaves real prefabs untouched.)
        if (cellPrefab != null && cellPrefab.gameObject.scene.IsValid())
            cellPrefab.gameObject.SetActive(false);
    }

    /// <summary>
    /// Puts a RayDragScroller on the Viewport (between the cells and the
    /// ScrollRect). Drags then go to it instead of to ScrollRect, so
    /// scrolling is measured as an angle and no longer depends on the
    /// window's distance or scale. ScrollRect still does inertia and the
    /// elastic edges.
    /// </summary>
    private void SetUpRayDrag()
    {
        _scrollRect.decelerationRate = flingDecelerationRate;

        RectTransform host = viewport != null ? viewport : _scrollRect.viewport;
        if (host == null || host == _scrollRect.transform)
        {
            // The handler must not share a GameObject with the ScrollRect,
            // or both would receive the drag. Content also sits above the
            // cells, so use it instead.
            host = content;
        }
        if (host == null)
        {
            Debug.LogWarning("[RecyclableGridView] No viewport or content to attach RayDragScroller to; using ScrollRect's default drag.");
            return;
        }

        RayDragScroller scroller = host.GetComponent<RayDragScroller>();
        if (scroller == null)
            scroller = host.gameObject.AddComponent<RayDragScroller>();
        scroller.Configure(_scrollRect, dragUnitsPerDegree, flingMultiplier);
    }

    private void OnDestroy()
    {
        if (_scrollRect != null)
            _scrollRect.onValueChanged.RemoveListener(HandleScrollChanged);

        if (_source != null)
            _source.OnDataChanged -= HandleSourceDataChanged;
    }

    /// <summary>
    /// Replaces the active dataset and resets the view to the first row. Call
    /// this when switching between library browsing and LLM search results.
    /// </summary>
    public void SetSource(IAssetSource source)
    {
        if (_source != null)
            _source.OnDataChanged -= HandleSourceDataChanged;

        _source = source;
        _itemCount = 0;
        _lastReportedFirstIndex = -1;
        _lastReportedLastIndex = -1;

        if (_scrollRect != null)
            _scrollRect.StopMovement();

        if (content != null)
            content.anchoredPosition = Vector2.zero;

        if (_source != null)
        {
            _source.OnDataChanged += HandleSourceDataChanged;
            _source.EnsureLoaded();
        }

        RefreshFromSource();
    }

    /// <summary>
    /// Re-syncs cell bindings and content size against the CURRENT source
    /// without resetting scroll position — unlike SetSource, which is for
    /// switching to a brand-new dataset. Call this when this grid's
    /// GameObject becomes active again after being hidden (e.g. returning
    /// from the photo viewer) so the user comes back to the same scroll
    /// position instead of snapping to the top. Also re-triggers cells whose
    /// thumbnail load was cancelled by OnDisable while hidden, and picks up
    /// any pages that finished loading in the background.
    /// </summary>
    public void Resume()
    {
        if (_source == null)
            return;

        RefreshFromSource();
    }

    private void HandleScrollChanged(Vector2 _) => RefreshVisibleCells();

    private void HandleSourceDataChanged() => RefreshFromSource();

    private void RefreshFromSource()
    {
        _itemCount = _source?.TotalCount ?? 0;
        UpdateContentSize();
        RefreshVisibleCells();
    }

    private void UpdateContentSize()
    {
        if (content == null)
            return;

        int rows = _itemCount <= 0 ? 0 : Mathf.CeilToInt(_itemCount / (float)columns);
        float height = rows <= 0 ? 0f : rows * RowHeight - spacing.y;

        content.sizeDelta = new Vector2(content.sizeDelta.x, Mathf.Max(0f, height));
    }

    private void EnsurePoolCreated()
    {
        if (viewport == null || content == null || cellPrefab == null)
            return;

        int visibleRows = Mathf.CeilToInt(viewport.rect.height / RowHeight);
        int requiredCells = Mathf.Max(columns, (visibleRows + bufferRows * 2) * columns);

        while (_cellPool.Count < requiredCells)
        {
            GalleryCell cell = Instantiate(cellPrefab, content);
            RectTransform rect = cell.RectTransform;
            rect.anchorMin = new Vector2(0f, 1f);
            rect.anchorMax = new Vector2(0f, 1f);
            rect.pivot = new Vector2(0f, 1f);
            rect.sizeDelta = cellSize;
            cell.Clicked += HandleCellClicked;
            _cellPool.Add(cell);
        }

        if (_slotUsedThisPass.Length != _cellPool.Count)
            _slotUsedThisPass = new bool[_cellPool.Count];
    }

    private void RefreshVisibleCells()
    {
        if (_source == null || _itemCount <= 0)
        {
            SetAllCellsActive(false);
            ReportVisibleRange(-1, -1);
            return;
        }

        if (viewport == null || content == null || cellPrefab == null)
        {
            Debug.LogError("[RecyclableGridView] Assign Viewport, Content and Cell Prefab in the Inspector.");
            return;
        }

        EnsurePoolCreated();

        // With top-anchored Content, anchoredPosition.y increases while moving
        // downward through the gallery.
        float contentY = Mathf.Max(0f, content.anchoredPosition.y);
        int firstVisibleRow = Mathf.Max(0, Mathf.FloorToInt(contentY / RowHeight) - bufferRows);
        int firstIndex = firstVisibleRow * columns;
        int lastIndexExclusive = Mathf.Min(_itemCount, firstIndex + _cellPool.Count);

        // Pool slot = assetIndex % poolSize rather than poolIndex = assetIndex
        // - firstIndex. That old mapping tied a cell's identity to its
        // position in the pool, so any scroll that moved firstIndex by even
        // one row reassigned EVERY pooled cell to a different asset — during
        // a fast flick that's dozens of cells all cancelling/reloading/
        // re-decoding/re-uploading textures in the same frame, which is
        // exactly the GPU-over-target spikes on scroll. Keying by
        // assetIndex % poolSize instead means a given cell only gets rebound
        // once its OWN assigned asset actually scrolls out of the buffered
        // range — normally just the handful of cells at the leading/trailing
        // edge per scroll step, not the whole pool. Requires poolSize >
        // (lastIndexExclusive - firstIndex), which EnsurePoolCreated already
        // guarantees.
        Array.Clear(_slotUsedThisPass, 0, _slotUsedThisPass.Length);

        for (int assetIndex = firstIndex; assetIndex < lastIndexExclusive; assetIndex++)
        {
            int poolIndex = assetIndex % _cellPool.Count;
            _slotUsedThisPass[poolIndex] = true;

            GalleryCell cell = _cellPool[poolIndex];

            if (!cell.gameObject.activeSelf)
                cell.gameObject.SetActive(true);

            int row = assetIndex / columns;
            int column = assetIndex % columns;

            RectTransform rect = cell.RectTransform;
            rect.anchoredPosition = new Vector2(column * ColumnWidth, -row * RowHeight);

            ImmichAsset asset = _source.GetAssetAt(assetIndex);
            cell.Bind(assetIndex, asset);
        }

        for (int poolIndex = 0; poolIndex < _cellPool.Count; poolIndex++)
        {
            if (!_slotUsedThisPass[poolIndex])
                _cellPool[poolIndex].gameObject.SetActive(false);
        }

        UpdateVisibleRange(contentY);
    }

    private void UpdateVisibleRange(float contentY)
    {
        // Unbuffered: strictly what's between the top and bottom of the
        // viewport, in contrast to firstIndex above (which is padded by
        // bufferRows for cell recycling).
        float viewportHeight = viewport.rect.height;

        int firstRow = Mathf.Max(0, Mathf.FloorToInt(contentY / RowHeight));
        int lastRow = Mathf.Max(firstRow, Mathf.FloorToInt((contentY + viewportHeight - 1f) / RowHeight));

        int firstIndex = Mathf.Min(_itemCount - 1, firstRow * columns);
        int lastIndex = Mathf.Min(_itemCount - 1, lastRow * columns + (columns - 1));

        ReportVisibleRange(firstIndex, lastIndex);
    }

    private void ReportVisibleRange(int firstIndex, int lastIndex)
    {
        if (firstIndex == _lastReportedFirstIndex && lastIndex == _lastReportedLastIndex)
            return;

        _lastReportedFirstIndex = firstIndex;
        _lastReportedLastIndex = lastIndex;
        OnVisibleRangeChanged?.Invoke(firstIndex, lastIndex);
    }

    private void HandleCellClicked(ImmichAsset asset) => OnAssetClicked?.Invoke(asset);

    private void SetAllCellsActive(bool active)
    {
        foreach (GalleryCell cell in _cellPool)
        {
            if (cell != null)
                cell.gameObject.SetActive(active);
        }
    }
}