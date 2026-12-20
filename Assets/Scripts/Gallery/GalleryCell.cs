using System;
using System.Threading;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;

/// <summary>
/// One reusable visual slot in RecyclableGridView.
///
/// A cell is rebound repeatedly while scrolling. It never owns an asset list;
/// it receives one ImmichAsset, cancels any old image request, then asks the
/// shared ThumbnailCache for that asset's thumbnail.
/// </summary>
public class GalleryCell : MonoBehaviour, IPointerClickHandler
{
    [Header("UI")]
    [SerializeField] private RawImage thumbnailImage;
    [SerializeField] private Texture placeholderTexture;

    public RectTransform RectTransform => transform as RectTransform;

    /// <summary>
    /// Raised when this cell is clicked/tapped while bound to a real asset
    /// (never for an empty placeholder slot). RecyclableGridView relays this
    /// upward as its own OnAssetClicked event.
    /// </summary>
    public event Action<ImmichAsset> Clicked;

    private int _boundIndex = -1;
    private string _boundAssetId;
    private ImmichAsset _boundAsset;
    private bool _hasLoadedTexture;
    private CancellationTokenSource _loadCancellation;

    // Video badge (bottom shade + play triangle), built on first
    // use so the cell prefab doesn't need editing. Shared textures are
    // generated once for all cells.
    private GameObject _videoBadge;
    private static Texture2D s_playTriangleTexture;
    private static Texture2D s_bottomShadeTexture;

    public void OnPointerClick(PointerEventData eventData)
    {
        if (_boundAsset != null)
            Clicked?.Invoke(_boundAsset);
    }

    /// <summary>
    /// Rebinds this visual cell to a different asset/index. A null asset is
    /// expected while the next metadata page is loading, and shows a placeholder.
    /// </summary>
    public void Bind(int index, ImmichAsset asset)
    {
        string newAssetId = asset?.id;

        // Skip re-binding only if we're already showing this exact asset's
        // real texture. If a previous load was cancelled (e.g. OnDisable
        // fired while this asset's thumbnail was still in flight — see
        // RecyclableGridView.Resume()) we're still on the placeholder, so
        // let this fall through and retry the load instead of leaving the
        // cell stuck.
        if (_boundIndex == index &&
    _boundAssetId == newAssetId &&
    _hasLoadedTexture &&
    thumbnailImage != null &&
    thumbnailImage.texture != null)
            return;

        CancelThumbnailLoad();

        _boundIndex = index;
        _boundAssetId = newAssetId;
        _boundAsset = asset;
        _hasLoadedTexture = false;
        UpdateVideoBadge(asset);

        if (thumbnailImage != null)
        {
            thumbnailImage.texture = placeholderTexture;
            thumbnailImage.uvRect = new Rect(0f, 0f, 1f, 1f);
        }

        if (asset == null || string.IsNullOrWhiteSpace(asset.id))
            return;

        if (ThumbnailCache.Instance == null)
        {
            Debug.LogError("[GalleryCell] ThumbnailCache is missing from the scene.");
            return;
        }

        _loadCancellation = new CancellationTokenSource();
        LoadThumbnailAsync(asset.id, index, _loadCancellation.Token);
    }

    private async void LoadThumbnailAsync(string assetId, int requestedIndex, CancellationToken cancellationToken)
    {
        try
        {
            Texture2D texture = await ThumbnailCache.Instance.GetOrLoadAsync(assetId, cancellationToken);

            // The cell could have been rebound while its request was in flight.
            // Both checks are required to prevent a correct texture from being
            // displayed in the wrong recycled slot.
            if (cancellationToken.IsCancellationRequested ||
                _boundIndex != requestedIndex ||
                _boundAssetId != assetId)
            {
                return;
            }

            // Null means the server has neither a thumbnail nor a preview
            // for this asset (see ThumbnailCache). Keep the placeholder.
            if (texture == null)
                return;

            _hasLoadedTexture = true;

            if (thumbnailImage != null)
            {
                thumbnailImage.texture = texture;
                ApplyCoverUvRect(texture);
            }
        }
        catch (OperationCanceledException)
        {
            // Normal result when a cell leaves the visible recycling window.
        }
        catch (Exception ex)
        {
            Debug.LogWarning($"[GalleryCell] Thumbnail failed for asset {assetId}: {ex.Message}");
        }
    }

    /// <summary>
    /// Crops the RawImage's UV rect so the texture fills the (square) cell
    /// without stretching — Immich thumbnails aren't square, and a plain
    /// texture assignment squashes them to fit.
    /// </summary>
    private void ApplyCoverUvRect(Texture2D texture)
    {
        if (texture == null || thumbnailImage == null || texture.height == 0)
            return;

        Rect cellRect = RectTransform.rect;
        if (cellRect.width <= 0f || cellRect.height <= 0f)
            return;

        float cellAspect = cellRect.width / cellRect.height;
        float texAspect = (float)texture.width / texture.height;

        if (texAspect > cellAspect)
        {
            // Texture is relatively wider than the cell: crop left/right.
            float visibleFraction = cellAspect / texAspect;
            thumbnailImage.uvRect = new Rect((1f - visibleFraction) / 2f, 0f, visibleFraction, 1f);
        }
        else
        {
            // Texture is relatively taller than the cell: crop top/bottom.
            float visibleFraction = texAspect / cellAspect;
            thumbnailImage.uvRect = new Rect(0f, (1f - visibleFraction) / 2f, 1f, visibleFraction);
        }
    }

    private void UpdateVideoBadge(ImmichAsset asset)
    {
        bool isVideo = asset != null && asset.IsVideo;

        if (!isVideo)
        {
            if (_videoBadge != null)
                _videoBadge.SetActive(false);
            return;
        }

        if (_videoBadge == null)
            BuildVideoBadge();

        _videoBadge.SetActive(true);
        _videoBadge.transform.SetAsLastSibling();
    }

