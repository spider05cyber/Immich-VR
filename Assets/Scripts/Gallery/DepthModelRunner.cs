using System;
using System.Threading;
using System.Threading.Tasks;

using UnityEngine;

/// <summary>
/// Owns the Sentis model/worker for Depth Anything V2 Small and does the
/// preprocess -> infer -> postprocess work for one photo. Deliberately knows
/// nothing about caching or cancellation policy across *requests* — that's
/// PhotoDepthService's job, which owns one of these. Keeping this split
/// means swapping models/backends later only touches this file.
///
/// NOTE ON API STABILITY: Sentis's exact surface (Worker vs IWorker,
/// TextureConverter method names, Tensor&lt;float&gt; vs Tensor,
/// DownloadToArray vs other readback calls) has changed across package
/// versions (2.4/2.5/2.6 all differ slightly). The calls below match the
/// current Worker/TextureConverter-based pattern — if something here
/// doesn't compile against your installed version, it's almost certainly
/// one of the calls flagged below with a NOTE; the overall shape (load
/// model, create worker, texture-&gt;tensor, schedule, async readback,
/// tensor-&gt;texture, dispose) won't have changed.
/// </summary>
public class DepthModelRunner : IDisposable
{
    // Depth Anything V2's ViT backbone tiles the image into 14x14 patches,
    // so the working resolution has to be a multiple of 14. 518 (=37*14) is
    // the model's own default. Drop this if Quest frame-time/VRAM doesn't
    // allow it once you're actually measuring — nothing else here assumes
    // this exact value, it's only used below.
    private const int InputSize = 518;

    // How many model layers to run before yielding a frame. 
    private const int LayersPerFrame = 2;

    private readonly Unity.InferenceEngine.Model _model;
    private readonly Unity.InferenceEngine.Worker _worker;

    public DepthModelRunner(Unity.InferenceEngine.ModelAsset modelAsset, Unity.InferenceEngine.BackendType backendType = Unity.InferenceEngine.BackendType.GPUCompute)
    {
        if (modelAsset == null)
            throw new ArgumentNullException(nameof(modelAsset));

        _model = Unity.InferenceEngine.ModelLoader.Load(modelAsset);
        _worker = new Unity.InferenceEngine.Worker(_model, backendType);
    }

    /// <summary>
    /// Runs depth inference once on sourceTexture. Letterboxes into a square
    /// InputSize x InputSize working resolution (preserving aspect ratio),
    /// infers, then crops the output back down to drop the letterbox
    /// padding — so the depth texture handed back has the same aspect ratio
    /// as sourceTexture, not the model's square working resolution.
    /// </summary>
    public async Task<Texture2D> RunAsync(Texture2D sourceTexture, CancellationToken token)
    {
        if (sourceTexture == null)
            throw new ArgumentNullException(nameof(sourceTexture));

        RenderTexture letterboxed = null;
        Unity.InferenceEngine.Tensor<float> inputTensor = null;
        Unity.InferenceEngine.Tensor<float> outputTensor = null;
        Unity.InferenceEngine.Tensor<float> cpuTensor = null;

        try
        {
            letterboxed = BuildLetterboxedInput(sourceTexture, out RectInt contentRect);
            token.ThrowIfCancellationRequested();

            // NOTE: ToTensor's exact overload (channel count/order,
            // normalization) is one of the more version-sensitive calls.
            inputTensor = Unity.InferenceEngine.TextureConverter.ToTensor(letterboxed, InputSize, InputSize, 3);

            // ScheduleIterable instead of Schedule: Schedule submits the
            // WHOLE ViT in one go, which on Quest hogs the GPU for the full
            // inference and freezes rendering. Stepping a few layers per
            // frame spreads that cost out so the headset keeps rendering.
            var steps = _worker.ScheduleIterable(inputTensor);
            int layersThisFrame = 0;
            while (steps.MoveNext())
            {
                if (++layersThisFrame >= LayersPerFrame)
                {
                    layersThisFrame = 0;
                    await Awaitable.NextFrameAsync(token);
                }
            }

            // NOTE: PeekOutput()'s return type/cast is version-sensitive.
            // PeekOutput is owned by the worker — do NOT dispose it.
            outputTensor = _worker.PeekOutput() as Unity.InferenceEngine.Tensor<float>;
            if (outputTensor == null)
                throw new InvalidOperationException("Depth model produced no usable output tensor.");

            // Async readback into a CPU-side CLONE. The old code awaited this
            // but threw the clone away, then called DownloadToArray on the
            // original GPU tensor — a blocking sync readback that stalled the
            // frame anyway.
            cpuTensor = await outputTensor.ReadbackAndCloneAsync();
            token.ThrowIfCancellationRequested();

            // Heavy per-pixel work (min/max, normalize, flip, crop) runs on a
            // background thread; only the final texture upload is main-thread.
            float[] data = cpuTensor.DownloadToArray();
            Color32[] pixels = await Task.Run(
                () => BuildCroppedDepthPixels(data, InputSize, InputSize, contentRect), token);
            token.ThrowIfCancellationRequested();

            var texture = new Texture2D(contentRect.width, contentRect.height, TextureFormat.RGBA32, false);
            texture.SetPixels32(pixels);
            texture.Apply();
            return texture;
        }
        finally
        {
            inputTensor?.Dispose();
            cpuTensor?.Dispose();
            if (letterboxed != null)
                RenderTexture.ReleaseTemporary(letterboxed);
        }
    }

