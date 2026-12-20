using UnityEngine;
using UnityEngine.UI;

/// <summary>
/// Draws a 360 (equirectangular) panorama two ways, both with the
/// Immich/Equirect shader, which picks colours by viewing direction:
/// - Portal: a quad exactly over the viewer window's masked photo area, with
///   the same rounded corners. It's viewed from a fixed virtual eye in front
///   of the window (not your head), so the picture holds still when you move
///   your head; Yaw spins it left/right (horizon stays level).
/// - Sphere: a large sphere centred on your head for the immersive view,
///   revealed through a soft-edged circle (cone) that can grow from the
///   window's size to all around you.
///
/// OriginBlend moves the viewpoint both use from the virtual eye (0, window
/// view) to your real head (1, immersive). Because portal and sphere always
/// share the same viewpoint and orientation, they show identical pixels
/// where they overlap, so the window opens out into the sphere with no jump.
///
/// Creates its own GameObjects and materials; nothing to set up in the scene.
/// </summary>
public class PanoramaRenderer : MonoBehaviour
{
    public const string ShaderResourcePath = "SpatialShaders/Equirect";

    [Header("Window view")]
    [Tooltip("How much of the panorama the window shows across its width, in degrees. Sets the virtual eye's distance from the window.")]
    [SerializeField, Range(30f, 140f)] private float windowFovDegrees = 90f;
    [Tooltip("Corner radius of the panorama in the window, in UI units. -1 = read it from the window's mask sprite automatically.")]
    [SerializeField] private float cornerRadiusOverride = -1f;

    [Header("Immersive sphere")]
    [Tooltip("Radius of the immersive sphere, in metres. Anything that comfortably surrounds you works; it's drawn behind everything else.")]
    [SerializeField, Min(1f)] private float sphereRadius = 50f;
    [SerializeField, Range(16, 128)] private int sphereLongitudeSegments = 64;
    [SerializeField, Range(8, 64)] private int sphereLatitudeSegments = 32;
    [Tooltip("Softness of the reveal circle's edge, in degrees.")]
    [SerializeField, Range(1f, 60f)] private float revealFeatherDegrees = 15f;

    private static readonly int MainTexId = Shader.PropertyToID("_MainTex");
    private static readonly int OpacityId = Shader.PropertyToID("_Opacity");
    private static readonly int ConeAngleId = Shader.PropertyToID("_ConeAngle");
    private static readonly int ConeFeatherId = Shader.PropertyToID("_ConeFeather");
    private static readonly int CenterDirId = Shader.PropertyToID("_CenterDir");
    private static readonly int PanoOriginId = Shader.PropertyToID("_PanoOrigin");
    private static readonly int WorldToPanoId = Shader.PropertyToID("_WorldToPano");
    private static readonly int ZWriteId = Shader.PropertyToID("_ZWrite");
    private static readonly int RectSizeId = Shader.PropertyToID("_RectSize");
    private static readonly int CornerRadiusId = Shader.PropertyToID("_CornerRadius");

    private RectTransform _clipRect;   // the window's masked photo area
    private float _cornerRadius;
    private Texture _panorama;

    private GameObject _portalObject;
    private Mesh _portalMesh;
    private Material _portalMaterial;
    private MeshRenderer _portalRenderer;

    private GameObject _sphereObject;
    private Mesh _sphereMesh;
    private Material _sphereMaterial;
    private MeshRenderer _sphereRenderer;

    private Quaternion _windowRotation = Quaternion.identity;
    private bool _orientationLocked;
    private bool _showing;

    private readonly Vector3[] _corners = new Vector3[4];
    private readonly Vector3[] _portalVertices = new Vector3[4];

    public bool IsShowing => _showing;

    /// <summary>The window area the panorama is drawn in (for drag input).</summary>
    public RectTransform ClipRect => _clipRect;

    /// <summary>Extra left/right turn of the panorama, in degrees (horizon unaffected).</summary>
    public float Yaw { get; set; }

    /// <summary>0 = seen from the fixed virtual eye (window view), 1 = from your head (immersive).</summary>
    public float OriginBlend { get; set; }

    public float WindowFovDegrees => windowFovDegrees;

    /// <summary>Direction from the current viewpoint to the window centre (world), for the reveal cone.</summary>
    public Vector3 WindowDirection { get; private set; } = Vector3.forward;

    /// <summary>Angle (radians) from the window centre to its corners, from the current viewpoint.</summary>
    public float WindowCornerAngle { get; private set; } = 0.8f;

    /// <summary>Angle (radians) from the window centre to its nearest edge, from the current viewpoint.</summary>
    public float WindowEdgeAngle { get; private set; } = 0.5f;

    public float FeatherRadians => revealFeatherDegrees * Mathf.Deg2Rad;

