using System;
using UnityEngine;

public static class NativeSecureStore
{
  public static event Action<AppSettings> OnSaved;

#if UNITY_ANDROID && !UNITY_EDITOR
    private static AndroidJavaObject _cachedStore;

    private static AndroidJavaObject GetInstance()
    {
        if (_cachedStore != null) return _cachedStore;

        using (AndroidJavaClass unityPlayer = new AndroidJavaClass("com.unity3d.player.UnityPlayer"))
        using (AndroidJavaObject activity = unityPlayer.GetStatic<AndroidJavaObject>("currentActivity"))
        {
            _cachedStore = new AndroidJavaObject("com.defaultcompany.immichviewer.SecureStore", activity);
        }

        return _cachedStore;
    }

    public static bool Save(AppSettings settings)
    {
        try
        {
            AndroidJavaObject store = GetInstance();
            string json = JsonUtility.ToJson(settings);
            store.Call("saveJson", json);
            OnSaved?.Invoke(settings);
            return true;
        }
        catch (Exception ex)
        {
            Debug.LogError($"[SecureStore] Save failed: {ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }

    public static AppSettings Load()
    {
        try
        {
            AndroidJavaObject store = GetInstance();
            string json = store.Call<string>("loadJson");
            return string.IsNullOrEmpty(json) ? new AppSettings() : JsonUtility.FromJson<AppSettings>(json);
        }
        catch (Exception ex)
        {
            Debug.LogError($"[SecureStore] Load failed: {ex.GetType().Name}: {ex.Message}");
            return new AppSettings();
        }
    }
#else
  // Editor stub – Keystore does not exist in the Editor
  public static bool Save(AppSettings settings)
  {
    Debug.Log("NativeSecureStore.Save is Android-only; no-op in Editor.");
    OnSaved?.Invoke(settings);
    return true;
  }

  public static AppSettings Load()
  {
    return new AppSettings();
  }
#endif
}