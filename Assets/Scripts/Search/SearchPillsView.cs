using System;
using System.Collections.Generic;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

/// <summary>
/// Shows the filters of the current search as pills in the free space
/// above the window. Each pill has an X that asks for its filter to be
/// removed (SearchUIController then re-runs the search).
///
/// Layout rules:
/// - The pill row is a child of the window, so it moves and scales with it.
/// - It is exactly as wide as the window and never wider; pills wrap onto
///   more lines when they don't fit, and a single pill that is too long is
///   cut off with "...".
/// - It sits a small gap above the window's top edge and grows upwards as
///   more lines are added, so it never covers the window.
/// - The window's ray-interaction area is stretched upwards to cover the
///   pills, otherwise the controller ray could not press the X buttons.
///
/// No prefab is needed: pills are built in code and copy their look from
/// the Search button (SearchUIController passes it in).
/// </summary>
[DisallowMultipleComponent]
public class SearchPillsView : MonoBehaviour
{
    public enum RowAlignment { Left, Center, Right }

    [Header("Placement")]
    [Tooltip("The window the pills sit above. They are never wider than it. Defaults to this object's parent.")]
    [SerializeField] private RectTransform window;
    [Tooltip("Rect of the window's ray interaction surface. It is stretched up over the pills so they can be pressed. Defaults to a child of the window with the name below.")]
    [SerializeField] private RectTransform rayInteractionArea;
    [SerializeField] private string rayInteractionAreaName = "ISDK_RayCanvasInteraction";
    [SerializeField, Min(0f)] private float gapAboveWindow = 16f;
    [SerializeField, Min(0f)] private float horizontalSpacing = 8f;
    [SerializeField, Min(0f)] private float verticalSpacing = 8f;
    [SerializeField] private RowAlignment alignment = RowAlignment.Center;

    [Header("Pill look")]
    [SerializeField, Min(16f)] private float pillHeight = 36f;
    [SerializeField, Min(0f)] private float paddingLeft = 14f;
    [SerializeField, Min(0f)] private float paddingRight = 4f;
    [SerializeField, Min(8f)] private float fontSize = 15f;
    [SerializeField, Min(8f)] private float removeButtonSize = 28f;
    [SerializeField, Min(4f)] private float removeIconSize = 11f;
    [SerializeField] private Color textColor = Color.white;
    [SerializeField] private Color captionColor = new Color(1f, 1f, 1f, 0.6f);
    [SerializeField] private Color warningTextColor = new Color(1f, 0.72f, 0.45f, 1f);
    [SerializeField] private Color warningBackgroundTint = new Color(1f, 0.85f, 0.7f, 1f);
    [Tooltip("Sprite and material are copied from this Image. SearchUIController sets it to the Search button if left empty.")]
    [SerializeField] private Image backgroundStyle;
    [Tooltip("SearchUIController sets it to the Search button's font if left empty.")]
    [SerializeField] private TMP_FontAsset font;
    [Tooltip("Icon for the X. If empty, the cross from an existing clear button in the window is used, or a plain X.")]
    [SerializeField] private Sprite removeIcon;
    [SerializeField] private string removeIconSourceName = "Cleaar Button Cross";

    /// <summary>Raised when the X on a pill is pressed.</summary>
    public event Action<SearchPill> PillRemoveRequested;

    private sealed class PillWidget
    {
        public SearchPill Pill;
        public RectTransform Rect;
        public Button Remove;
        public float PreferredWidth;
    }

    private readonly List<PillWidget> _widgets = new List<PillWidget>();
    private readonly List<SearchPill> _model = new List<SearchPill>();
    private RectTransform _container;
    private bool _interactable = true;
    private bool _rayAreaCaptured;
    private Vector2 _rayAreaOriginalOffsetMax;
    private float _laidOutWidth = -1f;
    private float _contentHeight;
    private bool _iconSearched;

    public IReadOnlyList<SearchPill> Pills => _model;

    /// <summary>Fills in style references that were left empty in the Inspector.</summary>
    public void ApplyDefaultStyle(Image background, TMP_FontAsset fontAsset)
    {
        if (backgroundStyle == null)
            backgroundStyle = background;
        if (font == null)
            font = fontAsset;
    }

    /// <summary>Replaces the pills shown.</summary>
    public void Show(IReadOnlyList<SearchPill> pills)
    {
        _model.Clear();
        if (pills != null)
            _model.AddRange(pills);
        Rebuild();
    }

    public void Clear()
    {
        _model.Clear();
        Rebuild();
    }

