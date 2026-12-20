using UnityEngine;

/// <summary>
/// Shows the sharp, depth-displaced "spatial photo".
///
/// Builds a FLAT grid exactly covering the photo's rect, in this object's
/// local space. The Immich/SpatialPhoto shader does the actual displacement
/// in its vertex stage: each vertex is pushed along the ray from a virtual
/// eye point through it, by an amount from the depth map. From the eye the
/// photo looks unchanged; the depth shows up as parallax when the head moves.
///
/// Because the push happens on the GPU:
/// - SetDepthAmount(0..1) can be animated every frame — the "come to life"
///   rise when spatial mode starts, and the fall back to flat when it ends.
/// - The grid only needs rebuilding when the photo rect changes size (window
///   resize). LateUpdate checks for that while AutoFitToRect is on.
///
/// Coordinate notes:
/// - The viewer looks along +Z, so "toward the viewer" is -Z.
/// - Depth Anything gives INVERSE depth: bigger value = closer.
/// </summary>
[RequireComponent(typeof(MeshFilter), typeof(MeshRenderer))]
public class SpatialPhotoRenderer : MonoBehaviour
{
    public const string ShaderResourcePath = "SpatialShaders/SpatialPhoto";
    private const string ShaderName = "Immich/SpatialPhoto";

    [Header("Source area")]
    [Tooltip("The RectTransform the flat photo occupies (the RawImage's rect). The mesh is sized to exactly this.")]
    [SerializeField] private RectTransform photoRect;

    [Header("Mesh")]
    [Tooltip("Vertices along the LONGER side of the photo. 128 gives smooth depth and is still cheap on Quest.")]
    [SerializeField, Range(16, 200)] private int gridResolution = 128;

    [Header("Depth shaping")]
    [Tooltip("Virtual eye distance in photo-widths, in front of the photo plane. Smaller = stronger perspective push.")]
    [SerializeField, Min(0.25f)] private float eyeDistanceInWidths = 2f;

    [Tooltip("Total near-to-far depth range in photo-widths. Mid-depth stays on the photo plane; near parts come toward you, far parts recede.")]
    [SerializeField, Min(0f)] private float depthRangeInWidths = 0.2f;

    [Tooltip("Flip this if the photo looks inside-out (far things pop out instead of in).")]
    [SerializeField] private bool invertDepth = false;

    [Header("Edges")]
    [Tooltip("How far in from the border (in photo heights) the depth fades to flat, so the edge meets the blurred surround with no gap.")]
    [SerializeField, Range(0.001f, 0.5f)] private float edgeTaper = 0.08f;

    [Tooltip("How far in from the border (in photo heights) the photo's colour blends into the blurred surround colour.")]
    [SerializeField, Range(0.001f, 0.5f)] private float edgeFeather = 0.04f;

    /// <summary>
    /// When true, the grid is rebuilt automatically if the photo rect changes
    /// size (window resize). SpatialImmersionController turns this off while
    /// it scales the spatial presenter for the immersive view — otherwise
    /// the scaled-up mesh would "correct" itself back to the window's size.
    /// </summary>
    public bool AutoFitToRect { get; set; } = true;

    public RectTransform PhotoRect => photoRect;
    public float EdgeFeather => edgeFeather;
    public float EdgeTaper => edgeTaper;
    public bool IsShowing => _hasContent && _meshRenderer != null && _meshRenderer.enabled;
    public float DepthAmount => _depthAmount;

    private MeshFilter _meshFilter;
    private MeshRenderer _meshRenderer;
    private Mesh _mesh;
    private Material _material;
    private bool _hasContent;
    private float _depthAmount;
    private Vector2 _builtSize;

    private static readonly int MainTexId = Shader.PropertyToID("_MainTex");
    private static readonly int DepthTexId = Shader.PropertyToID("_DepthTex");
    private static readonly int BlurTexId = Shader.PropertyToID("_BlurTex");
    private static readonly int DepthAmountId = Shader.PropertyToID("_DepthAmount");
    private static readonly int DepthRangeId = Shader.PropertyToID("_DepthRange");
    private static readonly int EyePosId = Shader.PropertyToID("_EyePosOS");
    private static readonly int AspectId = Shader.PropertyToID("_Aspect");
    private static readonly int EdgeTaperId = Shader.PropertyToID("_EdgeTaper");
    private static readonly int EdgeFeatherId = Shader.PropertyToID("_EdgeFeather");

