using System;
using System.Globalization;
using TMPro;
using UnityEngine;

/// <summary>
/// Controller for the Gallery tab only.
///
/// Gallery always displays the normal chronological Immich library. Search
/// results belong to SearchUIController and the separate Search tab, so this
/// class has no VoiceSearchController or SearchAssetSource dependency.
/// </summary>
public class GalleryUIController : MonoBehaviour
{
    [Header("Gallery tab references")]
    [SerializeField] private RecyclableGridView galleryGridView;

    [Header("Timeline header")]
    // Assign a Text/TMP_Text that is a SIBLING of the ScrollRect (not a child
    // of its Content!), anchored top-left, so it floats over the grid instead
    // of scrolling with it.
    [SerializeField] private TMP_Text dateRangeLabel;

    [Header("Photo viewer")]
    // The whole gallery window GameObject (grid + timeline header + chrome),
    // hidden while the viewer is open. Not just the grid, so the header
    // above doesn't linger on screen behind the popup. Handed to the shared
    // PhotoViewerPresenter, which also backs the Search tab — see
    // PhotoViewerPresenter.cs for the passthrough-dimming / show-hide logic.
    [SerializeField] private GameObject galleryPanel;

    [Header("Data")]
    [SerializeField, Min(1)] private int libraryPageSize = 100;

    private ChronologicalAssetSource _librarySource;
    private int _visibleFirstIndex = -1;
    private int _visibleLastIndex = -1;

    private void OnEnable()
    {
        if (galleryGridView == null)
        {
            Debug.LogError("[GalleryUIController] Assign the Gallery tab RecyclableGridView in the Inspector.");
            return;
        }

        // Keep this source while the Gallery tab remains alive. It retains the
        // lightweight metadata pages already fetched; thumbnail texture caching
        // is handled separately by ThumbnailCache.
        bool firstActivation = _librarySource == null;
        if (firstActivation)
            _librarySource = new ChronologicalAssetSource(libraryPageSize);

        galleryGridView.OnVisibleRangeChanged += HandleVisibleRangeChanged;
        galleryGridView.OnAssetClicked += HandleAssetClicked;
        _librarySource.OnDataChanged += HandleLibraryDataChanged;

        // SetSource resets scroll position to the top — correct the first
        // time this tab is ever shown, wrong every time after. OnEnable
        // fires again whenever galleryPanel is reactivated after the photo
        // viewer closes, so without this split, returning from the viewer
        // would always snap back to the top of the gallery instead of
        // resuming where the user left off.
        if (firstActivation)
            galleryGridView.SetSource(_librarySource);
        else
            galleryGridView.Resume();
    }

    private void OnDisable()
    {
        if (galleryGridView != null)
        {
            galleryGridView.OnVisibleRangeChanged -= HandleVisibleRangeChanged;
            galleryGridView.OnAssetClicked -= HandleAssetClicked;
        }

        if (_librarySource != null)
            _librarySource.OnDataChanged -= HandleLibraryDataChanged;
    }

    /// <summary>
    /// Delegates to the shared PhotoViewerPresenter (also used by the Search
    /// tab), handing it this tab's own panel to hide/restore.
    /// </summary>
    private void HandleAssetClicked(ImmichAsset asset)
    {
        if (PhotoViewerPresenter.Instance == null)
        {
            Debug.LogError("[GalleryUIController] No PhotoViewerPresenter found in the scene.");
            return;
        }

        PhotoViewerPresenter.Instance.Open(asset, galleryPanel);
    }

    private void HandleVisibleRangeChanged(int firstIndex, int lastIndex)
    {
        _visibleFirstIndex = firstIndex;
        _visibleLastIndex = lastIndex;
        RefreshDateRangeLabel();
    }

    // A visible index range can stay the same while the assets AT those
    // indices change (e.g. a page finishes loading after we already reported
    // a range full of nulls), so re-render on data arrival too.
    private void HandleLibraryDataChanged() => RefreshDateRangeLabel();

    private void RefreshDateRangeLabel()
    {
        if (dateRangeLabel == null || _librarySource == null)
            return;

        if (_visibleFirstIndex < 0 || _visibleLastIndex < 0)
        {
            dateRangeLabel.text = string.Empty;
            return;
        }

        // Newest-first order: the topmost visible asset is the newer date,
        // the bottommost visible asset is the older date.
        ImmichAsset newestVisible = _librarySource.GetAssetAt(_visibleFirstIndex);
        ImmichAsset oldestVisible = _librarySource.GetAssetAt(_visibleLastIndex);

        dateRangeLabel.text = FormatDateRange(newestVisible?.CapturedAt, oldestVisible?.CapturedAt);
    }

    private static string FormatDateRange(DateTime? newest, DateTime? oldest)
    {
        if (newest == null && oldest == null)
            return string.Empty; // thumbnails for this range haven't loaded yet

        DateTime newer = newest ?? oldest.Value;
        DateTime older = oldest ?? newest.Value;

        if (newer.Date == older.Date)
            return newer.ToString("MMM dd, yyyy", CultureInfo.InvariantCulture); // just return the single date like "Jan 1, 2024"

        if (newer.Year != older.Year) // we know the year is different, so include it in both dates
            return $"{newer.ToString("MMM dd yyyy", CultureInfo.InvariantCulture)} - {older.ToString("MMM dd yyyy", CultureInfo.InvariantCulture)}";

        if (newer.Month != older.Month) // same year, different months, so include the month in both dates
            return $"{newer.ToString("MMM dd", CultureInfo.InvariantCulture)} - {older.ToString("MMM dd", CultureInfo.InvariantCulture)}, {newer.Year}";

        return $"{newer.ToString("MMM dd", CultureInfo.InvariantCulture)} - {older.ToString("dd", CultureInfo.InvariantCulture)}, {newer.Year}"; // same year, same month, so only include the month in the first date
    }
}