    // Depth clean-up for mesh displacement (see BuildCroppedDepthPixels).
    // Percentiles: ignore the most extreme 2% at each end when scaling to
    // 0..1, so a few outlier pixels don't flatten the rest of the photo.
    private const float LowPercentile = 0.02f;
    private const float HighPercentile = 0.98f;
    // Grow nearer (brighter) regions outward by this many pixels. Depth maps
    // put object edges slightly inside the real edge; without this, the
    // stretched triangles at a depth jump land ON the foreground (smeared
    // faces). Dilating moves that stretch onto the background instead.
    private const int ForegroundDilateRadius = 2;
    // Box-blur radius and passes. Two passes approximate a Gaussian and
    // remove the blocky/noisy steps that read as "rubber sheet" ripples.
    private const int SmoothRadius = 2;
    private const int SmoothPasses = 2;

    /// Crops out the letterbox padding, flips tensor row order (row-0-top)
    /// to Texture2D order (row-0-bottom), then cleans the depth up for mesh
    /// displacement: percentile normalisation to 0..1, foreground dilation
    /// and smoothing. Pure array work — safe off the main thread.
    private static Color32[] BuildCroppedDepthPixels(float[] data, int width, int height, RectInt contentRect)
    {
        int w = contentRect.width;
        int h = contentRect.height;
        var depth = new float[w * h];

        for (int y = 0; y < h; y++)
        {
            // y is in bottom-left-origin space; tensor row = height-1-(rect.y+y)
            int srcRow = (height - 1 - (contentRect.y + y)) * width + contentRect.x;
            Array.Copy(data, srcRow, depth, y * w, w);
        }

        NormalizeByPercentile(depth, LowPercentile, HighPercentile);

        var scratch = new float[depth.Length];
        if (ForegroundDilateRadius > 0)
        {
            MaxFilterHorizontal(depth, scratch, w, h, ForegroundDilateRadius);
            MaxFilterVertical(scratch, depth, w, h, ForegroundDilateRadius);
        }

        for (int pass = 0; pass < SmoothPasses; pass++)
        {
            BoxBlurHorizontal(depth, scratch, w, h, SmoothRadius);
            BoxBlurVertical(scratch, depth, w, h, SmoothRadius);
        }

        var result = new Color32[depth.Length];
        for (int i = 0; i < depth.Length; i++)
        {
            byte v = (byte)(Math.Min(Math.Max(depth[i], 0f), 1f) * 255f + 0.5f);
            result[i] = new Color32(v, v, v, 255);
        }
        return result;
    }

    private static void NormalizeByPercentile(float[] values, float lowPercentile, float highPercentile)
    {
        // Sample at most ~20k values so the sort stays cheap on large maps.
        int step = Math.Max(1, values.Length / 20000);
        var sample = new float[(values.Length + step - 1) / step];
        for (int i = 0, j = 0; i < values.Length && j < sample.Length; i += step, j++)
            sample[j] = values[i];
        Array.Sort(sample);

        float low = sample[(int)((sample.Length - 1) * lowPercentile)];
        float high = sample[(int)((sample.Length - 1) * highPercentile)];
        float range = Math.Max(high - low, 1e-6f);

        for (int i = 0; i < values.Length; i++)
            values[i] = Math.Min(Math.Max((values[i] - low) / range, 0f), 1f);
    }

