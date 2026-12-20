using System;
using System.Collections.Generic;
using System.Globalization;
using UnityEngine;

[Serializable]
public class ImmichAsset
{
    public string id;
    public string originalFileName;
    public string type;
    // Immich sends this for every asset as "H:MM:SS.ffffff" ("0:00:00.00000"
    // for photos). Only meaningful for videos — see DurationLabel.
    public string duration;
    [SerializeField] private string localDateTime;
    public ImmichExifInfo exifInfo;
    [NonSerialized] private DateTime? _capturedAt;
    [NonSerialized] private bool _capturedAtResolved;

    public bool IsVideo => string.Equals(type, "VIDEO", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// True for 360 (equirectangular) photos and videos: either Immich's
    /// projectionType says equirectangular, or the frame is exactly 2:1 —
    /// the shape of every equirectangular 360 image.
    ///
    /// The 2:1 check is needed for photos too, not just videos: Immich can
    /// leave projectionType null even when the file has the GPano tag (seen
    /// with Insta360 X5 exports), and video files rarely carry readable 360
    /// metadata at all. Flat 16:9 reframed exports and square unstitched
    /// camera originals (.insv/.insp, one fisheye per lens) don't match.
    ///
    /// Needs exifInfo, which the asset-detail endpoint always returns and
    /// searches only return when asked (ResolvedSearchFilter.WithExif).
    /// </summary>
    public bool Is360
    {
        get
        {
            if (exifInfo == null)
                return false;

            if (!string.IsNullOrEmpty(exifInfo.projectionType) &&
                exifInfo.projectionType.IndexOf("equirect", StringComparison.OrdinalIgnoreCase) >= 0)
                return true;

            return exifInfo.IsTwoToOne;
        }
    }

    /// <summary>
    /// Video length for display, e.g. "0:12", "4:05" or "1:02:03". Empty if
    /// Immich didn't report a usable duration.
    /// </summary>
    public string DurationLabel
    {
        get
        {
            if (string.IsNullOrWhiteSpace(duration) ||
                !TimeSpan.TryParse(duration, CultureInfo.InvariantCulture, out TimeSpan span) ||
                span <= TimeSpan.Zero)
            {
                return string.Empty;
            }

            // Round to the nearest second so 0:00:11.9 shows as 0:12.
            int totalSeconds = (int)Math.Round(span.TotalSeconds);
            int hours = totalSeconds / 3600;
            int minutes = (totalSeconds / 60) % 60;
            int seconds = totalSeconds % 60;

            return hours > 0
                ? $"{hours}:{minutes:00}:{seconds:00}"
                : $"{minutes}:{seconds:00}";
        }
    }

    public DateTime? CapturedAt
    {
        get
        {
            if (!_capturedAtResolved)
            {
                _capturedAt = DateTime.TryParse(
                    localDateTime,
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.RoundtripKind,
                    out DateTime parsed)
                    ? parsed
                    : (DateTime?)null;
                _capturedAtResolved = true;
            }
            return _capturedAt;
        }
    }
}

[Serializable]
public class ImmichExifInfo
{
    public string city;
    public string state;
    public string country;
    // "EQUIRECTANGULAR" for 360 photos; empty/null otherwise.
    public string projectionType;
    public int exifImageWidth;
    public int exifImageHeight;

    /// <summary>Width is twice the height (within 1%), the shape of every equirectangular 360 frame.</summary>
    public bool IsTwoToOne =>
        exifImageWidth > 0 && exifImageHeight > 0 &&
        Mathf.Abs(exifImageWidth / (float)exifImageHeight - 2f) < 0.02f;
}

public class ImmichAssetPage
{
    public List<ImmichAsset> Items = new List<ImmichAsset>();
    public string NextPage;
    public int Total;
}

[Serializable]
internal class ImmichAssetsEnvelope
{
    public int total;
    public int count;
    public string nextPage;
    public ImmichAsset[] items;
}

[Serializable]
internal class ImmichSearchResponseWire
{
    public ImmichAssetsEnvelope assets;
}

/// <summary>Application intent, not an Immich HTTP request.</summary>
[Serializable]
public class SearchIntent
{
    public string action;
    public string searchMode; // "smart" or "metadata"; required for voice searches
    public string query;
    public string type;
    public bool hasIsFavorite;
    public bool isFavorite;
    public string takenAfter;
    public string takenBefore;
    public string city;
    public string country;
    public string[] personNames;

    public bool HasAnyCriteria =>
        !string.IsNullOrWhiteSpace(query) ||
        (personNames != null && personNames.Length > 0) ||
        !string.IsNullOrWhiteSpace(type) ||
        hasIsFavorite ||
        !string.IsNullOrWhiteSpace(takenAfter) ||
        !string.IsNullOrWhiteSpace(takenBefore) ||
        !string.IsNullOrWhiteSpace(city) ||
        !string.IsNullOrWhiteSpace(country);
}

/// <summary>Validated criteria with person names resolved to Immich UUIDs.</summary>
[Serializable]
public class ResolvedSearchFilter
{
    public string SearchMode;
    public string Query;
    public string Type;
    public bool? IsFavorite;
    public string TakenAfter;
    public string TakenBefore;
    public string City;
    public string Country;
    public string[] PersonIds;
    // Camera filters, e.g. Make "Arashi Vision", Model "Insta360 X5".
    public string Make;
    public string Model;
    // Ask Immich to include exifInfo on each result (needed for Is360).
    public bool WithExif;

    public bool HasAnyCriteria =>
        !string.IsNullOrWhiteSpace(Query) ||
        !string.IsNullOrWhiteSpace(Type) ||
        !string.IsNullOrWhiteSpace(Make) ||
        !string.IsNullOrWhiteSpace(Model) ||
        IsFavorite.HasValue ||
        !string.IsNullOrWhiteSpace(TakenAfter) ||
        !string.IsNullOrWhiteSpace(TakenBefore) ||
        !string.IsNullOrWhiteSpace(City) ||
        !string.IsNullOrWhiteSpace(Country) ||
        (PersonIds != null && PersonIds.Length > 0);
}

public static class ImmichSearchModes
{
    public const string Smart = "smart";
    public const string Metadata = "metadata";

    public static string Validate(string mode, string query, bool requireExplicit = true)
    {
        bool hasQuery = !string.IsNullOrWhiteSpace(query);
        if (string.IsNullOrWhiteSpace(mode))
        {
            if (requireExplicit)
                throw new ArgumentException("Search intent is missing searchMode.");

            // Compatibility for existing non-voice callers.
            mode = hasQuery ? Smart : Metadata;
        }

        mode = mode.Trim().ToLowerInvariant();
        if (mode != Smart && mode != Metadata)
            throw new ArgumentException("searchMode must be 'smart' or 'metadata'.");
        if (mode == Smart && !hasQuery)
            throw new ArgumentException("Smart search requires a nonempty visual query.");
        if (mode == Metadata && hasQuery)
            throw new ArgumentException("Metadata search must have an empty visual query.");

        return mode;
    }
}