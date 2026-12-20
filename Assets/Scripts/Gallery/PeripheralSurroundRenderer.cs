using UnityEngine;

/// <summary>
/// Builds the soft ring/funnel of blurred photo colour that surrounds the
/// sharp spatial photo, and owns its extent and curvature.
///
/// The ring runs from the photo rect's edge (inner) outward to a larger rect
/// (outer). Every vertex carries "ring" = 0 at the inner edge .. 1 at the
/// outer edge in UV1, which PeripheralSurround.shader turns into a fade to
/// nothing. UVs are the vertex position mapped onto the photo's 0..1 space,
/// so the blurred texture (Mirror wrap) continues the picture past its edges.
///
/// Shape is live: SetShape(extent, bend) rewrites vertex positions and UVs in
/// place without reallocating, so SpatialImmersionController can call it
/// every frame while growing the soft window edge into the immersive
/// wrap-around. Bend curls the outer parts toward the viewer (-Z).
/// </summary>
[RequireComponent(typeof(MeshFilter), typeof(MeshRenderer))]
public class PeripheralSurroundRenderer : MonoBehaviour
{
    public const string ShaderResourcePath = "SpatialShaders/PeripheralSurround";
    private const string ShaderName = "Immich/PeripheralSurround";

    [Header("Source area")]
    [Tooltip("Same RectTransform SpatialPhotoRenderer uses: the flat photo's rect.")]
    [SerializeField] private RectTransform photoRect;

    [Header("Shape")]
    [Tooltip("How far the surround extends past the photo's edge, in photo-widths.")]
    [SerializeField, Min(0.01f)] private float extentInWidths = 0.35f;

    [Tooltip("Maximum bend toward the viewer at full curvature (1), as a fraction of the extent. Used by SetCurvature only.")]
    [SerializeField, Min(0f)] private float maxBendInExtents = 1.5f;

    [Tooltip("Initial curvature 0..1.")]
    [SerializeField, Range(0f, 1f)] private float curvature = 0.25f;

    [Header("Mesh density")]
    [SerializeField, Range(8, 96)] private int segmentsAlongLongSide = 48;
    [SerializeField, Range(4, 48)] private int ringCount = 16;

    [Header("Blur")]
    [Tooltip("Long side in pixels of the final blurred texture. Higher = smoother (less pixelly) when stretched across the immersive view.")]
    [SerializeField, Range(64, 1024)] private int blurOutputResolution = 256;
    [Tooltip("Long side in pixels the blur is computed at. Smaller = blurrier.")]
    [SerializeField, Range(16, 256)] private int blurWorkResolution = 96;
    [Tooltip("Gaussian blur passes. More = blurrier.")]
    [SerializeField, Range(0, 8)] private int blurPasses = 3;
    [Tooltip("Blur spread per pass, in work-resolution pixels. More = blurrier.")]
    [SerializeField, Range(0.5f, 4f)] private float blurSpread = 1.5f;

    private static readonly int MainTexId = Shader.PropertyToID("_MainTex");
    private static readonly int OpacityId = Shader.PropertyToID("_Opacity");

    private MeshFilter _meshFilter;
    private MeshRenderer _meshRenderer;
    private Mesh _mesh;
    private Material _materialInstance;
    private BlurredSurroundGenerator _blur;

    // Cached per Build so SetShape can rewrite geometry without reallocating.
    private Vector3[] _vertices;
    private Vector2[] _uv0;
    private float[] _ringFractions;
    private Vector2[] _innerPoints;   // per perimeter point
    private Vector2[] _outerOffsets;  // per perimeter point, for an extent of 1 local unit
    private int _perimeterCount;
    private Vector2 _photoMin;
    private float _photoWidth;
    private float _photoHeight;
    private float _planeZ;
    private float _extentWidths;
    private float _bendWidths;
    private float _opacity = 1f;

    /// <summary>The blurred copy of the current photo (owned by this component; don't destroy).</summary>
    public Texture BlurredTexture { get; private set; }

    public RectTransform PhotoRect => photoRect;

    private void Awake()
    {
        EnsureComponents();
        if (_mesh == null && _meshRenderer != null)
            _meshRenderer.enabled = false;
    }

    private void EnsureComponents()
    {
        if (_meshFilter == null) _meshFilter = GetComponent<MeshFilter>();
        if (_meshRenderer == null) _meshRenderer = GetComponent<MeshRenderer>();
        if (_blur == null)
            _blur = new BlurredSurroundGenerator(blurOutputResolution, 4, blurWorkResolution, blurPasses, blurSpread);
    }

    private void OnDestroy()
    {
        Clear();
        _blur?.Dispose();

        if (_materialInstance != null)
            Destroy(_materialInstance);
    }

