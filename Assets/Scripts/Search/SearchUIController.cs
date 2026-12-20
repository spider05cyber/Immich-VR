using System;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

public class SearchUIController : MonoBehaviour
{
    private enum ButtonState { Idle, Listening, Thinking, Searching, Error }

    [Header("Search tab UI")]
    [SerializeField] private Button searchButton;
    [SerializeField] private TMP_Text statusText;
    [SerializeField] private RecyclableGridView searchGridView;

    [Header("Search button contents")]
    [SerializeField] private TMP_Text buttonLabel;
    [SerializeField] private Image buttonIcon;

    [Header("Search button icons (per state)")]
    [SerializeField] private Sprite idleIcon;
    [SerializeField] private Sprite listeningIcon;
    [SerializeField] private Sprite thinkingIcon;
    [SerializeField] private Sprite searchingIcon;
    [SerializeField] private Sprite errorIcon;

    [Header("Search button labels (per state)")]
    [SerializeField] private string idleLabel = "Search";
    [SerializeField] private string listeningLabel = "Listening...";
    [SerializeField] private string thinkingLabel = "Thinking...";
    [SerializeField] private string searchingLabel = "Searching...";
    [SerializeField] private string errorLabel = "Try again";

    [Header("Voice input")]
    [SerializeField] private VoiceSearchController voiceSearchController;

    [Header("Search pills (filters shown above the window)")]
    [Tooltip("Optional. If empty, one is added to this object at runtime and styled from the Search button.")]
    [SerializeField] private SearchPillsView pillsView;

    [Header("Data")]
    [SerializeField, Min(1)] private int searchPageSize = 60;
  [SerializeField, Min(0.1f)] private float errorRevertDelaySeconds = 2f;

  [Header("Photo viewer")]
    [SerializeField] private GameObject searchPanel;

    private SearchAssetSource _searchSource;
    private bool _isSubscribed;
    private bool _isSearching;

    private bool HasVisibleResults => (_searchSource?.TotalCount ?? 0) > 0;

private void OnEnable()
{
    if (searchGridView == null)
    {
        Debug.LogError(
            "[SearchUIController] Assign the Search tab " +
            "RecyclableGridView in the Inspector.");
        return;
    }

    bool firstActivation = _searchSource == null;

    if (firstActivation)
        _searchSource = new SearchAssetSource(searchPageSize);

    if (voiceSearchController == null)
    {
        Debug.LogWarning(
            "[SearchUIController] Assign a VoiceSearchController " +
            "in the Inspector.");
    }

    searchGridView.OnAssetClicked += HandleAssetClicked;

    EnsurePillsView();
    pillsView.PillRemoveRequested -= HandlePillRemoveRequested;
    pillsView.PillRemoveRequested += HandlePillRemoveRequested;

    // Set the source once. On return from the viewer,
    // preserve the search results and scroll position.
    if (firstActivation)
        searchGridView.SetSource(_searchSource);
    else
        searchGridView.Resume();

    SubscribeToVoiceSearch();
    SetStatus(string.Empty, false);
    SetButtonState(ButtonState.Idle);
}

private void OnDisable()
{
    if (searchGridView != null)
        searchGridView.OnAssetClicked -= HandleAssetClicked;
    if (pillsView != null)
        pillsView.PillRemoveRequested -= HandlePillRemoveRequested;

    UnsubscribeFromVoiceSearch();
    CancelInvoke(nameof(RevertButtonToIdle));
}

private void HandleAssetClicked(ImmichAsset asset)
{
    if (PhotoViewerPresenter.Instance == null)
    {
        Debug.LogError(
            "[SearchUIController] No PhotoViewerPresenter " +
            "found in the scene.");
        return;
    }

    if (searchPanel == null)
    {
        Debug.LogError(
            "[SearchUIController] Assign the Search panel " +
            "in the Inspector.");
        return;
    }

    PhotoViewerPresenter.Instance.Open(asset, searchPanel);
}

    public void OnSearchClicked()
    {
        if (voiceSearchController == null)
        {
            ShowErrorThenRevert("Voice search is not set up.");
            return;
        }
        if (voiceSearchController.IsListening)
        {
            voiceSearchController.StopListening();
            return;
        }
        if (voiceSearchController.IsProcessing || _isSearching)
            return;
        if (ImmichManager.Instance == null || !ImmichManager.Instance.IsConfigured)
        {
            ShowErrorThenRevert("Immich is not configured. Check Settings.");
            return;
        }

        SetStatus(string.Empty, false);
        SetButtonState(ButtonState.Listening);
        voiceSearchController.StartListening();
    }

    public void OnClearClicked()
    {
        _searchSource?.Clear();
        pillsView?.Clear();
        SetStatus(string.Empty, false);
        SetButtonState(ButtonState.Idle);
    }

    private void HandleVoiceListeningStateChanged(bool isListening)
    {
        SetButtonState(isListening ? ButtonState.Listening : ButtonState.Thinking);
    }

    private void HandleVoiceUnsupportedRequest()
    {
        // Only the Search tab is supported. Never render arbitrary LLM prose.
        SetStatus("Ask me to find photos or videos.", false);
        SetButtonState(ButtonState.Idle);
    }

    private void HandleVoiceError(string message)
    {
        ShowErrorThenRevert(message);
    }

    private void HandleVoiceSearchQuery(SearchIntent intent)
    {
        RunSearch(intent);
    }