    /// <summary>
    /// Starts showing the panorama in the window. photoRect is the viewer's
    /// photo (RawImage) rect; the portal covers the Mask above it (so it gets
    /// the same rounded corners), or photoRect itself if there's no Mask.
    /// Does not take ownership of the texture.
    /// </summary>
    public bool Show(Texture panorama, RectTransform photoRect)
    {
        if (panorama == null || photoRect == null)
            return false;

        if (!EnsureObjects())
            return false;

        Mask mask = photoRect.GetComponentInParent<Mask>();
        _clipRect = mask != null ? mask.rectTransform : photoRect;
        _cornerRadius = cornerRadiusOverride >= 0f ? cornerRadiusOverride : ReadCornerRadius(mask);

        _panorama = panorama;
        _orientationLocked = false;
        Yaw = 0f;
        OriginBlend = 0f;

        _portalMaterial.SetTexture(MainTexId, panorama);
        _sphereMaterial.SetTexture(MainTexId, panorama);

        _portalObject.transform.SetParent(_clipRect, false);
        _portalObject.transform.localPosition = Vector3.zero;
        _portalObject.transform.localRotation = Quaternion.identity;
        _portalObject.transform.localScale = Vector3.one;

        _portalRenderer.enabled = true;
        _sphereRenderer.enabled = false;
        _showing = true;

        UpdateFrame();
        return true;
    }

    /// <summary>
    /// 0 = window only. Above 0, the sphere is revealed through a circle of
    /// coneAngleRadians around the window. The portal hides once the circle
    /// covers the whole window.
    /// </summary>
    public void SetReveal(float progress01, float coneAngleRadians)
    {
        if (!_showing)
            return;

        bool sphereVisible = progress01 > 0f;
        _sphereRenderer.enabled = sphereVisible;
        _sphereMaterial.SetFloat(ConeAngleId, coneAngleRadians);

        _portalRenderer.enabled = !sphereVisible || coneAngleRadians < WindowCornerAngle;
    }

    /// <summary>Freezes the window's facing (while immersive) or lets the panorama follow the window again.</summary>
    public void LockOrientation(bool locked) => _orientationLocked = locked;

    public void Hide()
    {
        _showing = false;
        _panorama = null;

        if (_portalRenderer != null) _portalRenderer.enabled = false;
        if (_sphereRenderer != null) _sphereRenderer.enabled = false;
        if (_portalMaterial != null) _portalMaterial.SetTexture(MainTexId, null);
        if (_sphereMaterial != null) _sphereMaterial.SetTexture(MainTexId, null);

        if (_portalObject != null)
            _portalObject.transform.SetParent(transform, false);
    }

    private void LateUpdate()
    {
        if (_showing)
            UpdateFrame();
    }

    private void UpdateFrame()
    {
        Camera head = Camera.main;
        Vector3 headPosition = head != null ? head.transform.position : Vector3.zero;

        // Portal quad: exactly the clip rect, a hair toward the viewer.
        Rect rect = _clipRect.rect;
        _portalVertices[0] = new Vector3(rect.xMin, rect.yMin, -0.5f);
        _portalVertices[1] = new Vector3(rect.xMin, rect.yMax, -0.5f);
        _portalVertices[2] = new Vector3(rect.xMax, rect.yMax, -0.5f);
        _portalVertices[3] = new Vector3(rect.xMax, rect.yMin, -0.5f);
        _portalMesh.vertices = _portalVertices;
        _portalMesh.RecalculateBounds();
        _portalMaterial.SetVector(RectSizeId, new Vector4(rect.width, rect.height, 0f, 0f));
        _portalMaterial.SetFloat(CornerRadiusId, _cornerRadius);

        // Window in world space.
        _clipRect.GetWorldCorners(_corners); // BL, TL, TR, BR
        Vector3 centre = (_corners[0] + _corners[2]) * 0.5f;
        float halfWidthWorld = Vector3.Distance(_corners[0], _corners[3]) * 0.5f;

        // Facing: "straight ahead" = the window's facing, horizon kept level.
        if (!_orientationLocked)
        {
            Vector3 forward = Vector3.ProjectOnPlane(_clipRect.forward, Vector3.up);
            if (forward.sqrMagnitude < 1e-6f)
                forward = Vector3.ProjectOnPlane(centre - headPosition, Vector3.up);
            if (forward.sqrMagnitude > 1e-6f)
                _windowRotation = Quaternion.LookRotation(forward.normalized, Vector3.up);
        }

        // Virtual eye: in front of the window centre (toward the viewer, -forward),
        // at the distance that makes the window span windowFovDegrees.
        float eyeDistance = halfWidthWorld / Mathf.Tan(windowFovDegrees * 0.5f * Mathf.Deg2Rad);
        Vector3 virtualEye = centre - _clipRect.forward * eyeDistance;
        Vector3 origin = Vector3.Lerp(virtualEye, headPosition, Mathf.Clamp01(OriginBlend));

        // Window as seen from the current viewpoint (for the reveal cone).
        Vector3 toCentre = centre - origin;
        if (toCentre.sqrMagnitude > 1e-6f)
        {
            WindowDirection = toCentre.normalized;
            WindowCornerAngle = Vector3.Angle(toCentre, _corners[2] - origin) * Mathf.Deg2Rad;
            float halfWidthAngle = Vector3.Angle(toCentre, (_corners[2] + _corners[3]) * 0.5f - origin);
            float halfHeightAngle = Vector3.Angle(toCentre, (_corners[1] + _corners[2]) * 0.5f - origin);
            WindowEdgeAngle = Mathf.Min(halfWidthAngle, halfHeightAngle) * Mathf.Deg2Rad;
        }

        Quaternion panoRotation = _windowRotation * Quaternion.Euler(0f, Yaw, 0f);
        Matrix4x4 worldToPano = Matrix4x4.Rotate(Quaternion.Inverse(panoRotation));
        Vector4 originVec = origin;

        _portalMaterial.SetMatrix(WorldToPanoId, worldToPano);
        _portalMaterial.SetVector(PanoOriginId, originVec);

        _sphereMaterial.SetMatrix(WorldToPanoId, worldToPano);
        _sphereMaterial.SetVector(PanoOriginId, originVec);
        _sphereMaterial.SetVector(CenterDirId, WindowDirection);

        // The sphere is always centred on the head (position only).
        _sphereObject.transform.position = headPosition;
        _sphereObject.transform.rotation = Quaternion.identity;
    }