    /// <summary>Enables or disables the X buttons, for example while a search runs.</summary>
    public void SetInteractable(bool interactable)
    {
        _interactable = interactable;
        foreach (PillWidget w in _widgets)
        {
            if (w.Remove != null)
                w.Remove.interactable = interactable;
        }
    }

    private void OnEnable()
    {
        ApplyVisibility();
    }

    private void OnDisable()
    {
        if (_container != null)
            _container.gameObject.SetActive(false);
        RestoreRayArea();
    }

    private void OnDestroy()
    {
        RestoreRayArea();
        if (_container != null)
            Destroy(_container.gameObject);
    }

    private void LateUpdate()
    {
        // The window is resized by scaling, so its width rarely changes; if
        // it does (Inspector edit, layout change), wrap the pills again.
        if (_container != null && _widgets.Count > 0 &&
            Mathf.Abs(_container.rect.width - _laidOutWidth) > 0.5f)
        {
            Relayout();
            ApplyVisibility();
        }
    }

    private bool EnsureContainer()
    {
        if (_container != null)
            return true;

        if (window == null)
            window = transform.parent as RectTransform;
        if (window == null)
        {
            Debug.LogError("[SearchPillsView] No window to place the pills above. Assign one in the Inspector.");
            return false;
        }

        var go = new GameObject("SearchPills", typeof(RectTransform), typeof(LayoutElement));
        go.layer = window.gameObject.layer;
        go.GetComponent<LayoutElement>().ignoreLayout = true;

        _container = (RectTransform)go.transform;
        _container.SetParent(window, false);
        _container.SetAsLastSibling();
        // Full window width, bottom edge a gap above the window's top edge,
        // growing upwards.
        _container.anchorMin = new Vector2(0f, 1f);
        _container.anchorMax = new Vector2(1f, 1f);
        _container.pivot = new Vector2(0.5f, 0f);
        _container.anchoredPosition = new Vector2(0f, gapAboveWindow);
        _container.sizeDelta = Vector2.zero;

        if (rayInteractionArea == null && !string.IsNullOrEmpty(rayInteractionAreaName))
            rayInteractionArea = FindDescendant(window, rayInteractionAreaName) as RectTransform;
        if (rayInteractionArea == null)
            Debug.LogWarning("[SearchPillsView] No ray interaction area found; the pill X buttons may not be pressable with the controller ray.");

        return true;
    }

    private void Rebuild()
    {
        if (!EnsureContainer())
            return;

        foreach (PillWidget w in _widgets)
        {
            if (w.Rect != null)
                Destroy(w.Rect.gameObject);
        }
        _widgets.Clear();

        // TextMesh Pro only initialises (and can only measure text) once its
        // GameObject is active, so keep the row active while pills are made.
        // ApplyVisibility hides it again if it should not be shown.
        if (_model.Count > 0)
            _container.gameObject.SetActive(true);

        foreach (SearchPill pill in _model)
            _widgets.Add(CreateWidget(pill));

        SetInteractable(_interactable);
        Relayout();
        ApplyVisibility();
    }

