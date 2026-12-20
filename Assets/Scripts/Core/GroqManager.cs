using System;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;

/// <summary>
/// Holds the Groq API key from Settings and gives it to the Meta AI agents.
///
/// The provider assets assigned below are used only as templates. At
/// startup this makes a runtime copy of each, swaps the copies into every
/// agent that used the original (SpeechToTextAgent, LlmAgent), and only ever
/// writes the key into the copies. The asset files therefore never hold a
/// key: in the editor, changes made to an asset in Play mode are not undone
/// and can be saved to disk, which could otherwise put a real key in the
/// project (and in Git).
/// </summary>
public class GroqManager : MonoBehaviour
{
    public static GroqManager Instance { get; private set; }

    [Header("Assign the OpenAIProvider assets used by LlmAgent / SpeechToTextAgent")]
    [SerializeField] private ScriptableObject sttProviderAsset;
    [SerializeField] private ScriptableObject chatProviderAsset;

    private const string ApiKeyFieldName = "apiKey";

    private const string AgentProviderFieldName = "providerAsset";

    private string _cachedKey;

    // Runtime copies of the provider assets. The key only goes in these.
    private ScriptableObject _sttRuntimeProvider;
    private ScriptableObject _chatRuntimeProvider;

    public bool IsConfigured => !string.IsNullOrEmpty(_cachedKey);

    /// <summary>The Groq API key from Settings, for code that calls Groq directly (GroqIntentClient).</summary>
    public string ApiKey => _cachedKey;

    public event Action OnSettingsChanged;

    private void Awake()
    {
        if (Instance != null && Instance != this)
        {
            Destroy(gameObject);
            return;
        }

        Instance = this;
        DontDestroyOnLoad(gameObject);

        CreateRuntimeProviders();

        // Explicit bootstrap call: no Save event has fired yet this session,
        // so we must actively pull whatever was persisted on a previous run.
        NativeSecureStore.OnSaved += HandleSettingsSaved;
        ReloadFromSettings(NativeSecureStore.Load());
    }

    private void Start()
    {
        // Agents that were inactive during Awake, or whose Awake ran after
        // ours, are picked up here too. Swapping is idempotent.
        SwapProvidersIntoAgents();
    }

    private void OnDestroy()
    {
        NativeSecureStore.OnSaved -= HandleSettingsSaved;

        if (Instance == this)
        {
            DestroyRuntimeCopy(ref _sttRuntimeProvider, sttProviderAsset);
            DestroyRuntimeCopy(ref _chatRuntimeProvider, chatProviderAsset);
        }
    }

    private void CreateRuntimeProviders()
    {
        _sttRuntimeProvider = MakeRuntimeCopy(sttProviderAsset);
        // If both slots point at the same asset, share one copy.
        _chatRuntimeProvider = chatProviderAsset == sttProviderAsset
            ? _sttRuntimeProvider
            : MakeRuntimeCopy(chatProviderAsset);

        SwapProvidersIntoAgents();
    }

    private static ScriptableObject MakeRuntimeCopy(ScriptableObject template)
    {
        if (template == null)
            return null;

        WarnIfTemplateHoldsKey(template);

        ScriptableObject copy = Instantiate(template);
        copy.name = template.name + " (runtime copy)";
        copy.hideFlags = HideFlags.DontSave; // never written to disk
        return copy;
    }

    private static void DestroyRuntimeCopy(ref ScriptableObject copy, ScriptableObject template)
    {
        if (copy != null && copy != template)
            Destroy(copy);
        copy = null;
    }

    /// <summary>
    /// A key saved into the asset file by the old behaviour would still be
    /// committed to Git, so point it out.
    /// </summary>
    private static void WarnIfTemplateHoldsKey(ScriptableObject template)
    {
        FieldInfo field = FindField(template.GetType(), ApiKeyFieldName);
        if (field != null && field.GetValue(template) is string value && !string.IsNullOrEmpty(value))
        {
            Debug.LogWarning($"[GroqManager] The asset '{template.name}' has an API key saved in it. " +
                             "Clear its apiKey field in the Inspector so the key isn't committed; " +
                             "GroqManager now only puts the key into a runtime copy.");
        }
    }

    /// <summary>
    /// Points every agent that references an original provider asset at its
    /// runtime copy: the serialized providerAsset field and any field the
    /// agent filled from it in Awake (SpeechToTextAgent._stt,
    /// LlmAgent._chatTask).
    /// </summary>
    private void SwapProvidersIntoAgents()
    {
        var swaps = new List<KeyValuePair<ScriptableObject, ScriptableObject>>();
        if (sttProviderAsset != null && _sttRuntimeProvider != null)
            swaps.Add(new KeyValuePair<ScriptableObject, ScriptableObject>(sttProviderAsset, _sttRuntimeProvider));
        if (chatProviderAsset != null && _chatRuntimeProvider != null && chatProviderAsset != sttProviderAsset)
            swaps.Add(new KeyValuePair<ScriptableObject, ScriptableObject>(chatProviderAsset, _chatRuntimeProvider));
        if (swaps.Count == 0)
            return;

        MonoBehaviour[] behaviours = FindObjectsByType<MonoBehaviour>(FindObjectsInactive.Include);
        foreach (MonoBehaviour behaviour in behaviours)
        {
            if (behaviour == null || FindField(behaviour.GetType(), AgentProviderFieldName) == null)
                continue; // not an AI agent

            for (Type type = behaviour.GetType(); type != null && type != typeof(MonoBehaviour); type = type.BaseType)
            {
                foreach (FieldInfo field in type.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                {
                    if (field.FieldType.IsValueType || field.FieldType == typeof(string))
                        continue;

                    object current = field.GetValue(behaviour);
                    if (current == null)
                        continue;

                    foreach (KeyValuePair<ScriptableObject, ScriptableObject> swap in swaps)
                    {
                        if (ReferenceEquals(current, swap.Key) && field.FieldType.IsInstanceOfType(swap.Value))
                        {
                            field.SetValue(behaviour, swap.Value);
                            break;
                        }
                    }
                }
            }
        }
    }

    private void HandleSettingsSaved(AppSettings settings)
    {
        ReloadFromSettings(settings);
    }

    public void ReloadFromSettings(AppSettings settings)
    {
        _cachedKey = settings?.groqApiKey;

        // Only ever the runtime copies, never the asset files.
        InjectKey(_sttRuntimeProvider);
        if (_chatRuntimeProvider != _sttRuntimeProvider)
            InjectKey(_chatRuntimeProvider);

        OnSettingsChanged?.Invoke();
    }

    private void InjectKey(ScriptableObject provider)
    {
        if (provider == null)
        {
            Debug.LogWarning("[GroqManager] Provider asset reference is not assigned in the Inspector.");
            return;
        }

        FieldInfo field = FindField(provider.GetType(), ApiKeyFieldName);
        if (field == null)
        {
            Debug.LogWarning($"[GroqManager] '{ApiKeyFieldName}' field not found on {provider.GetType().Name}. " +
                              "Meta's SDK may have renamed this field in a recent update.");
            return;
        }

        // An empty key also clears a previous one. Safe: this is a runtime copy.
        field.SetValue(provider, _cachedKey ?? string.Empty);
    }

    private static FieldInfo FindField(Type type, string fieldName)
    {
        while (type != null)
        {
            FieldInfo field = type.GetField(
                fieldName,
                BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);

            if (field != null) return field;

            type = type.BaseType;
        }

        return null;
    }
}