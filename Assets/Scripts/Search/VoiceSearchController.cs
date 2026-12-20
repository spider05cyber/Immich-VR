using System;
using UnityEngine;
using Meta.XR.BuildingBlocks.AIBlocks;

public class VoiceSearchController : MonoBehaviour
{
    [Header("Meta AI Building Block Agents")]
    [SerializeField] private SpeechToTextAgent sttAgent;

    [Header("Intent parsing (Groq chat completions, see GroqIntentClient)")]
    [SerializeField] private string groqModel = "openai/gpt-oss-120b";
    [Tooltip("low, medium or high. Low is plenty for turning a sentence into search filters, and fastest.")]
    [SerializeField] private string reasoningEffort = "low";

    private const string DefaultSystemPromptTemplate =
        "You are the intent parser for a personal Immich photo and video library. " +
        "Today's date is {0}. " +
        "Respond ONLY with a JSON object. No markdown, reasoning, explanation or conversational reply. " +
        "For requests to find, show, search for, look up or browse photos or videos, use this shape: " +
        "{{\"action\":\"search_photos\",\"searchMode\":\"metadata\",\"query\":\"\",\"type\":\"\"," +
        "\"hasIsFavorite\":false,\"isFavorite\":false,\"takenAfter\":\"\",\"takenBefore\":\"\"," +
        "\"city\":\"\",\"country\":\"\",\"personNames\":[]}}. " +
        "Set searchMode to smart when the request includes a visual or semantic description, " +
        "such as dogs on a beach. Put only that description in query. " +
        "Set searchMode to metadata for structured-only requests: dates, favourites, media type, " +
        "named people or named locations. For metadata, query MUST be empty. " +
        "A visual description combined with structured filters still uses smart: populate query and those filters. " +
        "For January 2026 with no visual description, use metadata, an empty query, " +
        "takenAfter 2026-01-01 and takenBefore 2026-01-31. " +
        "Use type IMAGE for explicitly requested photos/pictures, VIDEO for videos, " +
        "and an empty type for either or unspecified media. " +
        "Use YYYY-MM-DD for dates. Resolve relative dates using today. Date boundaries are inclusive calendar days. " +
        "Populate only requested criteria. Never invent people, locations or IDs. " +
        "Set hasIsFavorite only when favourites, starred or non-favourite items are explicitly requested; " +
        "isFavorite is true for favourites and false for non-favourites. " +
        "Leave unused strings empty and personNames empty. " +
        "For other requests, return exactly {{\"action\":\"unsupported\"}}.";

    [Header("LLM instruction")]
    [SerializeField, TextArea(14, 24)]
    private string systemPromptTemplate = DefaultSystemPromptTemplate;

    public event Action<SearchIntent> OnSearchQueryResolved;
    public event Action OnUnsupportedRequest;
    public event Action<bool> OnListeningStateChanged;
    public event Action<string> OnError;

    public bool IsListening { get; private set; }
    public bool IsProcessing { get; private set; }

    private string _systemPrompt;

    private void OnEnable()
    {
        // Unity retains serialized Inspector values when a code initializer changes.
        // Migrate the old prompt so existing scenes request the new searchMode field.
        EnsureSearchModePrompt();
        if (sttAgent == null)
            Debug.LogWarning("[VoiceSearchController] Assign a SpeechToTextAgent in the Inspector.");
        else
            sttAgent.onTranscript.AddListener(HandleTranscript);
    }

    private void EnsureSearchModePrompt()
    {
        if (string.IsNullOrWhiteSpace(systemPromptTemplate) ||
            !systemPromptTemplate.Contains("\"searchMode\""))
        {
            systemPromptTemplate = DefaultSystemPromptTemplate;
        }
    }

    private void OnDisable()
    {
        if (sttAgent != null)
            sttAgent.onTranscript.RemoveListener(HandleTranscript);

        IsListening = false;
        IsProcessing = false;
    }

