using UnityEngine;

/// <summary>
/// Result of a single depth-generation request. AssetId identifies which
/// Immich asset this belongs to, so a caller that's awaiting one of these
/// can tell whether the user has already switched photos by the time it
/// comes back (compare against whatever's currently loaded before using
/// DepthTexture).
/// </summary>
public class DepthResult
{
    public string AssetId { get; }
    public Texture2D DepthTexture { get; }
    public bool Success { get; }
    public string ErrorMessage { get; }

    private DepthResult(string assetId, Texture2D depthTexture, bool success, string errorMessage)
    {
        AssetId = assetId;
        DepthTexture = depthTexture;
        Success = success;
        ErrorMessage = errorMessage;
    }

    public static DepthResult Ok(string assetId, Texture2D depthTexture) =>
        new DepthResult(assetId, depthTexture, true, null);

    public static DepthResult Failed(string assetId, string errorMessage) =>
        new DepthResult(assetId, null, false, errorMessage);
}