using System;
using System.Globalization;
using TMPro;
using UnityEngine;

/// <summary>
/// The 360 tab: a RecyclableGridView of every 360 photo and video in the
/// library, from automatically detected 360 cameras (see Pano360AssetSource
/// and Pano360Cameras). Tapping an item opens the shared
/// photo viewer, exactly like the Gallery and Search tabs; the viewer itself
/// decides to offer the immersive 360 view for 360 items, so behaviour is
/// the same wherever a 360 photo is opened from.
/// </summary>
public class Pano360UIController : MonoBehaviour
{
    [Header("360 tab references")]
    [SerializeField] private RecyclableGridView gridView;
    [Tooltip("Shown while loading, when nothing is found, or on error. Hidden once items appear.")]
    [SerializeField] private TMP_Text statusText;
    [Tooltip("Optional: date range of the visible items, like the Gallery tab's header.")]
    [SerializeField] private TMP_Text dateRangeLabel;

    [Header("Photo viewer")]
    [Tooltip("The window hidden while the viewer is open (same as the Gallery tab's panel).")]
    [SerializeField] private GameObject panel;

    [Header("360 camera detection")]
    [Tooltip("Extra camera-model keywords to treat as 360 cameras, on top of the built-in list (Pano360Cameras). Case-insensitive, matched anywhere in the model name.")]
    [SerializeField] private string[] extraModelKeywords = new string[0];

    [Header("Data")]
    [SerializeField, Min(1)] private int pageSize = 100;

    [Header("Messages")]
    [SerializeField] private string loadingMessage = "Loading 360 photos...";
    [SerializeField] private string emptyMessage = "No 360 photos found.";
    [SerializeField] private string noCamerasMessage = "No 360 cameras found in your library.";

    private Pano360AssetSource _source;
    private int _visibleFirstIndex = -1;
    private int _visibleLastIndex = -1;

    private void OnEnable()
    {
        if (gridView == null)
        {
            Debug.LogError("[Pano360UIController] Assign the 360 tab RecyclableGridView in the Inspector.");
            return;
        }

        bool firstActivation = _source == null;
        if (firstActivation)
            _source = new Pano360AssetSource(pageSize, extraModelKeywords);

        gridView.OnAssetClicked += HandleAssetClicked;
        gridView.OnVisibleRangeChanged += HandleVisibleRangeChanged;
        _source.OnDataChanged += HandleDataChanged;

        if (firstActivation)
            gridView.SetSource(_source);
        else
            gridView.Resume();

        RefreshStatus();
    }

    private void OnDisable()
    {
        if (gridView != null)
        {
            gridView.OnAssetClicked -= HandleAssetClicked;
            gridView.OnVisibleRangeChanged -= HandleVisibleRangeChanged;
        }

        if (_source != null)
            _source.OnDataChanged -= HandleDataChanged;
    }

    /// <summary>Re-fetches the 360 list (e.g. after uploading new 360 photos).</summary>
    public void Reload() => _source?.Reload();

    private void HandleAssetClicked(ImmichAsset asset)
    {
        if (PhotoViewerPresenter.Instance == null)
        {
            Debug.LogError("[Pano360UIController] No PhotoViewerPresenter found in the scene.");
            return;
        }

        PhotoViewerPresenter.Instance.Open(asset, panel);
    }

    private void HandleDataChanged()
    {
        RefreshStatus();
        RefreshDateRangeLabel();
    }

    private void HandleVisibleRangeChanged(int firstIndex, int lastIndex)
    {
        _visibleFirstIndex = firstIndex;
        _visibleLastIndex = lastIndex;
        RefreshDateRangeLabel();
    }

    private void RefreshStatus()
    {
        if (statusText == null || _source == null)
            return;

        string message;
        bool isError = false;

        if (!string.IsNullOrEmpty(_source.LastError))
        {
            message = _source.LastError;
            isError = true;
        }
        else if (_source.LoadedCount > 0)
        {
            message = string.Empty;
        }
        else if (_source.HasReachedEnd)
        {
            message = _source.DetectedModels.Count == 0 ? noCamerasMessage : emptyMessage;
        }
        else
        {
            message = loadingMessage;
        }

        bool visible = !string.IsNullOrEmpty(message) && _source.LoadedCount == 0;
        statusText.gameObject.SetActive(visible);
        statusText.text = message;
        statusText.color = isError ? Color.red : Color.white;
    }

    private void RefreshDateRangeLabel()
    {
        if (dateRangeLabel == null || _source == null)
            return;

        if (_visibleFirstIndex < 0 || _visibleLastIndex < 0)
        {
            dateRangeLabel.text = string.Empty;
            return;
        }

        DateTime? newest = _source.GetAssetAt(_visibleFirstIndex)?.CapturedAt;
        DateTime? oldest = _source.GetAssetAt(_visibleLastIndex)?.CapturedAt;

        if (newest == null && oldest == null)
        {
            dateRangeLabel.text = string.Empty;
            return;
        }

        DateTime newer = newest ?? oldest.Value;
        DateTime older = oldest ?? newest.Value;

        if (newer.Date == older.Date)
            dateRangeLabel.text = newer.ToString("MMM dd, yyyy", CultureInfo.InvariantCulture);
        else if (newer.Year != older.Year)
            dateRangeLabel.text = $"{newer.ToString("MMM dd yyyy", CultureInfo.InvariantCulture)} - {older.ToString("MMM dd yyyy", CultureInfo.InvariantCulture)}";
        else
            dateRangeLabel.text = $"{newer.ToString("MMM dd", CultureInfo.InvariantCulture)} - {older.ToString("MMM dd", CultureInfo.InvariantCulture)}, {newer.Year}";
    }
}