    private async void RunSearch(SearchIntent intent)
    {
        if (intent == null || !intent.HasAnyCriteria)
        {
            ShowErrorThenRevert("Didn't catch a search request. Try again.");
            return;
        }
        if (_isSearching)
            return;
        if (ImmichManager.Instance == null || !ImmichManager.Instance.IsConfigured)
        {
            ShowErrorThenRevert("Immich is not configured. Check Settings.");
            return;
        }
        if (_searchSource == null || searchGridView == null)
        {
            ShowErrorThenRevert("Search view is not configured.");
            return;
        }

        _isSearching = true;
        if (searchButton != null)
            searchButton.interactable = false;
        // Show what was understood straight away; "not found" flags are
        // added once the person names have been looked up.
        pillsView?.Show(SearchPillBuilder.Build(intent, null));
        SetButtonState(ButtonState.Searching);
        SetStatus(string.Empty, false);

        try
        {
            await _searchSource.RunSearchAsync(intent);
            int resultCount = _searchSource.TotalCount ?? 0;
            SetStatus(resultCount == 0 ? "No matching photos or videos found." : string.Empty, false);
            SetButtonState(ButtonState.Idle);
        }
        catch (Exception ex)
        {
            Debug.LogError($"[SearchUIController] Search failed: {ex.Message}");
            ShowErrorThenRevert("Search failed. Check the Unity Console.");
        }
        finally
        {
            _isSearching = false;
            if (searchButton != null)
                searchButton.interactable = true;
            RefreshPills();
        }
    }

    private void EnsurePillsView()
    {
        if (pillsView == null)
            pillsView = GetComponent<SearchPillsView>();
        if (pillsView == null)
            pillsView = gameObject.AddComponent<SearchPillsView>();

        pillsView.ApplyDefaultStyle(
            searchButton != null ? searchButton.image : null,
            buttonLabel != null ? buttonLabel.font : null);
    }

    private void RefreshPills()
    {
        if (pillsView == null)
            return;
        pillsView.Show(SearchPillBuilder.Build(
            _searchSource?.CurrentIntent,
            _searchSource?.UnmatchedPersonNames));
    }

    /// <summary>
    /// X pressed on a pill: remove that filter and search again. If no
    /// filters are left, clear the search instead.
    /// </summary>
    private void HandlePillRemoveRequested(SearchPill pill)
    {
        if (pill == null || _isSearching)
            return;
        if (voiceSearchController != null &&
            (voiceSearchController.IsListening || voiceSearchController.IsProcessing))
            return;

        SearchIntent current = _searchSource?.CurrentIntent;
        if (current == null)
        {
            pillsView?.Clear();
            return;
        }

        SearchIntent next = SearchIntentEditor.Without(current, pill);
        if (!next.HasAnyCriteria)
        {
            OnClearClicked();
            return;
        }

        if (pill.Kind == SearchPillKind.UnmatchedPerson)
        {
            // That name was never sent to Immich, so the results don't
            // change; just drop the pill.
            _searchSource.DismissUnmatchedPerson(pill.Value);
            RefreshPills();
            return;
        }

        RunSearch(next);
    }

    private void SubscribeToVoiceSearch()
    {
        if (_isSubscribed || voiceSearchController == null)
            return;
        voiceSearchController.OnSearchQueryResolved += HandleVoiceSearchQuery;
        voiceSearchController.OnListeningStateChanged += HandleVoiceListeningStateChanged;
        voiceSearchController.OnUnsupportedRequest += HandleVoiceUnsupportedRequest;
        voiceSearchController.OnError += HandleVoiceError;
        _isSubscribed = true;
    }

    private void UnsubscribeFromVoiceSearch()
    {
        if (!_isSubscribed || voiceSearchController == null)
            return;
        voiceSearchController.OnSearchQueryResolved -= HandleVoiceSearchQuery;
        voiceSearchController.OnListeningStateChanged -= HandleVoiceListeningStateChanged;
        voiceSearchController.OnUnsupportedRequest -= HandleVoiceUnsupportedRequest;
        voiceSearchController.OnError -= HandleVoiceError;
        _isSubscribed = false;
    }

    private void ShowErrorThenRevert(string message)
    {
        SetStatus(message, true);
        SetButtonState(ButtonState.Error);
        CancelInvoke(nameof(RevertButtonToIdle));
        Invoke(nameof(RevertButtonToIdle), errorRevertDelaySeconds);
    }

    private void RevertButtonToIdle()
    {
        SetButtonState(ButtonState.Idle);
    }

    private void SetButtonState(ButtonState state)
    {
        string label;
        Sprite icon;
        switch (state)
        {
            case ButtonState.Listening:
                label = listeningLabel; icon = listeningIcon; break;
            case ButtonState.Thinking:
                label = thinkingLabel; icon = thinkingIcon; break;
            case ButtonState.Searching:
                label = searchingLabel; icon = searchingIcon; break;
            case ButtonState.Error:
                label = errorLabel; icon = errorIcon; break;
            default:
                label = idleLabel; icon = idleIcon; break;
        }
        // Pill X buttons only work while nothing else is happening.
        pillsView?.SetInteractable(state == ButtonState.Idle || state == ButtonState.Error);

        if (buttonLabel != null)
            buttonLabel.text = label;
        if (buttonIcon != null && icon != null)
        {
            buttonIcon.sprite = icon;
            buttonIcon.enabled = true;
        }
    }

    private void SetStatus(string message, bool isError)
    {
        if (statusText == null)
            return;
        bool visible = !string.IsNullOrWhiteSpace(message) && !HasVisibleResults;
        statusText.gameObject.SetActive(visible);
        statusText.text = message;
        statusText.color = isError ? Color.red : Color.white;
    }
}