    private void Awake()
    {
        EnsureComponents();
        if (!_hasContent && _meshRenderer != null)
            _meshRenderer.enabled = false;
    }

    private void EnsureComponents()
    {
        if (_meshFilter == null) _meshFilter = GetComponent<MeshFilter>();
        if (_meshRenderer == null) _meshRenderer = GetComponent<MeshRenderer>();
    }

    private void OnDestroy()
    {
        if (_mesh != null)
            Destroy(_mesh);

        if (_material != null)
            Destroy(_material);
    }

    public void SetPhotoRect(RectTransform rect) => photoRect = rect;

    /// <summary>
    /// Shows the spatial photo. depthTexture is the Depth Anything output;
    /// blurredTexture is the same soft copy the surround uses (pass null to
    /// blend edges toward the photo itself). Starts at the current depth
    /// amount — call SetDepthAmount to animate it.
    /// </summary>
    public bool Show(Texture colorTexture, Texture depthTexture, Texture blurredTexture)
    {
        EnsureComponents();

        if (colorTexture == null || depthTexture == null)
        {
            Debug.LogWarning("[SpatialPhotoRenderer] Show needs both a color and a depth texture.");
            return false;
        }

        if (photoRect == null)
        {
            Debug.LogWarning("[SpatialPhotoRenderer] Assign Photo Rect (the RawImage's RectTransform).");
            return false;
        }

        if (!EnsureMaterial())
            return false;

        if (!RebuildGrid())
            return false;

        depthTexture.wrapMode = TextureWrapMode.Clamp;
        depthTexture.filterMode = FilterMode.Bilinear;

        _material.SetTexture(MainTexId, colorTexture);
        _material.SetTexture(DepthTexId, depthTexture);
        _material.SetTexture(BlurTexId, blurredTexture != null ? blurredTexture : colorTexture);
        _material.SetFloat(DepthAmountId, _depthAmount);

        _hasContent = true;
        _meshRenderer.enabled = true;
        return true;
    }

    /// <summary>0 = flat, 1 = full depth. Cheap; call every frame while animating.</summary>
    public void SetDepthAmount(float value01)
    {
        _depthAmount = Mathf.Clamp01(value01);
        if (_material != null)
            _material.SetFloat(DepthAmountId, _depthAmount);
    }

    /// <summary>
    /// Overrides the soft-edge widths (in photo heights) without changing the
    /// Inspector values — SpatialImmersionController widens them as the photo
    /// grows into the immersive view, so its rectangular edge dissolves into
    /// the blur. Reset with SetEdges(EdgeFeather, EdgeTaper).
    /// </summary>
    public void SetEdges(float featherHeights, float taperHeights)
    {
        if (_material == null)
            return;

        _material.SetFloat(EdgeFeatherId, Mathf.Clamp(featherHeights, 0.001f, 0.5f));
        _material.SetFloat(EdgeTaperId, Mathf.Clamp(taperHeights, 0.001f, 0.5f));
    }

    /// <summary>Hides the mesh and drops its texture references (e.g. when the photo changes).</summary>
    public void Clear()
    {
        _hasContent = false;
        _depthAmount = 0f;

        if (_meshRenderer != null)
            _meshRenderer.enabled = false;

        if (_material != null)
        {
            _material.SetTexture(MainTexId, null);
            _material.SetTexture(DepthTexId, null);
            _material.SetTexture(BlurTexId, null);
            _material.SetFloat(DepthAmountId, 0f);
        }
    }

    private void LateUpdate()
    {
        if (!_hasContent || !AutoFitToRect || photoRect == null)
            return;

        Vector2 size = MeasureRectInLocalSpace(out _, out _);
        if (size.x <= 1e-5f || size.y <= 1e-5f)
            return;

        // Rebuild only on a real size change (>0.5%), not floating-point noise.
        if (Mathf.Abs(size.x - _builtSize.x) > _builtSize.x * 0.005f ||
            Mathf.Abs(size.y - _builtSize.y) > _builtSize.y * 0.005f)
        {
            RebuildGrid();
        }
    }

    private Vector2 MeasureRectInLocalSpace(out Vector3 bl, out Vector3 tr)
    {
        var corners = new Vector3[4]; // BL, TL, TR, BR
        photoRect.GetWorldCorners(corners);
        bl = transform.InverseTransformPoint(corners[0]);
        tr = transform.InverseTransformPoint(corners[2]);
        return new Vector2(tr.x - bl.x, tr.y - bl.y);
    }

