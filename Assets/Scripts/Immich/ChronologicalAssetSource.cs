using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using UnityEngine;

/// <summary>
/// Paged newest-first source for the Gallery tab.
/// Uses Immich POST /api/search/metadata with numeric page numbers:
/// page 1, page 2, page 3, etc.
/// </summary>
public class ChronologicalAssetSource : IAssetSource
{
  private readonly List<ImmichAsset> _loadedAssets =
      new List<ImmichAsset>();

  private readonly int _pageSize;

  private int? _nextPageToken = 1;  // start at page 1
  private bool _fetchInFlight;
  private bool _hasReachedEnd;
  private bool _hasReceivedFirstResponse;
  private int _lastServerReportedTotal;

  /// <summary>
  /// Item count the grid should render. Rather than the unreliable
  /// server-reported total, this reports what has actually been loaded, plus
  /// one extra "lookahead" slot while more pages might still exist.
  /// Rendering that lookahead slot is what makes RecyclableGridView call
  /// GetAssetAt() past the loaded edge, which is what triggers the next page
  /// fetch. Without a lookahead slot, the grid's content height gets capped
  /// at exactly what's already loaded, and scrolling further never asks for
  /// more data
  /// </summary>
  public int? TotalCount =>
      _hasReceivedFirstResponse
          ? _loadedAssets.Count + (_hasReachedEnd ? 0 : 1)
          : (int?)null;

  public event Action OnDataChanged;

  public ChronologicalAssetSource(int pageSize = 100)
  {
    _pageSize = Mathf.Clamp(pageSize, 1, 1000);
  }

  public ImmichAsset GetAssetAt(int index)
  {
    if (index < 0)
      return null;

    if (index < _loadedAssets.Count)
      return _loadedAssets[index];

    EnsureLoaded();
    return null;
  }

  public void EnsureLoaded()
  {
    if (_fetchInFlight || _hasReachedEnd)
      return;

    _ = FetchNextPageAsync();
  }


  private async Task FetchNextPageAsync()
  {
    if (ImmichManager.Instance == null || !ImmichManager.Instance.IsConfigured)
    {
      Debug.LogWarning("[ChronologicalAssetSource] Immich is not configured. Check Settings.");
      return;
    }

    if (_nextPageToken == null)
    {
      _hasReachedEnd = true;
      return;
    }

    _fetchInFlight = true;

    try
    {
      Debug.Log($"[ChronologicalAssetSource] Requesting gallery page {_nextPageToken}, size={_pageSize}");

      ImmichAssetPage result = await ImmichManager.Instance.Api.GetAssetsPageAsync(
          _nextPageToken.Value, _pageSize);

      if (result == null)
      {
        _hasReachedEnd = true;
        return;
      }

      _lastServerReportedTotal = result.Total;
      _hasReceivedFirstResponse = true;
      int receivedCount = result.Items?.Count ?? 0;

      if (receivedCount > 0)
        _loadedAssets.AddRange(result.Items);

      // Server returns nextPage as a string; parse it into our int storage.
      if (string.IsNullOrEmpty(result.NextPage) ||
          !int.TryParse(result.NextPage, out int parsedNextPage))
      {
        _nextPageToken = null;
      }
      else
      {
        _nextPageToken = parsedNextPage;
      }

      _hasReachedEnd = _nextPageToken == null || receivedCount == 0;

      Debug.Log($"[ChronologicalAssetSource] Received {receivedCount} assets. " +
                 $"Loaded {_loadedAssets.Count} (grid count reported as {TotalCount}, " +
                 $"server-reported total was {_lastServerReportedTotal} — deprecated field, " +
                 $"do not rely on it). Finished={_hasReachedEnd}");

      OnDataChanged?.Invoke();
    }
    catch (Exception ex)
    {
      Debug.LogError($"[ChronologicalAssetSource] Failed to load gallery page {_nextPageToken}: {ex}");
    }
    finally
    {
      _fetchInFlight = false;
    }
  }
}