    // A Mask's rounded corners come from its 9-sliced sprite: the border (in
    // sprite pixels) divided by the Image's pixels-per-unit gives the corner
    // radius in UI units.
    private static float ReadCornerRadius(Mask mask)
    {
        Image image = mask != null ? mask.graphic as Image : null;
        if (image == null || image.sprite == null)
            return 0f;

        Vector4 border = image.sprite.border; // left, bottom, right, top
        float borderPixels = Mathf.Max(Mathf.Max(border.x, border.z), Mathf.Max(border.y, border.w));
        float pixelsPerUnit = image.pixelsPerUnit * Mathf.Max(0.01f, image.pixelsPerUnitMultiplier);
        return pixelsPerUnit > 0f ? borderPixels / pixelsPerUnit : 0f;
    }

    private bool EnsureObjects()
    {
        if (_portalObject != null && _sphereObject != null)
            return true;

        Shader shader = Resources.Load<Shader>(ShaderResourcePath);
        if (shader == null)
        {
            Debug.LogError($"[PanoramaRenderer] Shader not found at Resources/{ShaderResourcePath}.");
            return false;
        }

        // Portal: drawn with the scene geometry (writes depth) so the window's
        // glass behind it doesn't draw over it.
        _portalMaterial = new Material(shader) { name = "PanoramaPortal (Runtime)", renderQueue = 2000 };
        _portalMaterial.SetFloat(ZWriteId, 1f);
        _portalMaterial.SetFloat(OpacityId, 1f);
        _portalMaterial.SetFloat(ConeAngleId, 4f); // > PI: fully revealed
        _portalMaterial.SetFloat(ConeFeatherId, 0.01f);
        _portalMaterial.SetVector(CenterDirId, Vector3.forward);

        _portalMesh = new Mesh { name = "PanoramaPortalMesh" };
        _portalMesh.MarkDynamic();
        _portalMesh.vertices = new Vector3[4];
        _portalMesh.uv = new[] { new Vector2(0f, 0f), new Vector2(0f, 1f), new Vector2(1f, 1f), new Vector2(1f, 0f) };
        _portalMesh.triangles = new[] { 0, 1, 2, 0, 2, 3 };

        _portalObject = new GameObject("PanoramaPortal");
        _portalObject.transform.SetParent(transform, false);
        _portalObject.AddComponent<MeshFilter>().sharedMesh = _portalMesh;
        _portalRenderer = _portalObject.AddComponent<MeshRenderer>();
        _portalRenderer.sharedMaterial = _portalMaterial;
        ConfigureRenderer(_portalRenderer);
        _portalRenderer.enabled = false;

        // Sphere: drawn first, behind everything (Background queue, no depth).
        _sphereMaterial = new Material(shader) { name = "PanoramaSphere (Runtime)", renderQueue = 1000 };
        _sphereMaterial.SetFloat(ZWriteId, 0f);
        _sphereMaterial.SetFloat(OpacityId, 1f);
        _sphereMaterial.SetFloat(ConeAngleId, 0f);
        _sphereMaterial.SetFloat(ConeFeatherId, FeatherRadians);
        _sphereMaterial.SetVector(RectSizeId, Vector4.zero); // no rounded rect

        _sphereMesh = BuildSphere(sphereRadius, sphereLongitudeSegments, sphereLatitudeSegments);

        // Not parented under the UI canvas: it lives in world space around you.
        _sphereObject = new GameObject("PanoramaSphere");
        _sphereObject.AddComponent<MeshFilter>().sharedMesh = _sphereMesh;
        _sphereRenderer = _sphereObject.AddComponent<MeshRenderer>();
        _sphereRenderer.sharedMaterial = _sphereMaterial;
        ConfigureRenderer(_sphereRenderer);
        _sphereRenderer.enabled = false;

        return true;
    }