    private bool RebuildGrid()
    {
        Vector2 size = MeasureRectInLocalSpace(out Vector3 bl, out Vector3 tr);
        float width = size.x;
        float height = size.y;

        if (width <= 1e-5f || height <= 1e-5f)
        {
            Debug.LogWarning("[SpatialPhotoRenderer] Photo rect has no size yet; skipping build.");
            return false;
        }

        int cols, rows;
        if (width >= height)
        {
            cols = gridResolution;
            rows = Mathf.Max(2, Mathf.RoundToInt(gridResolution * height / width));
        }
        else
        {
            rows = gridResolution;
            cols = Mathf.Max(2, Mathf.RoundToInt(gridResolution * width / height));
        }

        int vertsX = cols + 1;
        int vertsY = rows + 1;
        float planeZ = bl.z;

        var vertices = new Vector3[vertsX * vertsY];
        var uvs = new Vector2[vertices.Length];

        for (int y = 0; y < vertsY; y++)
        {
            float v = y / (float)rows;
            for (int x = 0; x < vertsX; x++)
            {
                float u = x / (float)cols;
                int i = y * vertsX + x;
                vertices[i] = new Vector3(Mathf.Lerp(bl.x, tr.x, u), Mathf.Lerp(bl.y, tr.y, v), planeZ);
                uvs[i] = new Vector2(u, v);
            }
        }

        var triangles = new int[cols * rows * 6];
        int t = 0;
        for (int y = 0; y < rows; y++)
        {
            for (int x = 0; x < cols; x++)
            {
                int bottomLeft = y * vertsX + x;
                int bottomRight = bottomLeft + 1;
                int topLeft = bottomLeft + vertsX;
                int topRight = topLeft + 1;

                triangles[t++] = bottomLeft; triangles[t++] = topLeft; triangles[t++] = topRight;
                triangles[t++] = bottomLeft; triangles[t++] = topRight; triangles[t++] = bottomRight;
            }
        }

        if (_mesh == null)
            _mesh = new Mesh { name = "SpatialPhotoMesh" };
        else
            _mesh.Clear();

        _mesh.indexFormat = vertices.Length > 65000
            ? UnityEngine.Rendering.IndexFormat.UInt32
            : UnityEngine.Rendering.IndexFormat.UInt16;
        _mesh.vertices = vertices;
        _mesh.uv = uvs;
        _mesh.triangles = triangles;

        float depthRange = depthRangeInWidths * width;

        // The shader moves vertices off the plane, so widen the bounds by the
        // full depth range or Unity may cull the mesh while it's still visible.
        var center = new Vector3((bl.x + tr.x) * 0.5f, (bl.y + tr.y) * 0.5f, planeZ);
        _mesh.bounds = new Bounds(center, new Vector3(width * 1.2f, height * 1.2f, depthRange * 2f + 0.001f));

        _meshFilter.sharedMesh = _mesh;
        _builtSize = size;

        if (_material != null)
        {
            Vector3 eye = new Vector3(center.x, center.y, planeZ - eyeDistanceInWidths * width);
            _material.SetVector(EyePosId, eye);
            _material.SetFloat(DepthRangeId, depthRange * (invertDepth ? -1f : 1f));
            _material.SetFloat(AspectId, width / height);
            _material.SetFloat(EdgeTaperId, edgeTaper);
            _material.SetFloat(EdgeFeatherId, edgeFeather);
        }

        return true;
    }

    // Uses the MeshRenderer's material if it already runs Immich/SpatialPhoto;
    // otherwise creates one from the shader in Resources, so the scene doesn't
    // need a hand-made material asset.
    private bool EnsureMaterial()
    {
        if (_material != null)
            return true;

        Material source = _meshRenderer.sharedMaterial;
        if (source != null && source.shader != null && source.shader.name == ShaderName)
        {
            _material = new Material(source) { name = source.name + " (Instance)" };
        }
        else
        {
            Shader shader = Resources.Load<Shader>(ShaderResourcePath);
            if (shader == null)
            {
                Debug.LogError($"[SpatialPhotoRenderer] Shader not found at Resources/{ShaderResourcePath}.");
                return false;
            }
            _material = new Material(shader) { name = "SpatialPhoto (Runtime)" };
        }

        _meshRenderer.sharedMaterial = _material;
        return true;
    }
}