    public void StartListening()
    {
        if (IsListening || IsProcessing)
            return;
        if (sttAgent == null)
        {
            OnError?.Invoke("Voice search is not set up. Check the assigned agents.");
            return;
        }
        if (GroqManager.Instance == null || !GroqManager.Instance.IsConfigured)
        {
            OnError?.Invoke("Groq is not configured. Add your Groq API key in Settings.");
            return;
        }

        try
        {
            // Refresh on every request, not only OnEnable: date-sensitive searches
            // remain correct if the Search tab stays open across midnight.
            EnsureSearchModePrompt();
            _systemPrompt = string.Format(systemPromptTemplate, DateTime.Now.ToString("yyyy-MM-dd"));
            sttAgent.StartListening();
            IsListening = true;
            OnListeningStateChanged?.Invoke(true);
        }
        catch (Exception ex)
        {
            Debug.LogError($"[VoiceSearchController] Failed to start listening: {ex.Message}");
            IsListening = false;
            OnListeningStateChanged?.Invoke(false);
            OnError?.Invoke("Could not start voice search. Check the Unity Console.");
        }
    }

    public void StopListening()
    {
        if (!IsListening || sttAgent == null)
            return;

        try
        {
            sttAgent.StopNow();
        }
        catch (Exception ex)
        {
            Debug.LogError($"[VoiceSearchController] Failed to stop listening: {ex.Message}");
            OnError?.Invoke("Could not stop the microphone. Check the Unity Console.");
        }
        finally
        {
            IsListening = false;
            OnListeningStateChanged?.Invoke(false);
        }
    }

    private void HandleTranscript(string transcript)
    {
        IsListening = false;
        OnListeningStateChanged?.Invoke(false);

        Debug.Log($"[VoiceSearchController] STT transcript: '{transcript ?? "<null>"}'");

        if (string.IsNullOrWhiteSpace(transcript))
        {
            OnError?.Invoke("Didn't catch that. Try again.");
            return;
        }
        IsProcessing = true;
        _ = SendPromptSafeAsync(transcript);
    }

    private async System.Threading.Tasks.Task SendPromptSafeAsync(string transcript)
    {
        try
        {
            string apiKey = GroqManager.Instance != null ? GroqManager.Instance.ApiKey : null;
            string json = await GroqIntentClient.GetIntentJsonAsync(
                apiKey, groqModel, reasoningEffort, _systemPrompt, transcript);
            HandleLlmResponse(json);
        }
        catch (Exception ex)
        {
            Debug.LogError($"[VoiceSearchController] LLM request failed: {ex.Message}");
            IsProcessing = false;
            OnError?.Invoke("Voice search request failed. Check the Unity Console.");
        }
    }

    private void HandleLlmResponse(string response)
    {
        Debug.Log(
            $"[VoiceSearchController] LLM length={response?.Length ?? 0}, " +
            $"endsWithBrace={response?.TrimEnd().EndsWith("}") ?? false}, " +
            $"tail='{(response == null ? "<null>" : response.Substring(Math.Max(0, response.Length - 100)))}'");

        if (!IsProcessing)
            return;
        IsProcessing = false;

        if (string.IsNullOrWhiteSpace(response))
        {
            OnError?.Invoke("No response from voice search. Try again.");
            return;
        }

        string trimmed = response.Trim();
        int jsonStart = trimmed.IndexOf('{');
        int jsonEnd = trimmed.LastIndexOf('}');

        if (jsonStart < 0 || jsonEnd <= jsonStart)
        {
            OnError?.Invoke("Couldn't understand the search request. Try again.");
            return;
        }

        trimmed = trimmed.Substring(jsonStart, jsonEnd - jsonStart + 1);

        try
        {
            SearchIntent intent = JsonUtility.FromJson<SearchIntent>(trimmed);
            if (intent != null && string.Equals(intent.action, "unsupported", StringComparison.Ordinal))
            {
                OnUnsupportedRequest?.Invoke();
                return;
            }
            if (intent != null &&
                string.Equals(intent.action, "search_photos", StringComparison.Ordinal) &&
                intent.HasAnyCriteria)
            {
                intent.query = intent.query?.Trim() ?? string.Empty;
                intent.searchMode = ImmichSearchModes.Validate(intent.searchMode, intent.query);
                Debug.Log($"[VoiceSearchController] Search mode: {intent.searchMode}");
                OnSearchQueryResolved?.Invoke(intent);
                return;
            }
        }
        catch (Exception ex)
        {
            Debug.LogWarning($"[VoiceSearchController] Invalid intent JSON: {ex.Message}");
        }

        OnError?.Invoke("Couldn't understand the search request. Try again.");
    }
}