    public void SetPhotoRect(RectTransform rect) => photoRect = rect;

    /// <summary>
    /// Builds the surround for this photo. assetKey is the cache key for the
    /// blurred texture (use the Immich asset id) so revisiting a photo skips
    /// the blur. Returns false if inputs/rect are unusable.
    /// </summary>
    public bool Build(Texture2D colorTexture, string assetKey)
    {
        EnsureComponents();

        if (colorTexture == null)
        {
            Debug.LogWarning("[PeripheralSurroundRenderer] Build needs the color texture.");
            return false;
        }

        if (photoRect == null)
        {
            Debug.LogWarning("[PeripheralSurroundRenderer] Assign Photo Rect (the RawImage's RectTransform).");
            return false;
        }

        var corners = new Vector3[4]; // BL, TL, TR, BR
        photoRect.GetWorldCorners(corners);
        Vector3 bl = transform.InverseTransformPoint(corners[0]);
        Vector3 tr = transform.InverseTransformPoint(corners[2]);

        float width = tr.x - bl.x;
        float height = tr.y - bl.y;
        if (width <= 1e-5f || height <= 1e-5f)
        {
            Debug.LogWarning("[PeripheralSurroundRenderer] Photo rect has no size yet; skipping build.");
            return false;
        }

        RenderTexture blurred = _blur.GetOrCreate(assetKey, colorTexture);
        if (blurred == null)
            return false;

        BlurredTexture = blurred;
        _planeZ = bl.z;
        _photoMin = new Vector2(bl.x, bl.y);
        _photoWidth = width;
        _photoHeight = height;

        int segX, segY;
        if (width >= height)
        {
            segX = segmentsAlongLongSide;
            segY = Mathf.Max(2, Mathf.RoundToInt(segmentsAlongLongSide * height / width));
        }
        else
        {
            segY = segmentsAlongLongSide;
            segX = Mathf.Max(2, Mathf.RoundToInt(segmentsAlongLongSide * width / height));
        }

        _perimeterCount = 2 * (segX + segY);
        int ringVertexCount = ringCount + 1;

        Rect inner = new Rect(bl.x, bl.y, width, height);
        Rect outerUnit = new Rect(bl.x - 1f, bl.y - 1f, width + 2f, height + 2f);

        _innerPoints = new Vector2[_perimeterCount];
        _outerOffsets = new Vector2[_perimeterCount];
        for (int k = 0; k < _perimeterCount; k++)
        {
            Vector2 pIn = PerimeterPoint(inner, k, segX, segY);
            _innerPoints[k] = pIn;
            _outerOffsets[k] = PerimeterPoint(outerUnit, k, segX, segY) - pIn;
        }

        _vertices = new Vector3[_perimeterCount * ringVertexCount];
        _uv0 = new Vector2[_vertices.Length];
        _ringFractions = new float[_vertices.Length];
        var uv1 = new Vector2[_vertices.Length];

        for (int r = 0; r < ringVertexCount; r++)
        {
            float f = r / (float)ringCount;
            for (int k = 0; k < _perimeterCount; k++)
            {
                int i = r * _perimeterCount + k;
                _ringFractions[i] = f;
                uv1[i] = new Vector2(f, 0f);
            }
        }

        var triangles = new int[_perimeterCount * ringCount * 6];
        int t = 0;
        for (int r = 0; r < ringCount; r++)
        {
            for (int k = 0; k < _perimeterCount; k++)
            {
                int kNext = (k + 1) % _perimeterCount;
                int a = r * _perimeterCount + k;
                int b = r * _perimeterCount + kNext;
                int c = (r + 1) * _perimeterCount + k;
                int d = (r + 1) * _perimeterCount + kNext;

                triangles[t++] = a; triangles[t++] = c; triangles[t++] = d;
                triangles[t++] = a; triangles[t++] = d; triangles[t++] = b;
            }
        }

        _extentWidths = extentInWidths;
        _bendWidths = curvature * maxBendInExtents * extentInWidths;
        ComputeShape();

        if (_mesh == null)
            _mesh = new Mesh { name = "PeripheralSurroundMesh" };
        else
            _mesh.Clear();

        _mesh.indexFormat = _vertices.Length > 65000
            ? UnityEngine.Rendering.IndexFormat.UInt32
            : UnityEngine.Rendering.IndexFormat.UInt16;
        _mesh.MarkDynamic();
        _mesh.vertices = _vertices;
        _mesh.uv = _uv0;
        _mesh.uv2 = uv1;
        _mesh.triangles = triangles;
        _mesh.RecalculateBounds();

        _meshFilter.sharedMesh = _mesh;

        if (EnsureMaterialInstance())
        {
            _materialInstance.SetTexture(MainTexId, blurred);
            _materialInstance.SetFloat(OpacityId, _opacity);
        }

        _meshRenderer.enabled = true;
        return true;
    }