    private static void ConfigureRenderer(MeshRenderer renderer)
    {
        renderer.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
        renderer.receiveShadows = false;
        renderer.lightProbeUsage = UnityEngine.Rendering.LightProbeUsage.Off;
        renderer.reflectionProbeUsage = UnityEngine.Rendering.ReflectionProbeUsage.Off;
    }

    private static Mesh BuildSphere(float radius, int lonSegments, int latSegments)
    {
        var vertices = new Vector3[(lonSegments + 1) * (latSegments + 1)];
        for (int lat = 0; lat <= latSegments; lat++)
        {
            float theta = Mathf.PI * lat / latSegments; // 0 = top
            float y = Mathf.Cos(theta);
            float ring = Mathf.Sin(theta);
            for (int lon = 0; lon <= lonSegments; lon++)
            {
                float phi = 2f * Mathf.PI * lon / lonSegments;
                vertices[lat * (lonSegments + 1) + lon] =
                    new Vector3(ring * Mathf.Sin(phi), y, ring * Mathf.Cos(phi)) * radius;
            }
        }

        var triangles = new int[lonSegments * latSegments * 6];
        int t = 0;
        for (int lat = 0; lat < latSegments; lat++)
        {
            for (int lon = 0; lon < lonSegments; lon++)
            {
                int a = lat * (lonSegments + 1) + lon;
                int b = a + lonSegments + 1;
                triangles[t++] = a; triangles[t++] = b; triangles[t++] = a + 1;
                triangles[t++] = a + 1; triangles[t++] = b; triangles[t++] = b + 1;
            }
        }

        var mesh = new Mesh { name = "PanoramaSphereMesh" };
        mesh.vertices = vertices;
        mesh.uv = new Vector2[vertices.Length];
        mesh.triangles = triangles;
        // Huge bounds: it surrounds the camera and must never be culled.
        mesh.bounds = new Bounds(Vector3.zero, Vector3.one * radius * 4f);
        return mesh;
    }

    private void OnDestroy()
    {
        if (_portalObject != null) Destroy(_portalObject);
        if (_sphereObject != null) Destroy(_sphereObject);
        if (_portalMesh != null) Destroy(_portalMesh);
        if (_sphereMesh != null) Destroy(_sphereMesh);
        if (_portalMaterial != null) Destroy(_portalMaterial);
        if (_sphereMaterial != null) Destroy(_sphereMaterial);
    }

    /// <summary>
    /// Copies a decoded panorama into a GPU texture suited to 360 viewing:
    /// at most maxWidth wide (default 8192, capped by the device), with
    /// mipmaps and trilinear filtering so distant detail stays smooth, and
    /// horizontal Repeat so the left/right edges meet seamlessly. The caller
    /// owns the result (Release + Destroy when done) and can destroy the
    /// source afterwards.
    /// </summary>
    public static RenderTexture CreatePanoramaTexture(Texture source, int maxWidth = 8192)
    {
        if (source == null)
            return null;

        int limit = Mathf.Min(maxWidth, SystemInfo.maxTextureSize);
        int width = Mathf.Min(source.width, limit);
        int height = Mathf.Max(1, Mathf.RoundToInt(width * source.height / (float)source.width));
        if (height > limit)
        {
            height = limit;
            width = Mathf.Max(1, Mathf.RoundToInt(height * source.width / (float)source.height));
        }

        var result = new RenderTexture(width, height, 0, RenderTextureFormat.ARGB32)
        {
            name = "Panorama",
            useMipMap = true,
            autoGenerateMips = true,
            filterMode = FilterMode.Trilinear,
            anisoLevel = 4,
            wrapModeU = TextureWrapMode.Repeat,
            wrapModeV = TextureWrapMode.Clamp
        };
        result.Create();
        Graphics.Blit(source, result);
        return result;
    }
}
