using System;
using TMPro;
using UnityEngine;

/// <summary>
/// A short line of help text that fades in over the photo viewer, such as
/// "Pinch with both hands and pull apart to expand".
///
/// Drawn as a 3D TextMeshPro mesh, not UI text: in the spatial and 360
/// views the photo is a 3D mesh, and a mesh label can be layered over it
/// with depth testing and a sorting order, which UI text on the canvas
/// can't. A soft dark outline keeps it readable on bright photos.
///
/// The owner decides where it goes by supplying a layout callback that
/// returns the text box's centre and size in the parent's local space. It
/// is called every frame, so the hint follows the window while it moves or
/// is resized.
/// </summary>
[DisallowMultipleComponent]
public class ViewerHint : MonoBehaviour
{
    /// <summary>Text box centre and size, in the hint parent's local units.</summary>
    public struct Layout
    {
        public Vector3 Centre;
        public Vector2 Size;
    }

    private const string DefaultFontResource = "Inter-SemiBold SDF";

    [SerializeField, Min(0.01f)] private float fadeInSeconds = 0.4f;
    [SerializeField, Min(0.01f)] private float fadeOutSeconds = 0.3f;
    [SerializeField] private Color textColor = new Color(1f, 1f, 1f, 0.95f);
    [SerializeField] private Color outlineColor = new Color(0f, 0f, 0f, 0.55f);
    [SerializeField, Range(0f, 0.5f)] private float outlineWidth = 0.22f;
    [SerializeField, Range(0f, 1f)] private float outlineSoftness = 0.35f;
    [Tooltip("Drawn after other transparent meshes (the blur, the panorama) so it stays on top.")]
    [SerializeField] private int sortingOrder = 100;
    [Tooltip("Largest font size autosizing may pick (3D TextMeshPro units; the viewer's labels use 230).")]
    [SerializeField, Min(1f)] private float maxFontSize = 220f;
    [SerializeField, Min(1f)] private float minFontSize = 40f;

    private TextMeshPro _text;
    private MeshRenderer _renderer;
    private Func<Layout?> _layout;
    private float _alpha;
    private float _targetAlpha;
    private float _showAt = -1f;
    private float _hideAt = -1f;

    public bool IsVisibleOrShowing => _targetAlpha > 0f || _showAt >= 0f;

    /// <summary>Creates a hidden hint under the given parent.</summary>
    public static ViewerHint Create(Transform parent, string objectName)
    {
        var go = new GameObject(objectName, typeof(RectTransform));
        go.layer = parent != null ? parent.gameObject.layer : 0;
        go.transform.SetParent(parent, false);
        var hint = go.AddComponent<ViewerHint>();
        hint.Build();
        return hint;
    }

    private void Build()
    {
        _text = gameObject.AddComponent<TextMeshPro>();
        TMP_FontAsset font = Resources.Load<TMP_FontAsset>(DefaultFontResource);
        if (font == null)
            font = TMP_Settings.defaultFontAsset;
        if (font != null)
            _text.font = font;

        _text.alignment = TextAlignmentOptions.Center;
        _text.textWrappingMode = TextWrappingModes.NoWrap;
        _text.overflowMode = TextOverflowModes.Ellipsis;
        _text.enableAutoSizing = true;
        _text.fontSizeMin = minFontSize;
        _text.fontSizeMax = maxFontSize;
        _text.color = textColor;
        _text.raycastTarget = false;
        _text.text = string.Empty;

        // Outline is not a shader keyword in TMP's distance field shader, so
        // it can't be stripped from the build (unlike Underlay).
        Material material = _text.fontMaterial; // per-hint instance
        if (material != null)
        {
            if (material.HasProperty("_OutlineColor"))
                material.SetColor("_OutlineColor", outlineColor);
            if (material.HasProperty("_OutlineWidth"))
                material.SetFloat("_OutlineWidth", outlineWidth);
            if (material.HasProperty("_OutlineSoftness"))
                material.SetFloat("_OutlineSoftness", outlineSoftness);
        }

        _renderer = GetComponent<MeshRenderer>();
        if (_renderer != null)
        {
            _renderer.sortingOrder = sortingOrder;
            _renderer.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            _renderer.receiveShadows = false;
        }

        ApplyAlpha(0f);
    }