    private static void MaxFilterHorizontal(float[] src, float[] dst, int w, int h, int r)
    {
        for (int y = 0; y < h; y++)
        {
            int row = y * w;
            for (int x = 0; x < w; x++)
            {
                float m = src[row + x];
                int x0 = Math.Max(0, x - r), x1 = Math.Min(w - 1, x + r);
                for (int k = x0; k <= x1; k++)
                    if (src[row + k] > m) m = src[row + k];
                dst[row + x] = m;
            }
        }
    }

    private static void MaxFilterVertical(float[] src, float[] dst, int w, int h, int r)
    {
        for (int y = 0; y < h; y++)
        {
            int y0 = Math.Max(0, y - r), y1 = Math.Min(h - 1, y + r);
            for (int x = 0; x < w; x++)
            {
                float m = src[y * w + x];
                for (int k = y0; k <= y1; k++)
                    if (src[k * w + x] > m) m = src[k * w + x];
                dst[y * w + x] = m;
            }
        }
    }

    // Running-sum box blurs with clamped edges: O(pixels) regardless of radius.
    private static void BoxBlurHorizontal(float[] src, float[] dst, int w, int h, int r)
    {
        float norm = 1f / (2 * r + 1);
        for (int y = 0; y < h; y++)
        {
            int row = y * w;
            float sum = 0f;
            for (int k = -r; k <= r; k++)
                sum += src[row + Math.Min(Math.Max(k, 0), w - 1)];

            for (int x = 0; x < w; x++)
            {
                dst[row + x] = sum * norm;
                int add = Math.Min(x + r + 1, w - 1);
                int remove = Math.Max(x - r, 0);
                sum += src[row + add] - src[row + remove];
            }
        }
    }

    private static void BoxBlurVertical(float[] src, float[] dst, int w, int h, int r)
    {
        float norm = 1f / (2 * r + 1);
        for (int x = 0; x < w; x++)
        {
            float sum = 0f;
            for (int k = -r; k <= r; k++)
                sum += src[Math.Min(Math.Max(k, 0), h - 1) * w + x];

            for (int y = 0; y < h; y++)
            {
                dst[y * w + x] = sum * norm;
                int add = Math.Min(y + r + 1, h - 1);
                int remove = Math.Max(y - r, 0);
                sum += src[add * w + x] - src[remove * w + x];
            }
        }
    }

    /// <summary>
    /// Resizes sourceTexture into an InputSize x InputSize RenderTexture,
    /// preserving aspect ratio and padding with black (letterbox). Uses
    /// Graphics.Blit (scale into an intermediate RT) + Graphics.CopyTexture
    /// (stamp that into the padded canvas at the right offset) — both are
    /// standard GPU-blit APIs, unlike the legacy GL.PushMatrix/LoadPixelMatrix
    /// /DrawTexture immediate-mode path this used to use, which is an
    /// Editor/desktop-era API known to misbehave (including hangs) on mobile
    /// Vulkan renderers like Quest's.
    ///
    /// Returns contentRect: where the real image ended up, in InputSize-space
    /// pixels, using the SAME bottom-left-origin convention as
    /// Texture2D.GetPixels/Graphics.CopyTexture — so the caller can crop the
    /// padding back out with no extra flip math. (Centering math happens to
    /// be identical whether you call the origin top or bottom, since the
    /// padding is symmetric either way — but downstream code needs to agree
    /// on which convention these coordinates are in, and this is it.)
    /// </summary>
    private static RenderTexture BuildLetterboxedInput(Texture2D source, out RectInt contentRect)
    {
        float scale = Mathf.Min(InputSize / (float)source.width, InputSize / (float)source.height);
        int drawWidth = Mathf.Max(1, Mathf.RoundToInt(source.width * scale));
        int drawHeight = Mathf.Max(1, Mathf.RoundToInt(source.height * scale));
        int offsetX = (InputSize - drawWidth) / 2;
        int offsetY = (InputSize - drawHeight) / 2;

        RenderTexture scaled = RenderTexture.GetTemporary(drawWidth, drawHeight, 0, RenderTextureFormat.ARGB32);
        Graphics.Blit(source, scaled);

        RenderTexture padded = RenderTexture.GetTemporary(InputSize, InputSize, 0, RenderTextureFormat.ARGB32);
        RenderTexture previousActive = RenderTexture.active;
        RenderTexture.active = padded;
        GL.Clear(true, true, Color.black); // plain clear — not the risky immediate-mode path, safe everywhere
        RenderTexture.active = previousActive;

        Graphics.CopyTexture(
            scaled, 0, 0, 0, 0, drawWidth, drawHeight,
            padded, 0, 0, offsetX, offsetY);

        RenderTexture.ReleaseTemporary(scaled);

        contentRect = new RectInt(offsetX, offsetY, drawWidth, drawHeight);
        return padded;
    }

