using System;
using System.Threading.Tasks;
using UnityEngine;

public class ImmichManager : MonoBehaviour
{
  public static ImmichManager Instance { get; private set; }

  public ImmichApiClient Api { get; private set; }

  public bool IsConfigured =>
      !string.IsNullOrEmpty(Api?.BaseUrl) &&
      !string.IsNullOrEmpty(Api?.ApiKey);

  public event Action OnSettingsChanged;
  public event Action<bool, string> OnConnectivityTestCompleted; // success, message

  private void Awake()
  {
    if (Instance != null && Instance != this)
    {
      Destroy(gameObject);
      return;
    }
    Instance = this;
    DontDestroyOnLoad(gameObject);

    NativeSecureStore.OnSaved += HandleSettingsSaved;
    ReloadFromSettings(NativeSecureStore.Load());
  }

  private void OnDestroy()
  {
    NativeSecureStore.OnSaved -= HandleSettingsSaved;
  }

  private void HandleSettingsSaved(AppSettings settings) => ReloadFromSettings(settings);
  public void ReloadFromSettings() => ReloadFromSettings(NativeSecureStore.Load());

  public void ReloadFromSettings(AppSettings settings)
  {
    Api = new ImmichApiClient(settings.immichUrl, settings.immichApiKey);
    OnSettingsChanged?.Invoke();
  }

  public async Task TestConnectivityAsync()
  {
    if (!IsConfigured)
    {
      OnConnectivityTestCompleted?.Invoke(false, "URL or API key is missing");
      return;
    }

    try
    {
      bool ok = await Api.PingAsync();
      OnConnectivityTestCompleted?.Invoke(ok, ok ? "Connected successfully" : "Server responded but ping failed");
    }
    catch (Exception ex)
    {
      OnConnectivityTestCompleted?.Invoke(false, $"Failed: {ex.Message}");
    }
  }
}