    private void BuildVideoBadge()
    {
        _videoBadge = new GameObject("VideoBadge", typeof(RectTransform));
        var badgeRect = (RectTransform)_videoBadge.transform;
        badgeRect.SetParent(transform, false);
        Stretch(badgeRect);

        // Soft dark gradient along the bottom so the play symbol reads on any photo.
        var shade = NewChild("Shade", badgeRect).gameObject.AddComponent<RawImage>();
        shade.texture = GetBottomShadeTexture();
        shade.raycastTarget = false;
        var shadeRect = shade.rectTransform;
        shadeRect.anchorMin = new Vector2(0f, 0f);
        shadeRect.anchorMax = new Vector2(1f, 0.4f);
        shadeRect.offsetMin = Vector2.zero;
        shadeRect.offsetMax = Vector2.zero;

        const float size = 24f;
        float margin = size * 0.45f;

        // Play triangle, bottom-left.
        var play = NewChild("Play", badgeRect).gameObject.AddComponent<RawImage>();
        play.texture = GetPlayTriangleTexture();
        play.raycastTarget = false;
        var playRect = play.rectTransform;
        playRect.anchorMin = playRect.anchorMax = new Vector2(0f, 0f);
        playRect.pivot = new Vector2(0f, 0f);
        playRect.sizeDelta = new Vector2(size * 0.9f, size * 0.9f);
        playRect.anchoredPosition = new Vector2(margin, margin * 0.6f + size * 0.15f);
    }

    private static RectTransform NewChild(string childName, RectTransform parent)
    {
        var child = new GameObject(childName, typeof(RectTransform));
        var rect = (RectTransform)child.transform;
        rect.SetParent(parent, false);
        return rect;
    }

    private static void Stretch(RectTransform rect)
    {
        rect.anchorMin = Vector2.zero;
        rect.anchorMax = Vector2.one;
        rect.offsetMin = Vector2.zero;
        rect.offsetMax = Vector2.zero;
    }

    // White right-pointing triangle with anti-aliased edges and a faint shadow.
    private static Texture2D GetPlayTriangleTexture()
    {
        if (s_playTriangleTexture != null)
            return s_playTriangleTexture;

        const int size = 64;
        var pixels = new Color32[size * size];
        // Triangle corners in pixel space (y up): left-top, left-bottom, right-middle.
        Vector2 a = new Vector2(10f, 56f), b = new Vector2(10f, 8f), c = new Vector2(56f, 32f);

        for (int y = 0; y < size; y++)
        {
            for (int x = 0; x < size; x++)
            {
                Vector2 p = new Vector2(x + 0.5f, y + 0.5f);
                // Signed distance (negative inside) to the triangle edges.
                float d = Mathf.Max(EdgeDistance(p, a, b), Mathf.Max(EdgeDistance(p, b, c), EdgeDistance(p, c, a)));
                float fill = Mathf.Clamp01(0.5f - d);                     // ~1px anti-aliased edge
                float shadow = Mathf.Clamp01((3f - d) / 3f) * 0.35f;       // soft outline
                float alpha = Mathf.Max(fill, shadow);
                byte grey = (byte)Mathf.RoundToInt(255f * (fill > 0f ? Mathf.Lerp(0f, 1f, fill / Mathf.Max(alpha, 1e-4f)) : 0f));
                pixels[y * size + x] = new Color32(grey, grey, grey, (byte)Mathf.RoundToInt(alpha * 255f));
            }
        }

        s_playTriangleTexture = new Texture2D(size, size, TextureFormat.RGBA32, false)
        {
            name = "VideoBadgePlay",
            wrapMode = TextureWrapMode.Clamp,
            filterMode = FilterMode.Bilinear
        };
        s_playTriangleTexture.SetPixels32(pixels);
        s_playTriangleTexture.Apply(false, true);
        return s_playTriangleTexture;
    }

    // Signed distance from p to the line through e0->e1: negative on the
    // triangle's inside for the a->b->c order used above, positive outside.
    private static float EdgeDistance(Vector2 p, Vector2 e0, Vector2 e1)
    {
        Vector2 edge = (e1 - e0).normalized;
        Vector2 normal = new Vector2(edge.y, -edge.x);
        return Vector2.Dot(p - e0, normal);
    }

    // 1 x 32 vertical gradient: 55% black at the bottom fading to clear at the top.
    private static Texture2D GetBottomShadeTexture()
    {
        if (s_bottomShadeTexture != null)
            return s_bottomShadeTexture;

        const int height = 32;
        var pixels = new Color32[height];
        for (int y = 0; y < height; y++)
        {
            float t = y / (float)(height - 1);
            float alpha = 0.55f * (1f - Mathf.SmoothStep(0f, 1f, t));
            pixels[y] = new Color32(0, 0, 0, (byte)Mathf.RoundToInt(alpha * 255f));
        }

        s_bottomShadeTexture = new Texture2D(1, height, TextureFormat.RGBA32, false)
        {
            name = "VideoBadgeShade",
            wrapMode = TextureWrapMode.Clamp,
            filterMode = FilterMode.Bilinear
        };
        s_bottomShadeTexture.SetPixels32(pixels);
        s_bottomShadeTexture.Apply(false, true);
        return s_bottomShadeTexture;
    }

    private void OnDisable()
    {
        CancelThumbnailLoad();
    }

    private void OnDestroy()
    {
        CancelThumbnailLoad();
    }

    private void CancelThumbnailLoad()
    {
        if (_loadCancellation == null)
            return;

        _loadCancellation.Cancel();
        _loadCancellation.Dispose();
        _loadCancellation = null;
    }
}