using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using UnityEngine;
using UnityEngine.Networking;

/// <summary>
/// The only class that talks directly to Immich over HTTP.
///
/// Keep endpoint paths, request JSON, API-key headers and raw response parsing
/// here. UI controllers, grid cells and asset sources should call this class
/// through ImmichManager.Instance.Api rather than using UnityWebRequest themselves.
/// </summary>
public class ImmichApiClient
{
    public string BaseUrl { get; }
    public string ApiKey { get; }

    public ImmichApiClient(string baseUrl, string apiKey)
    {
        BaseUrl = baseUrl?.TrimEnd('/');
        ApiKey = apiKey;
    }

    /// <summary>
    /// Verifies that the configured Immich server can be reached with the
    /// configured API key.
    /// </summary>
    public async Task<bool> PingAsync()
    {
        EnsureConfigured();

        using (UnityWebRequest req = UnityWebRequest.Get($"{BaseUrl}/api/server/ping"))
        {
            req.SetRequestHeader("x-api-key", ApiKey);
            req.timeout = 8;

            await SendAsync(req);
            return req.responseCode == 200;
        }
    }

    // -------------------------------------------------------------------------
    // Library browsing: paged chronological metadata search
    // -------------------------------------------------------------------------

    [Serializable]
    private class MetadataSearchRequest
    {
        public int page;
        public int size;
        public string order = "desc";
    }

    /// <summary>
    /// Retrieves a page of the library for chronological gallery browsing.
    /// </summary>
    public async Task<ImmichAssetPage> GetAssetsPageAsync(int page = 1, int size = 100)
    {
        EnsureConfigured();

        size = Mathf.Clamp(size, 1, 1000);

        string body = JsonUtility.ToJson(new MetadataSearchRequest
        {
            page = page,
            size = size,
            order = "desc"
        });

        ImmichSearchResponseWire wire = await PostJsonAsync<ImmichSearchResponseWire>(
            "/api/search/metadata",
            body,
            timeoutSeconds: 20);

        return ToAssetPage(wire);
    }

    // -------------------------------------------------------------------------
    // Semantic + structured search: used by the LLM / voice-search pipeline
    // -------------------------------------------------------------------------

    /// <summary>
    /// Routes the validated search mode to smart or metadata search.
    /// Smart search combines a visual query with structured filters;
    /// metadata search sends structured filters only.
    ///
    /// This is the ONLY entry point the voice-search pipeline uses to reach
    /// Immich. It never accepts raw LLM output — SearchAssetSource builds
    /// filter from a validated SearchIntent, resolving personNames to real
    /// person IDs first. The JSON body is built manually (not via
    /// JsonUtility) so that any filter field the caller left unset is
    /// omitted entirely from the request rather than sent as a misleading
    /// default (JsonUtility would otherwise serialize an unset bool as
    /// "false", which Immich would read as an explicit filter).
    /// </summary>
    public async Task<ImmichAssetPage> SearchAssetsAsync(ResolvedSearchFilter filter, int page = 1, int size = 60)
    {
        EnsureConfigured();

        if (filter == null || !filter.HasAnyCriteria)
            return new ImmichAssetPage();

        string mode = ImmichSearchModes.Validate(
            filter.SearchMode, filter.Query, requireExplicit: false);
        page = Mathf.Max(1, page);
        size = Mathf.Clamp(size, 1, 1000);

        bool useSmartSearch = mode == ImmichSearchModes.Smart;
        string endpoint = useSmartSearch ? "/api/search/smart" : "/api/search/metadata";
        string body = BuildSearchBody(filter, page, size, useSmartSearch);
        Debug.Log($"[ImmichApiClient] Search mode={mode}, endpoint={endpoint}, page={page}");
        Debug.Log($"[ImmichApiClient] Search body: {body}");


        ImmichSearchResponseWire wire = await PostJsonAsync<ImmichSearchResponseWire>(
            endpoint,
            body,
            timeoutSeconds: 20);

        return ToAssetPage(wire);
    }

