using System.Collections;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

public class SettingsController : MonoBehaviour
{
    [Header("Settings Inputs")]
    [SerializeField] private TMP_InputField urlInput;
    [SerializeField] private TMP_InputField immichApiKeyInput;
    [SerializeField] private TMP_InputField groqApiKeyInput;

    [Header("Shared Status")]
    [SerializeField] private Button testButton;
    [SerializeField] private TMP_Text statusText;   // used for both Save and Test

    private void OnEnable()
    {
        AppSettings settings = NativeSecureStore.Load();
        urlInput.text = settings.immichUrl ?? "";
        immichApiKeyInput.text = settings.immichApiKey ?? "";
        groqApiKeyInput.text = settings.groqApiKey ?? "";

        if (statusText != null)
            statusText.gameObject.SetActive(false);
    }

public void OnSaveClicked()
{
    bool success = NativeSecureStore.Save(new AppSettings
    {
        immichUrl = urlInput.text.Trim(),
        immichApiKey = immichApiKeyInput.text.Trim(),
        groqApiKey = groqApiKeyInput.text.Trim()
    });

    if (!success)
    {
        ShowStatus("Save failed", Color.red, 3f);
        return;
    }

    if (ImmichManager.Instance != null)
        ImmichManager.Instance.ReloadFromSettings();

    ShowStatus("Saved", Color.green, 2f);
}

    public async void OnTestClicked()
    {
        if (ImmichManager.Instance == null) return;

        if (testButton != null)
            testButton.interactable = false;

        ShowStatus("Testing...", Color.white, 0f);   // 0f = don't auto-hide yet

        ImmichManager.Instance.OnConnectivityTestCompleted += HandleTestResult;
        await ImmichManager.Instance.TestConnectivityAsync();
    }

    private void HandleTestResult(bool success, string message)
    {
        if (ImmichManager.Instance != null)
            ImmichManager.Instance.OnConnectivityTestCompleted -= HandleTestResult;

        string text = success ? "Connected successfully" : $"Failed: {message}";
        Color color = success ? Color.green : Color.red;

        ShowStatus(text, color, 5f);

        if (testButton != null)
            testButton.interactable = true;

        Debug.Log(success ? $"Immich OK: {message}" : $"Immich FAIL: {message}");
    }

    public void PasteInto(TMP_InputField field)
    {
        if (field == null) return;

        string clipboard = GUIUtility.systemCopyBuffer;   // works on Quest
        if (!string.IsNullOrEmpty(clipboard))
        {
            field.text = clipboard;
            field.caretPosition = clipboard.Length;
        }
    }

    // ---------- Shared helper ----------
    private void ShowStatus(string message, Color color, float hideAfterSeconds)
    {
        if (statusText == null) return;

        statusText.gameObject.SetActive(true);
        statusText.text = message;
        statusText.color = color;

        StopAllCoroutines();

        if (hideAfterSeconds > 0f)
            StartCoroutine(HideStatusAfterDelay(hideAfterSeconds));
    }

    private IEnumerator HideStatusAfterDelay(float seconds)
    {
        yield return new WaitForSeconds(seconds);
        if (statusText != null)
            statusText.gameObject.SetActive(false);
    }
}