    /// <summary>
    /// Depth Anything outputs relative INVERSE depth — larger value means
    /// CLOSER to the camera, not farther. Normalized to 0..1 here for
    /// storage; anything consuming this texture later (mesh displacement)
    /// needs to remember that direction rather than assuming "bigger =
    /// farther away."
    ///
    /// Uses RGBA32, not RFloat — RFloat is single-channel, so setting a
    /// Color(v,v,v,1) on one would silently keep only the R value and drop
    /// G/B, which is exactly why this showed up red. Also flips rows during
    /// the copy: the tensor's data is laid out row-0-at-top (standard for
    /// image tensors), while Texture2D.SetPixels/SetPixels32 expect
    /// row-0-at-bottom — copying straight across without this flip is why
    /// it came out upside down.
    ///
    /// If it's STILL upside down after this, the flip direction was
    /// actually needed on the other side of this assumption — swap
    /// srcRowStart/dstRowStart below (i.e. remove the flip here) rather than
    /// adding a second one elsewhere.
    /// </summary>
    private static Texture2D TensorToDepthTexture(Unity.InferenceEngine.Tensor<float> tensor, int width, int height)
    {
        // NOTE: DownloadToArray's exact name is another version-sensitive
        // spot — some versions expose this as ToReadOnlyArray or similar.
        float[] data = tensor.DownloadToArray();

        float min = float.MaxValue, max = float.MinValue;
        for (int i = 0; i < data.Length; i++)
        {
            if (data[i] < min) min = data[i];
            if (data[i] > max) max = data[i];
        }

        float range = Mathf.Max(max - min, 1e-6f);

        var texture = new Texture2D(width, height, TextureFormat.RGBA32, false);
        var pixels = new Color32[data.Length];

        for (int y = 0; y < height; y++)
        {
            int srcRowStart = y * width;
            int dstRowStart = (height - 1 - y) * width; // row-0-top (tensor) -> row-0-bottom (Texture2D)

            for (int x = 0; x < width; x++)
            {
                float normalized = Mathf.Clamp01((data[srcRowStart + x] - min) / range);
                byte v = (byte)Mathf.RoundToInt(normalized * 255f);
                pixels[dstRowStart + x] = new Color32(v, v, v, 255);
            }
        }

        texture.SetPixels32(pixels);
        texture.Apply();
        return texture;
    }

    /// Crops the square depth texture down to contentRect (dropping the
    /// letterbox padding). contentRect is already bottom-left-origin (see
    /// BuildLetterboxedInput), matching GetPixels' own convention directly —
    /// no flip needed here.
    private static Texture2D CropToContentRect(Texture2D square, RectInt contentRect)
    {
        var cropped = new Texture2D(contentRect.width, contentRect.height, TextureFormat.RGBA32, false);
        Color32[] pixels = square.GetPixels32();

        var croppedPixels = new Color32[contentRect.width * contentRect.height];
        for (int y = 0; y < contentRect.height; y++)
        {
            int srcRow = (contentRect.y + y) * square.width + contentRect.x;
            int dstRow = y * contentRect.width;
            Array.Copy(pixels, srcRow, croppedPixels, dstRow, contentRect.width);
        }

        cropped.SetPixels32(croppedPixels);
        cropped.Apply();
        return cropped;
    }

    /// <summary>
    /// Runs one throwaway inference on a blank texture, purely to force
    /// whatever one-time cost Sentis's backend pays on its first real
    /// Schedule() call (compute shader compilation, etc.) to happen now
    /// instead of on the user's first SpatialButton press. Call this once,
    /// early (e.g. scene load), off the critical path — not a guarantee the
    /// freeze you saw WAS this cost rather than the GL bug above, but it's
    /// the way to find out: if pressing the button is still slow after a
    /// warm-up had time to finish, the GL fix was the real cause; if it's
    /// now fast, this was.
    /// </summary>
    public async Task WarmUpAsync(CancellationToken token)
    {
        var blank = new Texture2D(64, 64, TextureFormat.RGBA32, false);
        try
        {
            await RunAsync(blank, token);
        }
        finally
        {
            UnityEngine.Object.Destroy(blank);
        }
    }

    public void Dispose()
    {
        _worker?.Dispose();
    }
}