    /// <summary>
    /// Convenience method for callers that only want a plain-text semantic
    /// search with no structured filters and do not need pagination yet.
    /// </summary>
    public async Task<List<ImmichAsset>> SearchAsync(string query, int size = 60)
    {
        ImmichAssetPage page = await SearchAssetsAsync(new ResolvedSearchFilter { SearchMode = ImmichSearchModes.Smart, Query = query }, page: 1, size: size);
        return page.Items;
    }

    /// <summary>
    /// Builds a smart or legacy flat metadata request body so optional
    /// fields that were never set (isFavorite, dates, city, country,
    /// personIds, type) are left out of the JSON entirely, instead of being
    /// sent as false/""/null and misread by Immich as explicit filters.
    /// </summary>
    private static string BuildSearchBody(ResolvedSearchFilter filter, int page, int size, bool useSmartSearch)
    {
        var fields = new List<string>
        {
            $"\"page\":{page}",
            $"\"size\":{size}"
        };

        if (!useSmartSearch)
            fields.Add("\"order\":\"desc\"");

        if (useSmartSearch && !string.IsNullOrWhiteSpace(filter.Query))
            fields.Add($"\"query\":\"{EscapeJson(filter.Query.Trim())}\"");

        if (!string.IsNullOrWhiteSpace(filter.Type))
            fields.Add($"\"type\":\"{EscapeJson(filter.Type.Trim().ToUpperInvariant())}\"");

        if (filter.IsFavorite.HasValue)
            fields.Add($"\"isFavorite\":{(filter.IsFavorite.Value ? "true" : "false")}");

        if (!string.IsNullOrWhiteSpace(filter.TakenAfter))
            fields.Add($"\"takenAfter\":\"{EscapeJson(NormalizeSearchDate(filter.TakenAfter, endOfDay: false))}\"");

        if (!string.IsNullOrWhiteSpace(filter.TakenBefore))
            fields.Add($"\"takenBefore\":\"{EscapeJson(NormalizeSearchDate(filter.TakenBefore, endOfDay: true))}\"");

        if (!string.IsNullOrWhiteSpace(filter.City))
            fields.Add($"\"city\":\"{EscapeJson(filter.City.Trim())}\"");

        if (!string.IsNullOrWhiteSpace(filter.Country))
            fields.Add($"\"country\":\"{EscapeJson(filter.Country.Trim())}\"");

        if (filter.PersonIds != null && filter.PersonIds.Length > 0)
        {
            string idsJson = string.Join(",", filter.PersonIds.Select(id => $"\"{EscapeJson(id)}\""));
            fields.Add($"\"personIds\":[{idsJson}]");
        }

        if (!string.IsNullOrWhiteSpace(filter.Make))
            fields.Add($"\"make\":\"{EscapeJson(filter.Make.Trim())}\"");

        if (!string.IsNullOrWhiteSpace(filter.Model))
            fields.Add($"\"model\":\"{EscapeJson(filter.Model.Trim())}\"");

        if (filter.WithExif)
            fields.Add("\"withExif\":true");

        return "{" + string.Join(",", fields) + "}";
    }

