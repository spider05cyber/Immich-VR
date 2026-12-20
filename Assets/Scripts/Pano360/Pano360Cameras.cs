using System;
using System.Collections.Generic;

/// <summary>
/// Recognises 360 cameras from the camera model names Immich reports
/// (GET /api/search/suggestions?type=camera-model).
///
/// Matching is by case-insensitive keyword, not exact name, because model
/// strings vary: some include firmware (a GoPro Fusion writes
/// "GoPro Fusion FS1.04.01.80.00"), and new models appear every year. A
/// loose match is safe — it only costs an extra search per matched model,
/// and every result still has to pass ImmichAsset.Is360, so flat photos
/// from a matched camera (Insta360 GO/Ace, a GoPro's normal mode) are
/// dropped anyway.
///
/// Add keywords here for cameras that aren't covered, or pass extra ones
/// from the 360 tab's Inspector (Pano360UIController.extraModelKeywords).
/// </summary>
public static class Pano360Cameras
{
    public static readonly string[] DefaultModelKeywords =
    {
        // Catch-all: most 360 cameras have "360" in the model name
        // (DJI Osmo 360, Samsung Gear 360, Akaso 360, Nikon KeyMission 360,
        // Garmin VIRB 360, Kodak PixPro SP360/Orbit360, LG 360 CAM...).
        "360",

        // Insta360 (Make "Arashi Vision"): X, X2-X6, ONE X/X2/R/RS, Titan, Pro.
        "insta360",

        // GoPro 360 models; normal GoPros are excluded by Is360.
        "gopro max",
        "max2",
        "fusion",

        // Ricoh THETA S/SC/V/Z1/X...
        "theta",

        // Samsung Gear 360 model codes (2016 and 2017 versions).
        "sm-c200",
        "sm-r210",

        // Kandao QooCam / Obsidian.
        "qoocam",
        "obsidian",

        // Other 360 rigs and cameras.
        "trisio",
        "vuze",
        "xphase",
        "mi sphere",
        "pilot era",
        "pilot one",
        "labpano",
        "lg-r105",
    };

    /// <summary>
    /// Returns the models from the library that look like 360 cameras,
    /// in the order Immich listed them.
    /// </summary>
    public static List<string> Filter(IEnumerable<string> libraryModels, IEnumerable<string> extraKeywords = null)
    {
        var keywords = new List<string>(DefaultModelKeywords);
        if (extraKeywords != null)
        {
            foreach (string keyword in extraKeywords)
            {
                if (!string.IsNullOrWhiteSpace(keyword))
                    keywords.Add(keyword.Trim());
            }
        }

        var matches = new List<string>();
        if (libraryModels == null)
            return matches;

        foreach (string model in libraryModels)
        {
            if (string.IsNullOrWhiteSpace(model) || matches.Contains(model))
                continue;

            foreach (string keyword in keywords)
            {
                if (model.IndexOf(keyword, StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    matches.Add(model);
                    break;
                }
            }
        }

        return matches;
    }
}
