using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using UnityEngine;

/// <summary>
/// Data source for the currently active Immich search result set.
///
/// It implements the same IAssetSource contract as ChronologicalAssetSource,
/// allowing RecyclableGridView to render search results with the exact same
/// cells, object pool and thumbnail cache used by chronological browsing.
///
/// Owns the whole "intent -> real request" pipeline for voice search: it
/// takes a SearchIntent from VoiceSearchController, resolves any spoken
/// person names to real Immich person IDs (cached per-session so repeat
/// names don't re-hit the network), builds a ResolvedSearchFilter, and only
/// then calls ImmichApiClient. A new query replaces the previous results and
/// resets paging state.
/// </summary>
public class SearchAssetSource : IAssetSource
{
    private readonly List<ImmichAsset> _results = new List<ImmichAsset>();
    private readonly int _pageSize;

    // Session-lifetime cache of resolved person names -> Immich person IDs.
    // Person IDs don't change, so this avoids re-querying /search/person
    // every time the same name comes up in a later voice search.
    private readonly Dictionary<string, string> _personIdCache =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    // Spoken names that matched no Immich person in the current search.
    // Kept so the UI can show them as "not found" pills.
    private readonly List<string> _unmatchedPersonNames = new List<string>();

    private SearchIntent _intent;
    private string[] _resolvedPersonIds;
    private int? _nextPageToken;
    private bool _fetchInFlight;
    private bool _hasReachedEnd;
    private bool _hasReceivedFirstResponse;
    private int _lastServerReportedTotal;

    public int? TotalCount =>
        _hasReceivedFirstResponse
            ? _results.Count + (_hasReachedEnd ? 0 : 1)
            : (int?)null;

    public string Query => _intent?.query;

    /// <summary>The intent of the current search (null when cleared).</summary>
    public SearchIntent CurrentIntent => _intent;

    /// <summary>Spoken names in the current search that matched nobody in Immich.</summary>
    public IReadOnlyList<string> UnmatchedPersonNames => _unmatchedPersonNames;
    public bool IsSearching => _fetchInFlight;

    public event Action OnDataChanged;

    public SearchAssetSource(int pageSize = 60)
    {
        _pageSize = Mathf.Clamp(pageSize, 1, 1000);
    }

    public ImmichAsset GetAssetAt(int index)
    {
        if (index < 0)
            return null;

        if (index < _results.Count)
            return _results[index];

        // Reaching the loaded edge while scrolling requests the next page.
        EnsureLoaded();
        return null;
    }

    /// <summary>
    /// Starts a new search from an LLM-resolved intent and clears prior
    /// results immediately. Resolves any personNames to Immich person IDs
    /// before the first page is fetched.
    /// </summary>
    public async Task RunSearchAsync(SearchIntent intent)
    {
        _intent = intent;
        _resolvedPersonIds = null;
        _unmatchedPersonNames.Clear();
        _nextPageToken = null;
        _hasReachedEnd = false;
        _hasReceivedFirstResponse = false;
        _results.Clear();
        OnDataChanged?.Invoke();

        if (intent == null || !intent.HasAnyCriteria)
        {
            _hasReachedEnd = true;
            return;
        }

        intent.searchMode = ImmichSearchModes.Validate(intent.searchMode, intent.query);
        await ResolvePersonIdsAsync(intent);
        await FetchNextPageAsync();
    }

    public void EnsureLoaded()
    {
        if (_fetchInFlight || _hasReachedEnd || _intent == null)
            return;

        _ = FetchNextPageAsync();
    }

    public void Clear()
    {
        _intent = null;
        _resolvedPersonIds = null;
        _unmatchedPersonNames.Clear();
        _nextPageToken = null;
        _hasReachedEnd = true;
        _hasReceivedFirstResponse = false;
        _results.Clear();
        OnDataChanged?.Invoke();
    }

