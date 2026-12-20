# Immich-VR

A Meta Quest 3 app for browsing a self-hosted [Immich](https://immich.app) photo library in mixed reality, with visionOS-style floating windows, voice search, 3D "spatial" photos and a 360° photo viewer.

Built in Unity 6 by **Jayden Scarpa**.

---

## Features

- **Floating windows.** Grab the bar under a window to move it; it turns and tilts to face you as it moves, and the corner handle resizes it. Scrolling is measured as an angle, so it feels the same at any distance or window size.
- **Gallery.** The whole library, newest first, in a recycling grid that keeps memory use flat on large libraries (LRU thumbnail cache, WebP decoding). Photos and videos open in a floating viewer.
- **Voice search.** Say something like "videos of Sarah in Lisbon last summer". Speech is transcribed with Whisper, then an LLM turns the sentence into structured filters for Immich's smart or metadata search (both run on Groq). The filters used appear as pills above the window; press a pill's X to remove that filter.
- **Spatial photos.** Any normal photo can become 3D: an on-device depth model (Depth Anything V2 Small, run with Unity Inference Engine) displaces a mesh, with a blurred colour surround. Pinch with both hands and pull apart to expand it into an immersive view.
- **360° photos.** 360 cameras are detected automatically. Panoramas are shown through the window like a portal; drag to spin, or open them out into a full sphere around you.
- **Secure settings.** The Immich URL and API keys are entered in the app and stored encrypted on the headset (AES-256-GCM, key held in the Android Keystore). They are never in the project.
- **Privacy.** Depth is worked out on the headset, and photos only ever travel between the headset and your own Immich server. Voice search uses two cloud models on Groq: Whisper turns the recording of your search into text, and an LLM turns that text into search filters. Neither sees your photos or their metadata, only what you said (and today's date, to work out phrases like "last summer").

## Tech

| Area | Used |
| --- | --- |
| Engine | Unity 6 (6000.5.8f1), Universal Render Pipeline |
| XR | Meta XR SDK (Interaction SDK, Passthrough, OVROverlayCanvas), OpenXR |
| AI | Unity Inference Engine (on-device depth model); Groq API: Whisper large v3 for speech to text (through Meta's AI Building Blocks) and `openai/gpt-oss-120b` for turning speech into search filters |
| Backend | Immich REST API |
| UI | JetStyle Vision UI kit, TextMesh Pro |
| Native | Android plugin in Java (Tink) for encrypted settings |

## How the code is organised

All of the app's own code is in [`Assets/Scripts`](Assets/Scripts), plus the shaders in [`Assets/Resources/SpatialShaders`](Assets/Resources/SpatialShaders).

| Folder | What it does | Key files |
| --- | --- | --- |
| [`Core`](Assets/Scripts/Core) | App-wide services: Immich and Groq connections, encrypted settings | `ImmichManager`, `GroqManager`, `NativeSecureStore` |
| [`Immich`](Assets/Scripts/Immich) | The only code that talks to Immich over HTTP, plus the paged data sources the grids display | `ImmichApiClient`, `ChronologicalAssetSource`, `SearchAssetSource` |
| [`Gallery`](Assets/Scripts/Gallery) | Recycling grid, thumbnails, photo viewer, depth model and spatial photo rendering | `RecyclableGridView`, `ThumbnailCache`, `PhotoViewerController`, `DepthModelRunner`, `SpatialImmersionController` |
| [`Search`](Assets/Scripts/Search) | Voice capture, LLM intent parsing, search pills | `VoiceSearchController`, `GroqIntentClient`, `SearchPillsView` |
| [`Pano360`](Assets/Scripts/Pano360) | 360 camera detection and the panorama portal/sphere renderer | `Pano360Cameras`, `PanoramaRenderer`, `Pano360ViewController` |
| [`Interaction`](Assets/Scripts/Interaction) | Window moving and resizing, two-hand pinch gesture. `WindowGrabMover` and `ISDKResizer` are adapted from the Vision UI kit's `Grabber` and `Resizer`, rewritten for Meta's Interaction SDK | `WindowGrabMover`, `ISDKResizer`, `TwoHandPinchGesture` |
| [`Settings`](Assets/Scripts/Settings) | The Settings screen | `SettingsController` |

## Running it

### Pre-built APK file

- To try the app without Unity, download the APK from [Releases](https://github.com/spider05cyber/Immich-VR/releases/latest) and sideload it onto a Quest 3 with developer mode on (for example with Meta Quest Developer Hub or SideQuest).

### You will need

- Unity **6000.5.8f1** (other Unity 6 versions may work), with Android Build Support
- A Meta Quest 3 with developer mode on
- An [Immich](https://immich.app) server the headset can reach, and an Immich API key (Immich: Account Settings > API Keys)
- A [Groq](https://console.groq.com) API key, for voice search

### Setup

1. Clone the repo:
   ```bash
   git clone https://github.com/spider05cyber/Immich-VR.git
   ```
2. **Depth model** (needed only for spatial photos): download `model.onnx` from the [latest release](https://github.com/spider05cyber/Immich-VR/releases/latest) and put it in `Assets/Models/`. The scene finds it automatically.
3. Open the project in Unity Hub. The first open takes a while: Unity downloads the packages and rebuilds its cache.
4. Open `Assets/Scenes/SampleScene.unity`.
5. **File > Build Profiles**, choose Android (choose **Switch Platform** if asked), connect the headset and choose **Build and Run**.
6. In the app, open **Settings**, enter your Immich server URL, Immich API key and Groq API key, then press **Save** and **Test**.

Settings can't be saved in the Unity editor (the secure store only exists on Android), so for editor testing enter them each time you press Play.

## Credits

- [Vision UI](https://github.com/jetstyle/Apple-Vision-Pro-UI-Kit) by JetStyle, MIT License. Sample sprites, prefabs and fonts from the kit are included in `Assets/Samples`.
- [Depth Anything V2 Small](https://github.com/DepthAnything/Depth-Anything-V2), Apache License 2.0 (distributed separately in the release).
- [Inter](https://rsms.me/inter/) typeface, SIL Open Font License.
- [unity.webp](https://github.com/netpyoung/unity.webp) by netpyoung, for WebP thumbnails.
- [Meta XR SDK](https://developers.meta.com/horizon/downloads/package/meta-xr-sdk-all-in-one-upm/) and Unity packages, installed through the Package Manager under their own licences.
- Not affiliated with Immich.

## Licence

The code in `Assets/Scripts` and `Assets/Resources/SpatialShaders` is released under the [MIT License](LICENSE). Third-party assets keep their own licences, listed above.
