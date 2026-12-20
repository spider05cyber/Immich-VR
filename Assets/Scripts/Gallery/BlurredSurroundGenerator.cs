using System;
using System.Collections.Generic;
using UnityEngine;

/// <summary>
/// Produces a heavily blurred copy of a photo for the peripheral surround
/// (and the spatial photo's soft edge), once per photo, cached by asset key.
///
/// How:
/// 1. Halve the photo with bilinear Graphics.Blit down to a small working
///    size (cheap, removes detail).
/// 2. Run a separable 9-tap Gaussian (Hidden/Immich/SoftBlur) horizontally
///    and vertically a few times with growing spread — a wide, smooth blur.
/// 3. Upsample in bilinear steps to the output size, so when the texture is
///    stretched across metres of immersive surround it stays smooth instead
///    of showing the blocky "pixel" steps a tiny texture produces.
///
/// If the blur shader can't be loaded, falls back to the old down/up-sample
/// only method (softer than nothing, but blockier).
///
/// The output uses Mirror wrap so UVs outside 0..1 (the surround extends past
/// the photo's edges) reflect the picture instead of smearing the edge pixel.
/// </summary>
public class BlurredSurroundGenerator : IDisposable
{
    public const string BlurShaderResourcePath = "SpatialShaders/SoftBlur";

    private readonly int _outputLongSide;
    private readonly int _workLongSide;
    private readonly int _blurPasses;
    private readonly float _blurSpread;
    private readonly int _maxCachedEntries;

    private readonly Dictionary<string, RenderTexture> _cache = new Dictionary<string, RenderTexture>();
    private readonly List<string> _usageOrder = new List<string>(); // oldest first

    private Material _blurMaterial;
    private bool _triedLoadingShader;

    private static readonly int BlurDirectionId = Shader.PropertyToID("_BlurDirection");

    /// <param name="outputLongSide">Long side of the final texture. Higher = smoother when stretched.</param>
    /// <param name="workLongSide">Long side the blur runs at. Smaller = blurrier.</param>
    /// <param name="blurPasses">Number of horizontal+vertical Gaussian passes. More = blurrier.</param>
    /// <param name="blurSpread">Texel spread of the first pass (each pass adds this again). More = blurrier.</param>
    public BlurredSurroundGenerator(
        int outputLongSide = 256,
        int maxCachedEntries = 4,
        int workLongSide = 96,
        int blurPasses = 3,
        float blurSpread = 1.5f)
    {
        _outputLongSide = Mathf.Max(16, outputLongSide);
        _workLongSide = Mathf.Clamp(workLongSide, 16, _outputLongSide);
        _blurPasses = Mathf.Max(0, blurPasses);
        _blurSpread = Mathf.Max(0.1f, blurSpread);
        _maxCachedEntries = Mathf.Max(1, maxCachedEntries);
    }

    /// <summary>
    /// Returns the blurred texture for cacheKey, generating it from source if
    /// it isn't cached. The returned RenderTexture is owned by this generator —
    /// don't destroy it.
    /// </summary>
    public RenderTexture GetOrCreate(string cacheKey, Texture source)
    {
        if (source == null || source.width <= 0 || source.height <= 0)
            return null;

        if (!string.IsNullOrEmpty(cacheKey) && _cache.TryGetValue(cacheKey, out RenderTexture cached) && cached != null)
        {
            Touch(cacheKey);
            return cached;
        }

        RenderTexture result = Generate(source);

        if (!string.IsNullOrEmpty(cacheKey))
        {
            _cache[cacheKey] = result;
            Touch(cacheKey);
            EvictIfNeeded();
        }

        return result;
    }