    /// <summary>
    /// Sets how far the surround reaches past the photo edge and how far its
    /// outer rim bends toward the viewer, both in photo-widths. Cheap enough
    /// to call every frame.
    /// </summary>
    public void SetShape(float extentWidths, float bendWidths)
    {
        _extentWidths = Mathf.Max(0.01f, extentWidths);
        _bendWidths = Mathf.Max(0f, bendWidths);

        if (_mesh == null || _vertices == null)
            return;

        ComputeShape();
        _mesh.vertices = _vertices;
        _mesh.uv = _uv0;
        _mesh.RecalculateBounds();
    }

    /// <summary>0..1. Bends the surround toward the viewer, keeping the current extent.</summary>
    public void SetCurvature(float value01)
    {
        curvature = Mathf.Clamp01(value01);
        SetShape(_extentWidths, curvature * maxBendInExtents * _extentWidths);
    }

    /// <summary>0..1 master opacity of the whole surround.</summary>
    public void SetOpacity(float value01)
    {
        _opacity = Mathf.Clamp01(value01);

        if (_materialInstance != null)
            _materialInstance.SetFloat(OpacityId, _opacity);
    }

    public void Clear()
    {
        if (_meshRenderer != null)
            _meshRenderer.enabled = false;

        if (_meshFilter != null)
            _meshFilter.sharedMesh = null;

        if (_mesh != null)
        {
            Destroy(_mesh);
            _mesh = null;
        }

        _vertices = null;
        _uv0 = null;
        _ringFractions = null;
        _innerPoints = null;
        _outerOffsets = null;
        BlurredTexture = null;
    }

    private void ComputeShape()
    {
        float extent = _extentWidths * _photoWidth;
        float maxBend = _bendWidths * _photoWidth;
        int ringVertexCount = _vertices.Length / _perimeterCount;

        for (int r = 0; r < ringVertexCount; r++)
        {
            for (int k = 0; k < _perimeterCount; k++)
            {
                int i = r * _perimeterCount + k;
                float f = _ringFractions[i];
                Vector2 p = _innerPoints[k] + _outerOffsets[k] * (extent * f);

                // Quadratic so the bend starts gently at the photo's edge and
                // curls more toward the outer rim. -Z is toward the viewer.
                _vertices[i] = new Vector3(p.x, p.y, _planeZ - maxBend * f * f);

                // Outside 0..1 the blurred texture's Mirror wrap continues the image.
                _uv0[i] = new Vector2((p.x - _photoMin.x) / _photoWidth, (p.y - _photoMin.y) / _photoHeight);
            }
        }
    }

    // Uses the MeshRenderer's material if it runs Immich/PeripheralSurround;
    // otherwise creates one from the shader in Resources.
    private bool EnsureMaterialInstance()
    {
        if (_materialInstance != null)
            return true;

        Material source = _meshRenderer.sharedMaterial;
        if (source != null && source.shader != null && source.shader.name == ShaderName)
        {
            _materialInstance = new Material(source) { name = source.name + " (Instance)" };
        }
        else
        {
            Shader shader = Resources.Load<Shader>(ShaderResourcePath);
            if (shader == null)
            {
                Debug.LogError($"[PeripheralSurroundRenderer] Shader not found at Resources/{ShaderResourcePath}.");
                return false;
            }
            _materialInstance = new Material(shader) { name = "PeripheralSurround (Runtime)" };
        }

        _meshRenderer.sharedMaterial = _materialInstance;
        return true;
    }

    // k-th point walking the rect perimeter: bottom edge left->right, right
    // edge up, top edge right->left, left edge down. Using the same k on the
    // inner and outer rects keeps corners lined up.
    private static Vector2 PerimeterPoint(Rect rect, int k, int segX, int segY)
    {
        if (k < segX)
            return new Vector2(Mathf.Lerp(rect.xMin, rect.xMax, k / (float)segX), rect.yMin);

        k -= segX;
        if (k < segY)
            return new Vector2(rect.xMax, Mathf.Lerp(rect.yMin, rect.yMax, k / (float)segY));

        k -= segY;
        if (k < segX)
            return new Vector2(Mathf.Lerp(rect.xMax, rect.xMin, k / (float)segX), rect.yMax);

        k -= segX;
        return new Vector2(rect.xMin, Mathf.Lerp(rect.yMax, rect.yMin, k / (float)segY));
    }
}