    private PillWidget CreateWidget(SearchPill pill)
    {
        var go = new GameObject("Pill", typeof(RectTransform), typeof(CanvasRenderer), typeof(Image));
        go.layer = _container.gameObject.layer;
        var rect = (RectTransform)go.transform;
        rect.SetParent(_container, false);
        rect.anchorMin = rect.anchorMax = new Vector2(0f, 1f);
        rect.pivot = new Vector2(0f, 1f);

        Image background = go.GetComponent<Image>();
        if (backgroundStyle != null)
        {
            background.sprite = backgroundStyle.sprite;
            background.material = backgroundStyle.material;
            background.type = backgroundStyle.type;
            background.pixelsPerUnitMultiplier = backgroundStyle.pixelsPerUnitMultiplier;
            background.color = pill.IsWarning
                ? backgroundStyle.color * warningBackgroundTint
                : backgroundStyle.color;
        }
        else
        {
            background.color = pill.IsWarning ? new Color(1f, 0.6f, 0.3f, 0.3f) : new Color(1f, 1f, 1f, 0.18f);
        }
        background.raycastTarget = true;

        // Label
        var labelGo = new GameObject("Label", typeof(RectTransform), typeof(CanvasRenderer), typeof(TextMeshProUGUI));
        labelGo.layer = go.layer;
        var labelRect = (RectTransform)labelGo.transform;
        labelRect.SetParent(rect, false);
        labelRect.anchorMin = Vector2.zero;
        labelRect.anchorMax = Vector2.one;
        labelRect.offsetMin = new Vector2(paddingLeft, 0f);
        labelRect.offsetMax = new Vector2(-(paddingRight + removeButtonSize), 0f);

        var label = labelGo.GetComponent<TextMeshProUGUI>();
        if (font != null)
            label.font = font;
        label.fontSize = fontSize;
        label.color = textColor;
        label.richText = true;
        label.textWrappingMode = TextWrappingModes.NoWrap;
        label.overflowMode = TextOverflowModes.Ellipsis;
        label.alignment = TextAlignmentOptions.MidlineLeft;
        label.raycastTarget = false;
        label.text = BuildMarkup(pill);

        float textWidth = label.GetPreferredValues(label.text, float.PositiveInfinity, pillHeight).x;

        // Remove (X) button: a transparent hit area with a small icon.
        var removeGo = new GameObject("Remove", typeof(RectTransform), typeof(CanvasRenderer), typeof(Image), typeof(Button));
        removeGo.layer = go.layer;
        var removeRect = (RectTransform)removeGo.transform;
        removeRect.SetParent(rect, false);
        removeRect.anchorMin = removeRect.anchorMax = new Vector2(1f, 0.5f);
        removeRect.pivot = new Vector2(1f, 0.5f);
        removeRect.anchoredPosition = new Vector2(-paddingRight, 0f);
        removeRect.sizeDelta = new Vector2(removeButtonSize, removeButtonSize);

        Image hitArea = removeGo.GetComponent<Image>();
        hitArea.color = new Color(1f, 1f, 1f, 0f); // invisible, still receives the ray
        hitArea.raycastTarget = true;

        Graphic iconGraphic = CreateRemoveIcon(removeRect);

        var button = removeGo.GetComponent<Button>();
        button.navigation = new Navigation { mode = Navigation.Mode.None };
        button.transition = Selectable.Transition.ColorTint;
        button.targetGraphic = iconGraphic;
        ColorBlock colors = button.colors;
        colors.normalColor = new Color(1f, 1f, 1f, 0.7f);
        colors.highlightedColor = Color.white;
        colors.selectedColor = new Color(1f, 1f, 1f, 0.7f);
        colors.pressedColor = new Color(1f, 1f, 1f, 0.5f);
        colors.disabledColor = new Color(1f, 1f, 1f, 0.25f);
        colors.fadeDuration = 0.1f;
        button.colors = colors;
        button.onClick.AddListener(() => HandleRemoveClicked(pill));

        return new PillWidget
        {
            Pill = pill,
            Rect = rect,
            Remove = button,
            PreferredWidth = Mathf.Ceil(paddingLeft + textWidth + removeButtonSize + paddingRight + 2f)
        };
    }

    private Graphic CreateRemoveIcon(RectTransform parent)
    {
        Sprite icon = ResolveRemoveIcon();

        if (icon != null)
        {
            var iconGo = new GameObject("Icon", typeof(RectTransform), typeof(CanvasRenderer), typeof(Image));
            iconGo.layer = parent.gameObject.layer;
            var iconRect = (RectTransform)iconGo.transform;
            iconRect.SetParent(parent, false);
            iconRect.anchorMin = iconRect.anchorMax = new Vector2(0.5f, 0.5f);
            iconRect.sizeDelta = new Vector2(removeIconSize, removeIconSize);
            var image = iconGo.GetComponent<Image>();
            image.sprite = icon;
            image.preserveAspect = true;
            image.raycastTarget = false;
            return image;
        }

        var textGo = new GameObject("Icon", typeof(RectTransform), typeof(CanvasRenderer), typeof(TextMeshProUGUI));
        textGo.layer = parent.gameObject.layer;
        var textRect = (RectTransform)textGo.transform;
        textRect.SetParent(parent, false);
        textRect.anchorMin = Vector2.zero;
        textRect.anchorMax = Vector2.one;
        textRect.offsetMin = textRect.offsetMax = Vector2.zero;
        var text = textGo.GetComponent<TextMeshProUGUI>();
        if (font != null)
            text.font = font;
        text.text = "X";
        text.fontSize = fontSize - 2f;
        text.alignment = TextAlignmentOptions.Center;
        text.raycastTarget = false;
        return text;
    }

