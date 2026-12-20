using System;

/// <summary>
/// A flat, index-addressable source of Immich assets for RecyclableGridView.
///
/// The grid deliberately knows nothing about whether assets are from the full
/// chronological library or from an LLM-triggered search. It asks only:
/// - How many results are there?
/// - What asset belongs at index N?
/// - Has the source received new data that requires a refresh?
/// </summary>
public interface IAssetSource
{
  /// <summary>
  /// Total number of assets known by the source. Null means the source has
  /// not yet received its first server response.
  /// </summary>
  int? TotalCount { get; }

  /// <summary>
  /// Raised when data arrives, changes, or is cleared. The grid subscribes
  /// once and then recalculates its content height and visible cells.
  /// </summary>
  event Action OnDataChanged;

  /// <summary>
  /// Returns the asset at a 0-based index, or null when that index has not
  /// been loaded yet. Returning null is normal for a paged source: the grid
  /// can render a placeholder while the source fetches the next page.
  /// </summary>
  ImmichAsset GetAssetAt(int index);

  /// <summary>
  /// Requests data if necessary. For a paged library source this requests the
  /// next page; for a fixed, already-loaded search result source it is a no-op.
  /// This method must return immediately and must not block the Unity thread.
  /// </summary>
  void EnsureLoaded();
}