using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using UnityEngine;

/// <summary>
/// Data source for the 360 tab: every 360 photo and video in the library,
/// newest first, for RecyclableGridView. No setup needed: the 360 cameras
/// are detected automatically.
///
/// How:
/// 1. Discover: ask Immich for every camera model in the library and keep
///    the ones that look like 360 cameras (Pano360Cameras).
/// 2. Fetch: for each of those models, page through a metadata search by
///    model (with exifInfo included) and keep only assets that pass
///    ImmichAsset.Is360 — dropping flat/reframed shots from the same camera.
/// 3. Merge: each model's results arrive newest first, so the streams are
///    merged by capture date into one newest-first list, fetching more from
///    a model only when its buffer runs dry. Scrolling to the end asks for
///    the next batch, like the Gallery tab.
/// </summary>
public class Pano360AssetSource : IAssetSource
{
    // Items added per EnsureLoaded call (one grid "page").
    private const int BatchSize = 60;
    // Safety limit on consecutive pages fetched for one model while looking
    // for 360 items (a model with many flat shots between 360 ones).
    private const int MaxEmptyPagesInARow = 10;

    private class ModelStream
    {
        public string Model;
        public int NextPage = 1;
        public bool Ended;
        public readonly Queue<ImmichAsset> Buffer = new Queue<ImmichAsset>();
    }

    private readonly List<ImmichAsset> _items = new List<ImmichAsset>();
    private readonly HashSet<string> _seenIds = new HashSet<string>();
    private readonly List<ModelStream> _streams = new List<ModelStream>();
    private readonly int _pageSize;
    private readonly string[] _extraKeywords;

    private bool _discovered;
    private bool _fetchInFlight;
    private bool _hasReachedEnd;
    private bool _hasReceivedFirstResponse;

    public event Action OnDataChanged;

    public bool IsLoading => _fetchInFlight;
    public bool HasReachedEnd => _hasReachedEnd;
    public int LoadedCount => _items.Count;
    public string LastError { get; private set; }

    /// <summary>The camera models detected as 360 cameras (after discovery).</summary>
    public IReadOnlyList<string> DetectedModels
    {
        get
        {
            var models = new List<string>(_streams.Count);
            foreach (ModelStream stream in _streams)
                models.Add(stream.Model);
            return models;
        }
    }

    public int? TotalCount =>
        _hasReceivedFirstResponse
            ? _items.Count + (_hasReachedEnd ? 0 : 1)
            : (int?)null;

    public Pano360AssetSource(int pageSize = 100, string[] extraModelKeywords = null)
    {
        _pageSize = Mathf.Clamp(pageSize, 1, 1000);
        _extraKeywords = extraModelKeywords;
    }

    public ImmichAsset GetAssetAt(int index)
    {
        if (index < 0)
            return null;

        if (index < _items.Count)
            return _items[index];

        // Reaching the loaded edge while scrolling requests more.
        EnsureLoaded();
        return null;
    }

    public void EnsureLoaded()
    {
        if (_fetchInFlight || _hasReachedEnd)
            return;

        _ = FetchMoreAsync();
    }

    /// <summary>Forgets everything (including detected cameras) and starts again.</summary>
    public void Reload()
    {
        if (_fetchInFlight)
            return;

        _items.Clear();
        _seenIds.Clear();
        _streams.Clear();
        _discovered = false;
        _hasReachedEnd = false;
        _hasReceivedFirstResponse = false;
        LastError = null;
        OnDataChanged?.Invoke();
        EnsureLoaded();
    }

