using System;
using UnityEngine;
using WebP;

/// <summary>
/// Converts thumbnail bytes downloaded from Immich into a Unity Texture2D.
///
/// JPEG and PNG use Unity's built-in decoder. WebP is decoded by the
/// com.netpyoung.webp package (netpyoung/unity.webp), which wraps libwebp.
/// Keep all image-format-specific code here; the API client remains HTTP-only,
/// ThumbnailCache remains cache-only, and GalleryCell remains display-only.
/// </summary>
public static class ThumbnailDecoder
{
  public static Texture2D Decode(byte[] bytes)
  {
    if (bytes == null || bytes.Length == 0)
      throw new ArgumentException("Thumbnail bytes are empty.", nameof(bytes));

    return IsWebP(bytes) ? DecodeWebP(bytes) : DecodeJpegOrPng(bytes);
  }

  private static Texture2D DecodeWebP(byte[] bytes)
  {
    Texture2D texture = Texture2DExt.CreateTexture2DFromWebP(
        bytes,
        lMipmaps: false,
        lLinear: false,
        lError: out Error error);

    if (error != Error.Success || texture == null)
    {
      if (texture != null)
        UnityEngine.Object.Destroy(texture);

      throw new Exception($"WebP thumbnail decode failed: {error}");
    }

    return texture;
  }

  private static Texture2D DecodeJpegOrPng(byte[] bytes)
  {
    Texture2D texture = new Texture2D(
        2,
        2,
        TextureFormat.RGBA32,
        mipChain: false,
        linear: false);

    if (!texture.LoadImage(bytes, markNonReadable: true))
    {
      UnityEngine.Object.Destroy(texture);
      throw new Exception("Unity failed to decode the thumbnail as JPEG or PNG.");
    }

    return texture;
  }

  private static bool IsWebP(byte[] bytes)
  {
    return bytes.Length >= 12 &&
           bytes[0] == (byte)'R' &&
           bytes[1] == (byte)'I' &&
           bytes[2] == (byte)'F' &&
           bytes[3] == (byte)'F' &&
           bytes[8] == (byte)'W' &&
           bytes[9] == (byte)'E' &&
           bytes[10] == (byte)'B' &&
           bytes[11] == (byte)'P';
  }
}