    private RenderTexture Generate(Texture source)
    {
        Vector2Int work = FitLongSide(source.width, source.height, _workLongSide);
        Vector2Int output = FitLongSide(source.width, source.height, _outputLongSide);

        // 1. Halve down to the working size.
        RenderTexture current = DownsampleTo(source, work.x, work.y);

        // 2. Separable Gaussian passes with growing spread.
        Material blur = GetBlurMaterial();
        if (blur != null && _blurPasses > 0)
        {
            RenderTexture other = GetTemp(work.x, work.y);
            for (int pass = 0; pass < _blurPasses; pass++)
            {
                float spread = _blurSpread * (pass + 1);

                blur.SetVector(BlurDirectionId, new Vector4(spread, 0f, 0f, 0f));
                Graphics.Blit(current, other, blur);

                blur.SetVector(BlurDirectionId, new Vector4(0f, spread, 0f, 0f));
                Graphics.Blit(other, current, blur);
            }
            RenderTexture.ReleaseTemporary(other);
        }
        else
        {
            // Fallback: one extra down/up step for some softening.
            RenderTexture half = GetTemp(Mathf.Max(2, work.x / 2), Mathf.Max(2, work.y / 2));
            Graphics.Blit(current, half);
            Graphics.Blit(half, current);
            RenderTexture.ReleaseTemporary(half);
        }

        // 3. Upsample in bilinear steps (each step at most 2x) to the output size.
        while (current.width * 2 < output.x || current.height * 2 < output.y)
        {
            RenderTexture bigger = GetTemp(
                Mathf.Min(output.x, current.width * 2),
                Mathf.Min(output.y, current.height * 2));
            Graphics.Blit(current, bigger);
            RenderTexture.ReleaseTemporary(current);
            current = bigger;
        }

        var result = new RenderTexture(output.x, output.y, 0, RenderTextureFormat.ARGB32)
        {
            name = "BlurredSurround",
            filterMode = FilterMode.Bilinear,
            wrapMode = TextureWrapMode.Mirror,
            useMipMap = false
        };
        result.Create();
        Graphics.Blit(current, result);
        RenderTexture.ReleaseTemporary(current);

        return result;
    }

    private static RenderTexture DownsampleTo(Texture source, int targetWidth, int targetHeight)
    {
        Texture current = source;
        RenderTexture currentTemp = null;
        int w = source.width;
        int h = source.height;

        while (w > targetWidth * 2 || h > targetHeight * 2)
        {
            w = Mathf.Max(targetWidth, w / 2);
            h = Mathf.Max(targetHeight, h / 2);

            RenderTexture next = GetTemp(w, h);
            Graphics.Blit(current, next);

            if (currentTemp != null)
                RenderTexture.ReleaseTemporary(currentTemp);

            currentTemp = next;
            current = next;
        }

        RenderTexture final = GetTemp(targetWidth, targetHeight);
        Graphics.Blit(current, final);

        if (currentTemp != null)
            RenderTexture.ReleaseTemporary(currentTemp);

        return final;
    }

    private static RenderTexture GetTemp(int width, int height)
    {
        RenderTexture rt = RenderTexture.GetTemporary(width, height, 0, RenderTextureFormat.ARGB32);
        rt.filterMode = FilterMode.Bilinear;
        // Mirror, so the blur near the photo's edges matches the Mirror-wrapped output.
        rt.wrapMode = TextureWrapMode.Mirror;
        return rt;
    }

    private static Vector2Int FitLongSide(int width, int height, int longSide)
    {
        float aspect = width / (float)height;
        return aspect >= 1f
            ? new Vector2Int(longSide, Mathf.Max(4, Mathf.RoundToInt(longSide / aspect)))
            : new Vector2Int(Mathf.Max(4, Mathf.RoundToInt(longSide * aspect)), longSide);
    }

    private Material GetBlurMaterial()
    {
        if (_blurMaterial != null || _triedLoadingShader)
            return _blurMaterial;

        _triedLoadingShader = true;
        Shader shader = Resources.Load<Shader>(BlurShaderResourcePath);
        if (shader == null || !shader.isSupported)
        {
            Debug.LogWarning($"[BlurredSurroundGenerator] Blur shader missing or unsupported at Resources/{BlurShaderResourcePath}; using the blockier fallback.");
            return null;
        }

        _blurMaterial = new Material(shader) { name = "SoftBlur (Runtime)" };
        return _blurMaterial;
    }

    private void Touch(string key)
    {
        _usageOrder.Remove(key);
        _usageOrder.Add(key);
    }

    private void EvictIfNeeded()
    {
        while (_usageOrder.Count > _maxCachedEntries)
        {
            string oldest = _usageOrder[0];
            _usageOrder.RemoveAt(0);

            if (_cache.TryGetValue(oldest, out RenderTexture rt))
            {
                if (rt != null)
                    rt.Release();
                UnityEngine.Object.Destroy(rt);
                _cache.Remove(oldest);
            }
        }
    }

    public void Dispose()
    {
        foreach (RenderTexture rt in _cache.Values)
        {
            if (rt != null)
            {
                rt.Release();
                UnityEngine.Object.Destroy(rt);
            }
        }

        _cache.Clear();
        _usageOrder.Clear();

        if (_blurMaterial != null)
        {
            UnityEngine.Object.Destroy(_blurMaterial);
            _blurMaterial = null;
        }
    }
}