    private static string NormalizeSearchDate(string value, bool endOfDay)
    {
        string trimmed = value.Trim();
        if (DateTime.TryParseExact(trimmed, "yyyy-MM-dd", CultureInfo.InvariantCulture,
            DateTimeStyles.None, out DateTime date))
        {
            // Date-only intents use UTC calendar-day boundaries.
            return date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
                + (endOfDay ? "T23:59:59.999Z" : "T00:00:00.000Z");
        }

        if (!trimmed.Contains("T") ||
            !DateTimeOffset.TryParse(trimmed, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal, out DateTimeOffset timestamp))
        {
            throw new ArgumentException($"Invalid search date: '{value}'. Use YYYY-MM-DD or an ISO-8601 timestamp.");
        }
        return timestamp.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);
    }

    private static string EscapeJson(string value)
    {
        if (value == null)
            return string.Empty;

        var escaped = new StringBuilder(value.Length);
        foreach (char c in value)
        {
            switch (c)
            {
                case '\\': escaped.Append("\\\\"); break;
                case '"': escaped.Append("\\\""); break;
                case '\n': escaped.Append("\\n"); break;
                case '\r': escaped.Append("\\r"); break;
                case '\t': escaped.Append("\\t"); break;
                case '\b': escaped.Append("\\b"); break;
                case '\f': escaped.Append("\\f"); break;
                default:
                    if (c < 0x20)
                        escaped.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                    else
                        escaped.Append(c);
                    break;
            }
        }
        return escaped.ToString();
    }

    // -------------------------------------------------------------------------
    // Person lookup: name -> Immich person ID, for voice searches like
    // "show me pictures of Sarah"
    // -------------------------------------------------------------------------

    [Serializable] private class PersonDto { public string id; public string name; }
    [Serializable] private class PersonListWrapper { public PersonDto[] items; }

    /// <summary>
    /// Resolves a spoken person name to an Immich person UUID via
    /// GET /api/search/person?name=. Returns null if nobody matches.
    /// Prefers an exact case-insensitive name match over the first fuzzy
    /// hit, since Immich's name search can return multiple people for a
    /// short/common first name.
    /// </summary>
    public async Task<string> FindPersonIdAsync(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return null;

        EnsureConfigured();

        string trimmedName = name.Trim();
        string url = $"{BaseUrl}/api/search/person?name={UnityWebRequest.EscapeURL(trimmedName)}";

        using (UnityWebRequest req = UnityWebRequest.Get(url))
        {
            req.downloadHandler = new DownloadHandlerBuffer();
            req.SetRequestHeader("Accept", "application/json");
            req.SetRequestHeader("x-api-key", ApiKey);
            req.timeout = 10;

            await SendAsync(req);

            string responseText = req.downloadHandler.text;
            if (string.IsNullOrWhiteSpace(responseText))
                return null;

            // JsonUtility cannot deserialize a bare top-level JSON array, so
            // wrap Immich's "[...]" response in an object before parsing.
            string wrapped = "{\"items\":" + responseText + "}";

            try
            {
                PersonListWrapper parsed = JsonUtility.FromJson<PersonListWrapper>(wrapped);
                if (parsed?.items == null || parsed.items.Length == 0)
                    return null;

                foreach (PersonDto candidate in parsed.items)
                {
                    if (string.Equals(candidate.name, trimmedName, StringComparison.OrdinalIgnoreCase))
                        return candidate.id;
                }

                return parsed.items[0].id;
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[ImmichApiClient] Could not parse person search response for '{name}': {ex.Message}");
                return null;
            }
        }
    }

    // -------------------------------------------------------------------------
    // Camera list: every camera model in the library, for 360 auto-detection
    // -------------------------------------------------------------------------

    [Serializable] private class StringListWrapper { public string[] items; }

    /// <summary>
    /// Returns every camera model name Immich has seen in this library
    /// (GET /api/search/suggestions?type=camera-model), exactly as stored —
    /// e.g. "Insta360 X5" or "GoPro Fusion FS1.04.01.80.00". Pass these
    /// strings unchanged to a model search.
    /// </summary>
    public async Task<List<string>> GetCameraModelsAsync(int timeoutSeconds = 15)
    {
        EnsureConfigured();

        string url = $"{BaseUrl}/api/search/suggestions?type=camera-model";

        using (UnityWebRequest req = UnityWebRequest.Get(url))
        {
            req.downloadHandler = new DownloadHandlerBuffer();
            req.SetRequestHeader("Accept", "application/json");
            req.SetRequestHeader("x-api-key", ApiKey);
            req.timeout = timeoutSeconds;

            await SendAsync(req);

            var models = new List<string>();
            string responseText = req.downloadHandler.text;
            if (string.IsNullOrWhiteSpace(responseText))
                return models;

            // JsonUtility cannot deserialize a bare top-level JSON array.
            StringListWrapper parsed = JsonUtility.FromJson<StringListWrapper>("{\"items\":" + responseText + "}");
            if (parsed?.items != null)
            {
                foreach (string model in parsed.items)
                {
                    if (!string.IsNullOrWhiteSpace(model) && !models.Contains(model))
                        models.Add(model);
                }
            }

            return models;
        }
    }

    // -------------------------------------------------------------------------
    // Thumbnails
    // -------------------------------------------------------------------------

    /// <summary>
    /// Builds the thumbnail endpoint URL for an asset. This is intentionally
    /// only a URL builder: use GetThumbnailAsync (or ThumbnailCache) to load it,
    /// because thumbnail calls must include the x-api-key header.
    /// </summary>
    public string GetThumbnailUrl(string assetId)
    {
        if (string.IsNullOrWhiteSpace(assetId))
            throw new ArgumentException("An Immich asset ID is required.", nameof(assetId));

        EnsureConfigured();
        return $"{BaseUrl}/api/assets/{assetId}/thumbnail";
    }

    /// <summary>
    /// Downloads one asset thumbnail with the required Immich API-key header.
    /// ThumbnailCache should normally be the only consumer of this method.
    /// </summary>
    public async Task<Texture2D> GetThumbnailAsync(string assetId, int timeoutSeconds = 20)
    {
        string url = GetThumbnailUrl(assetId);

        using (UnityWebRequest req = UnityWebRequestTexture.GetTexture(url, nonReadable: true))
        {
            req.SetRequestHeader("x-api-key", ApiKey);
            req.timeout = timeoutSeconds;

            await SendAsync(req);
            return DownloadHandlerTexture.GetContent(req);
        }
    }

    /// <summary>
    /// Downloads one asset thumbnail as raw bytes. This is used by ThumbnailDecoder
    /// to convert the bytes into a Unity Texture2D, because Unity does not support WebP natively.
    /// </summary>
    public async Task<byte[]> GetThumbnailBytesAsync(string assetId, int timeoutSeconds = 20)
    {
        string url = GetThumbnailUrl(assetId);

        using (UnityWebRequest req = UnityWebRequest.Get(url))
        {
            req.downloadHandler = new DownloadHandlerBuffer();
            req.SetRequestHeader("Accept", "image/webp,image/jpeg,image/png");
            req.SetRequestHeader("x-api-key", ApiKey);
            req.timeout = timeoutSeconds;

            await SendAsync(req);
            return req.downloadHandler.data;
        }
    }

    /// <summary>
    /// Builds the "preview" size endpoint for an asset — a large, web-sized
    /// render. This is what the full-screen photo viewer should load for images.
    /// </summary>
    public string GetPreviewUrl(string assetId)
    {
        if (string.IsNullOrWhiteSpace(assetId))
            throw new ArgumentException("An Immich asset ID is required.", nameof(assetId));

        EnsureConfigured();
        return $"{BaseUrl}/api/assets/{assetId}/thumbnail?size=preview";
    }

    /// <summary>
    /// Downloads one asset's preview-size image as raw bytes, for
    /// ThumbnailDecoder to convert into a Texture2D. PhotoViewerController
    /// should normally be the only consumer of this method.
    /// </summary>
    public async Task<byte[]> GetPreviewBytesAsync(string assetId, int timeoutSeconds = 20)
    {
        string url = GetPreviewUrl(assetId);

        using (UnityWebRequest req = UnityWebRequest.Get(url))
        {
            req.downloadHandler = new DownloadHandlerBuffer();
            req.SetRequestHeader("Accept", "image/webp,image/jpeg,image/png");
            req.SetRequestHeader("x-api-key", ApiKey);
            req.timeout = timeoutSeconds;

            await SendAsync(req);
            return req.downloadHandler.data;
        }
    }

    /// <summary>
    /// Builds the "fullsize" endpoint for an asset. Only valid for IMAGE
    /// assets — for VIDEO assets this endpoint just returns a static poster
    /// frame. Use GetVideoPlaybackUrl instead.
    /// </summary>
    public string GetFullsizeUrl(string assetId)
    {
        if (string.IsNullOrWhiteSpace(assetId))
            throw new ArgumentException("An Immich asset ID is required.", nameof(assetId));

        EnsureConfigured();
        return $"{BaseUrl}/api/assets/{assetId}/thumbnail?size=fullsize";
    }

    /// <summary>
    /// Downloads one asset's fullsize image as raw bytes, for ThumbnailDecoder
    /// to convert into a Texture2D. PhotoViewerController should normally be
    /// the only consumer of this method.
    /// </summary>
    public async Task<byte[]> GetFullsizeBytesAsync(string assetId, int timeoutSeconds = 45, IProgress<float> progress = null)
    {
        string url = GetFullsizeUrl(assetId);

        using (UnityWebRequest req = UnityWebRequest.Get(url))
        {
            req.downloadHandler = new DownloadHandlerBuffer();
            req.SetRequestHeader("Accept", "image/webp,image/jpeg,image/png");
            req.SetRequestHeader("x-api-key", ApiKey);
            req.timeout = timeoutSeconds;

            await SendAsync(req, progress);
            return req.downloadHandler.data;
        }
    }

    // Still deliberately no GetOriginalUrl/GetOriginalBytesAsync (the
    // AssetDownload-gated /original route). GetFullsizeBytesAsync above gets
    // the same full-resolution goal without the on-device HEIC/RAW decode risk.

    // -------------------------------------------------------------------------
    // Video playback
    // -------------------------------------------------------------------------

    /// <summary>
    /// Builds the streaming playback URL for a VIDEO asset —
    /// GET /api/assets/{id}/video/playback. Supports HTTP byte-range requests
    /// so Unity's VideoPlayer can start playing before the whole file has
    /// downloaded and can seek/scrub.
    ///
    /// The API key is embedded as the ?apiKey= query parameter rather than
    /// sent as a header, because UnityEngine.Video.VideoPlayer has no API to
    /// attach custom HTTP headers to a URL. Do not log this URL anywhere the
    /// key shouldn't be exposed, since it carries the credential.
    /// </summary>
    public string GetVideoPlaybackUrl(string assetId)
    {
        if (string.IsNullOrWhiteSpace(assetId))
            throw new ArgumentException("An Immich asset ID is required.", nameof(assetId));

        EnsureConfigured();
        return $"{BaseUrl}/api/assets/{assetId}/video/playback?apiKey={ApiKey}";
    }

    /// <summary>
    /// Downloads a VIDEO asset's entire playback stream as raw bytes, for
    /// PhotoViewerController to write to a local temp file and play from disk
    /// instead of streaming directly against GetVideoPlaybackUrl. Direct URL
    /// streaming stalls/skips frames whenever Immich is transcoding on the
    /// fly faster than VideoPlayer can consume it — downloading up front
    /// removes that dependency entirely at the cost of a later playback start.
    /// </summary>
    public async Task<byte[]> GetVideoPlaybackBytesAsync(
        string assetId,
        int timeoutSeconds = 120,
        IProgress<float> progress = null)
    {
        string url = GetVideoPlaybackUrl(assetId);

        using (UnityWebRequest req = UnityWebRequest.Get(url))
        {
            req.downloadHandler = new DownloadHandlerBuffer();
            req.SetRequestHeader("x-api-key", ApiKey);
            req.timeout = timeoutSeconds;

            await SendAsync(req, progress);
            return req.downloadHandler.data;
        }
    }

    // -------------------------------------------------------------------------
    // Asset detail: single-asset lookup, for metadata the grid doesn't carry
    // -------------------------------------------------------------------------

    /// <summary>
    /// Fetches full detail for one asset, including exifInfo (city/state/
    /// country and more) — fields Immich only returns from this single-asset
    /// endpoint. PhotoViewerController uses this to show location alongside
    /// the fullsize image.
    /// </summary>
    public async Task<ImmichAsset> GetAssetDetailAsync(string assetId, int timeoutSeconds = 15)
    {
        if (string.IsNullOrWhiteSpace(assetId))
            throw new ArgumentException("An Immich asset ID is required.", nameof(assetId));

        EnsureConfigured();

        return await GetJsonAsync<ImmichAsset>($"/api/assets/{assetId}", timeoutSeconds);
    }

    // -------------------------------------------------------------------------
    // Shared HTTP helpers
    // -------------------------------------------------------------------------

    private async Task<T> PostJsonAsync<T>(string endpointPath, string jsonBody, int timeoutSeconds)
    {
        string url = $"{BaseUrl}{endpointPath}";

        using (UnityWebRequest req = new UnityWebRequest(url, UnityWebRequest.kHttpVerbPOST))
        {
            req.uploadHandler = new UploadHandlerRaw(Encoding.UTF8.GetBytes(jsonBody));
            req.downloadHandler = new DownloadHandlerBuffer();
            req.SetRequestHeader("Content-Type", "application/json");
            req.SetRequestHeader("Accept", "application/json");
            req.SetRequestHeader("x-api-key", ApiKey);
            req.timeout = timeoutSeconds;

      await SendAsync(req);
            
            Debug.Log(
    $"[ImmichApiClient] POST {endpointPath}: " +
    $"HTTP={req.responseCode}, result={req.result}");

            string responseText = req.downloadHandler.text;
            if (string.IsNullOrWhiteSpace(responseText))
                return default;

            try
            {
                return JsonUtility.FromJson<T>(responseText);
            }
            catch (Exception ex)
            {
                throw new Exception(
                    $"Immich returned JSON that could not be parsed for '{endpointPath}': {ex.Message}\n" +
                    $"Response: {responseText}");
            }
        }
    }

    private async Task<T> GetJsonAsync<T>(string endpointPath, int timeoutSeconds)
    {
        string url = $"{BaseUrl}{endpointPath}";

        using (UnityWebRequest req = UnityWebRequest.Get(url))
        {
            req.downloadHandler = new DownloadHandlerBuffer();
            req.SetRequestHeader("Accept", "application/json");
            req.SetRequestHeader("x-api-key", ApiKey);
            req.timeout = timeoutSeconds;

            await SendAsync(req);

            string responseText = req.downloadHandler.text;
            if (string.IsNullOrWhiteSpace(responseText))
                return default;

            try
            {
                return JsonUtility.FromJson<T>(responseText);
            }
            catch (Exception ex)
            {
                throw new Exception(
                    $"Immich returned JSON that could not be parsed for '{endpointPath}': {ex.Message}\n" +
                    $"Response: {responseText}");
            }
        }
    }

    private static async Task SendAsync(UnityWebRequest req, IProgress<float> progress = null)
    {
        var operation = req.SendWebRequest();
        while (!operation.isDone)
        {
            progress?.Report(operation.progress);
            await Task.Yield();
        }

        progress?.Report(1f);

        if (req.result != UnityWebRequest.Result.Success)
        {
            string serverMessage = req.downloadHandler?.text;
            string details = string.IsNullOrWhiteSpace(serverMessage)
                ? req.error
                : $"{req.error}. Server response: {serverMessage}";

            throw new ImmichRequestException(req.responseCode, $"Immich request failed ({req.responseCode}): {details}");
        }
    }

    private static ImmichAssetPage ToAssetPage(ImmichSearchResponseWire wire)
    {
        if (wire?.assets == null)
            return new ImmichAssetPage();

        return new ImmichAssetPage
        {
            Items = wire.assets.items != null
                ? new List<ImmichAsset>(wire.assets.items)
                : new List<ImmichAsset>(),
            NextPage = wire.assets.nextPage,
            Total = wire.assets.total
        };
    }

    private void EnsureConfigured()
    {
        if (string.IsNullOrWhiteSpace(BaseUrl))
            throw new InvalidOperationException("Immich URL is missing. Configure it in Settings.");

        if (string.IsNullOrWhiteSpace(ApiKey))
            throw new InvalidOperationException("Immich API key is missing. Configure it in Settings.");
    }
}

/// <summary>
/// Thrown when Immich answers with an HTTP error. Keeps the status code so
/// callers can react to specific cases (for example, a 404 for a thumbnail
/// that was never generated) without parsing the message text.
/// </summary>
public class ImmichRequestException : Exception
{
    public long ResponseCode { get; }

    public ImmichRequestException(long responseCode, string message) : base(message)
    {
        ResponseCode = responseCode;
    }
}