    /// <summary>
    /// Looks up each spoken name via ImmichApiClient.FindPersonIdAsync,
    /// caching hits for the rest of the session. A name that resolves to
    /// nothing is dropped silently (logged as a warning) rather than
    /// failing the whole search — the remaining filters/query still run.
    /// </summary>
    private async Task ResolvePersonIdsAsync(SearchIntent intent)
    {
        if (intent.personNames == null || intent.personNames.Length == 0)
            return;

        if (ImmichManager.Instance == null || !ImmichManager.Instance.IsConfigured)
        {
            Debug.LogWarning("[SearchAssetSource] Immich is not configured; cannot resolve person names.");
            return;
        }

        var ids = new List<string>();

        foreach (string rawName in intent.personNames)
        {
            string name = rawName?.Trim();
            if (string.IsNullOrWhiteSpace(name))
                continue;

            if (!_personIdCache.TryGetValue(name, out string id))
            {
                try
                {
                    id = await ImmichManager.Instance.Api.FindPersonIdAsync(name);
                }
                catch (Exception ex)
                {
                    Debug.LogWarning($"[SearchAssetSource] Person lookup failed for '{name}': {ex.Message}");
                    id = null;
                }

                if (id != null)
                    _personIdCache[name] = id;
            }

            if (id != null)
                ids.Add(id);
            else
            {
                Debug.LogWarning($"[SearchAssetSource] No matching person found for '{name}'. Dropping that filter.");
                if (!_unmatchedPersonNames.Exists(n => string.Equals(n, name, StringComparison.OrdinalIgnoreCase)))
                    _unmatchedPersonNames.Add(name);
            }
        }

        _resolvedPersonIds = ids.Count > 0 ? ids.ToArray() : null;
    }

    /// <summary>
    /// Removes a name that matched nobody from the current search without
    /// fetching again: it was never part of the request sent to Immich, so
    /// the results stay the same.
    /// </summary>
    public void DismissUnmatchedPerson(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return;
        string trimmed = name.Trim();

        _unmatchedPersonNames.RemoveAll(n => string.Equals(n, trimmed, StringComparison.OrdinalIgnoreCase));

        if (_intent?.personNames != null)
        {
            _intent.personNames = Array.FindAll(_intent.personNames,
                n => !string.Equals(n?.Trim(), trimmed, StringComparison.OrdinalIgnoreCase));
        }
    }

    private ResolvedSearchFilter BuildFilter()
    {
        if (_intent == null)
            return null;

        return new ResolvedSearchFilter
        {
            SearchMode = _intent.searchMode,
            Query = _intent.query,
            Type = _intent.type,
            IsFavorite = _intent.hasIsFavorite ? _intent.isFavorite : (bool?)null,
            TakenAfter = _intent.takenAfter,
            TakenBefore = _intent.takenBefore,
            City = _intent.city,
            Country = _intent.country,
            PersonIds = _resolvedPersonIds
        };
    }

    private async Task FetchNextPageAsync()
    {
        if (_fetchInFlight || _hasReachedEnd || _intent == null)
            return;

        if (ImmichManager.Instance == null || !ImmichManager.Instance.IsConfigured)
        {
            Debug.LogWarning("[SearchAssetSource] Immich is not configured. Check Settings.");
            return;
        }

        _fetchInFlight = true;

        try
        {
            int pageNumber = _nextPageToken ?? 1;
            ResolvedSearchFilter filter = BuildFilter();
            ImmichAssetPage page = await ImmichManager.Instance.Api.SearchAssetsAsync(filter, pageNumber, _pageSize);

            if (page == null)
            {
                _hasReachedEnd = true;
                return;
            }

            if (page.Items != null && page.Items.Count > 0)
                _results.AddRange(page.Items);

            _lastServerReportedTotal = page.Total;
            _hasReceivedFirstResponse = true;

      if (string.IsNullOrEmpty(page.NextPage) || !int.TryParse(page.NextPage, out int parsedNext))
      {
        _nextPageToken = null;
        _hasReachedEnd = true;
      }
      else
      {
        _nextPageToken = parsedNext;
        _hasReachedEnd = (page.Items?.Count ?? 0) == 0;
      }
            
            Debug.Log(
    $"[SearchAssetSource] Results ready: " +
    $"loaded={_results.Count}, totalCount={TotalCount}, " +
    $"isFetching={_fetchInFlight}");

            OnDataChanged?.Invoke();
        }
        catch (Exception ex)
        {
            Debug.LogError($"[SearchAssetSource] Search failed: {ex.Message}");
            _hasReachedEnd = true;
            OnDataChanged?.Invoke();
        }
        finally
        {
            _fetchInFlight = false;
        }
    }
}