    private Sprite ResolveRemoveIcon()
    {
        if (removeIcon != null || _iconSearched || window == null || string.IsNullOrEmpty(removeIconSourceName))
            return removeIcon;

        _iconSearched = true;
        // Borrow the cross used by the input fields' clear buttons. Those
        // live in other tabs and may be inactive, so include inactive objects.
        Transform root = window.root;
        foreach (Image image in root.GetComponentsInChildren<Image>(true))
        {
            if (image.name == removeIconSourceName && image.sprite != null)
            {
                removeIcon = image.sprite;
                break;
            }
        }
        return removeIcon;
    }

    private string BuildMarkup(SearchPill pill)
    {
        string text = "<noparse>" + pill.Text + "</noparse>";
        string markup = string.IsNullOrEmpty(pill.Caption)
            ? text
            : "<color=#" + ColorUtility.ToHtmlStringRGBA(captionColor) + ">" + pill.Caption + "</color>  " + text;

        if (pill.IsWarning)
            markup += "  <color=#" + ColorUtility.ToHtmlStringRGBA(warningTextColor) + ">not found</color>";

        return markup;
    }

    private void HandleRemoveClicked(SearchPill pill)
    {
        if (!_interactable)
            return;
        PillRemoveRequested?.Invoke(pill);
    }

    /// <summary>
    /// Flow layout: fills each line left to right up to the window width,
    /// then starts a new line underneath. Lines grow upwards because the
    /// container's pivot is at its bottom edge.
    /// </summary>
    private void Relayout()
    {
        if (_container == null)
            return;

        float maxWidth = Mathf.Max(0f, _container.rect.width);
        _laidOutWidth = maxWidth;

        var lineStarts = new List<int>();
        var lineWidths = new List<float>();
        float lineWidth = 0f;

        for (int i = 0; i < _widgets.Count; i++)
        {
            float w = Mathf.Min(_widgets[i].PreferredWidth, maxWidth);
            _widgets[i].Rect.sizeDelta = new Vector2(w, pillHeight);

            bool startsLine = lineStarts.Count == 0 || lineWidth + horizontalSpacing + w > maxWidth;
            if (startsLine)
            {
                if (lineStarts.Count > 0)
                    lineWidths.Add(lineWidth);
                lineStarts.Add(i);
                lineWidth = w;
            }
            else
            {
                lineWidth += horizontalSpacing + w;
            }
        }
        if (lineStarts.Count > 0)
            lineWidths.Add(lineWidth);

        for (int line = 0; line < lineStarts.Count; line++)
        {
            int start = lineStarts[line];
            int end = line + 1 < lineStarts.Count ? lineStarts[line + 1] : _widgets.Count;
            float free = maxWidth - lineWidths[line];
            float x = alignment == RowAlignment.Center ? free * 0.5f
                    : alignment == RowAlignment.Right ? free
                    : 0f;
            float y = -line * (pillHeight + verticalSpacing);

            for (int i = start; i < end; i++)
            {
                RectTransform r = _widgets[i].Rect;
                r.anchoredPosition = new Vector2(Mathf.Round(x), y);
                x += r.sizeDelta.x + horizontalSpacing;
            }
        }

        int lines = lineStarts.Count;
        _contentHeight = lines == 0 ? 0f : lines * pillHeight + (lines - 1) * verticalSpacing;
        _container.anchoredPosition = new Vector2(0f, gapAboveWindow);
        _container.sizeDelta = new Vector2(0f, _contentHeight);
    }

    private void ApplyVisibility()
    {
        if (_container == null)
            return;

        bool visible = isActiveAndEnabled && _widgets.Count > 0;
        _container.gameObject.SetActive(visible);

        if (visible)
            ExtendRayArea(gapAboveWindow + _contentHeight);
        else
            RestoreRayArea();
    }

    private void ExtendRayArea(float extraHeight)
    {
        if (rayInteractionArea == null)
            return;
        if (!_rayAreaCaptured)
        {
            _rayAreaOriginalOffsetMax = rayInteractionArea.offsetMax;
            _rayAreaCaptured = true;
        }
        rayInteractionArea.offsetMax = _rayAreaOriginalOffsetMax + new Vector2(0f, extraHeight);
    }

    private void RestoreRayArea()
    {
        if (rayInteractionArea == null || !_rayAreaCaptured)
            return;
        rayInteractionArea.offsetMax = _rayAreaOriginalOffsetMax;
        _rayAreaCaptured = false;
    }

    private static Transform FindDescendant(Transform parent, string name)
    {
        foreach (Transform child in parent)
        {
            if (child.name == name)
                return child;
            Transform found = FindDescendant(child, name);
            if (found != null)
                return found;
        }
        return null;
    }
}