    private async Task FetchMoreAsync()
    {
        if (ImmichManager.Instance == null || !ImmichManager.Instance.IsConfigured)
        {
            LastError = "Immich is not configured. Check Settings.";
            OnDataChanged?.Invoke();
            return;
        }

        _fetchInFlight = true;
        LastError = null;

        try
        {
            if (!_discovered)
                await DiscoverCamerasAsync();

            int added = 0;
            while (added < BatchSize)
            {
                await FillEmptyBuffersAsync();

                ModelStream newest = PickNewestHead();
                if (newest == null)
                {
                    // Nothing buffered. Only the true end if every camera is
                    // exhausted; otherwise a camera hit its empty-page limit
                    // and the next EnsureLoaded will keep looking.
                    _hasReachedEnd = AllStreamsEnded();
                    break;
                }

                ImmichAsset asset = newest.Buffer.Dequeue();
                if (_seenIds.Add(asset.id))
                {
                    _items.Add(asset);
                    added++;
                }
            }

            _hasReceivedFirstResponse = true;
        }
        catch (Exception ex)
        {
            Debug.LogError($"[Pano360AssetSource] Failed to load 360 items: {ex.Message}");
            LastError = "Couldn't load 360 photos. Check the Unity Console.";
            _hasReceivedFirstResponse = true;
            _hasReachedEnd = true;
        }
        finally
        {
            _fetchInFlight = false;
        }

        // Raised after clearing _fetchInFlight, so a grid refresh that asks
        // for the next placeholder can immediately start the next fetch.
        OnDataChanged?.Invoke();
    }

    private async Task DiscoverCamerasAsync()
    {
        List<string> libraryModels = await ImmichManager.Instance.Api.GetCameraModelsAsync();
        List<string> cameras = Pano360Cameras.Filter(libraryModels, _extraKeywords);

        _streams.Clear();
        foreach (string model in cameras)
            _streams.Add(new ModelStream { Model = model });

        _discovered = true;
        Debug.Log($"[Pano360AssetSource] {libraryModels.Count} camera models in library; " +
                  $"360 candidates: {(cameras.Count == 0 ? "none" : string.Join(", ", cameras))}");
    }

    // Makes sure every stream that hasn't ended has at least one 360 item
    // buffered, so the merge can compare all of them fairly.
    private async Task FillEmptyBuffersAsync()
    {
        foreach (ModelStream stream in _streams)
        {
            int emptyPages = 0;
            while (!stream.Ended && stream.Buffer.Count == 0 && emptyPages < MaxEmptyPagesInARow)
            {
                bool got360 = await FetchPageAsync(stream);
                if (!got360)
                    emptyPages++;
            }
        }
    }

    private async Task<bool> FetchPageAsync(ModelStream stream)
    {
        var filter = new ResolvedSearchFilter
        {
            SearchMode = ImmichSearchModes.Metadata,
            Model = stream.Model,
            WithExif = true
        };

        ImmichAssetPage page = await ImmichManager.Instance.Api.SearchAssetsAsync(filter, stream.NextPage, _pageSize);

        int received = page?.Items?.Count ?? 0;
        bool got360 = false;

        if (received > 0)
        {
            foreach (ImmichAsset asset in page.Items)
            {
                if (asset != null && !string.IsNullOrEmpty(asset.id) && asset.Is360)
                {
                    stream.Buffer.Enqueue(asset);
                    got360 = true;
                }
            }
        }

        if (page == null || received == 0 ||
            string.IsNullOrEmpty(page.NextPage) || !int.TryParse(page.NextPage, out int next))
        {
            stream.Ended = true;
        }
        else
        {
            stream.NextPage = next;
        }

        return got360;
    }

    private bool AllStreamsEnded()
    {
        foreach (ModelStream stream in _streams)
        {
            if (!stream.Ended)
                return false;
        }
        return true;
    }

    private ModelStream PickNewestHead()
    {
        ModelStream best = null;
        DateTime bestDate = DateTime.MinValue;

        foreach (ModelStream stream in _streams)
        {
            if (stream.Buffer.Count == 0)
                continue;

            DateTime date = stream.Buffer.Peek().CapturedAt ?? DateTime.MinValue;
            if (best == null || date > bestDate)
            {
                best = stream;
                bestDate = date;
            }
        }

        return best;
    }
}