    /// <summary>
    /// Fades the hint in after delaySeconds and, if visibleSeconds is above
    /// zero, fades it out again after that long.
    /// </summary>
    public void Show(string message, Func<Layout?> layout, float delaySeconds, float visibleSeconds)
    {
        if (_text == null)
            Build();

        _text.text = message ?? string.Empty;
        _layout = layout;
        _showAt = Time.time + Mathf.Max(0f, delaySeconds);
        _hideAt = visibleSeconds > 0f ? _showAt + visibleSeconds : -1f;
        _targetAlpha = 0f;
        UpdateLayout();
    }

    /// <summary>Fades the hint out (also cancels a pending show).</summary>
    public void Hide()
    {
        _showAt = -1f;
        _hideAt = -1f;
        _targetAlpha = 0f;
    }

    /// <summary>Removes the hint at once, without fading.</summary>
    public void HideImmediate()
    {
        Hide();
        ApplyAlpha(0f);
    }

    private void LateUpdate()
    {
        float now = Time.time;
        if (_showAt >= 0f && now >= _showAt)
        {
            _showAt = -1f;
            _targetAlpha = 1f;
        }
        if (_hideAt >= 0f && now >= _hideAt && _showAt < 0f)
        {
            _hideAt = -1f;
            _targetAlpha = 0f;
        }

        if (!Mathf.Approximately(_alpha, _targetAlpha))
        {
            float seconds = _targetAlpha > _alpha ? fadeInSeconds : fadeOutSeconds;
            ApplyAlpha(Mathf.MoveTowards(_alpha, _targetAlpha, Time.deltaTime / seconds));
        }

        if (_alpha > 0f)
            UpdateLayout();
    }

    private void UpdateLayout()
    {
        if (_layout == null)
            return;

        Layout? result = _layout();
        if (!result.HasValue || result.Value.Size.x <= 1f || result.Value.Size.y <= 1f)
        {
            if (_renderer != null)
                _renderer.enabled = false;
            return;
        }

        var rect = (RectTransform)transform;
        rect.localRotation = Quaternion.identity;
        rect.localScale = Vector3.one;
        rect.anchorMin = rect.anchorMax = new Vector2(0.5f, 0.5f);
        rect.pivot = new Vector2(0.5f, 0.5f);
        rect.sizeDelta = result.Value.Size;
        rect.localPosition = result.Value.Centre;

        if (_renderer != null)
            _renderer.enabled = _alpha > 0f;
    }

    private void ApplyAlpha(float alpha)
    {
        _alpha = Mathf.Clamp01(alpha);
        if (_text != null)
            _text.alpha = _alpha * textColor.a;
        if (_renderer != null)
            _renderer.enabled = _alpha > 0f;
    }

    /// <summary>
    /// A RectTransform's bounds in another transform's local space. Returns
    /// false if either is missing. z is the rect's depth in that space.
    /// </summary>
    public static bool TryGetRectIn(Transform space, RectTransform rect, out Rect bounds, out float z)
    {
        bounds = default(Rect);
        z = 0f;
        if (space == null || rect == null)
            return false;

        var corners = new Vector3[4];
        rect.GetWorldCorners(corners);
        float minX = float.MaxValue, minY = float.MaxValue, maxX = float.MinValue, maxY = float.MinValue;
        float sumZ = 0f;
        for (int i = 0; i < 4; i++)
        {
            Vector3 p = space.InverseTransformPoint(corners[i]);
            minX = Mathf.Min(minX, p.x);
            minY = Mathf.Min(minY, p.y);
            maxX = Mathf.Max(maxX, p.x);
            maxY = Mathf.Max(maxY, p.y);
            sumZ += p.z;
        }
        bounds = Rect.MinMaxRect(minX, minY, maxX, maxY);
        z = sumZ * 0.25f;
        return bounds.width > 0f && bounds.height > 0f;
    }
}
