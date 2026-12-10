# Meta Display Toolkit for Unity

Toolkit for building Unity (Android) apps that use the **Meta Ray-Ban Display** and other Meta glasses through the
**Meta Wearables Device Access Toolkit (DAT) 1.0.1**. It covers:

| Feature | C# class | Notes |
|---|---|---|
| Meta AI registration, devices, permissions, updates | `MetaWearables` | |
| Session with the glasses | `MetaWearables.StartSession` / `StopSession` | |
| **Display**: screens, clicks, images, icons, video | `MetaGlassesDisplay`, `Glasses`, `GlassesScreen` | 600×600 |
| **Glasses UI drawn on the Canvas** | `GlassesScreen` + `Glasses*` components | automatic conversion |
| **3D objects and avatars on the glasses** | `Glasses3DView`, `Glasses3DInteraction`, `GlassesWebAppLink` | 4 strategies, see section 5 |
| **Phone screen off / app in the background** | `MetaKeepAlive`, `MetaAutopilot` | see section 6 |
| Camera (video → `RenderTexture`, photos, audio) | `MetaCamera` | audio and HQ photo are experimental |
| IMU of the glasses and the Neural Band | `MetaMotion` | experimental |
| Inputs (navigation, select, back, capture, drag) | `MetaInputs` | experimental |
| Speech recognition on the glasses | `MetaSpeech` | experimental |
| "Hey Meta, start {app}" | `MetaVoiceInvocations` | experimental |
| Simulated glasses (no hardware) + display preview | `MetaMockDevice` | |
| Editor simulation (Play Mode) | automatic | |

> "Experimental" = works in **Developer Mode** and beta channels, but cannot ship to production yet (Meta's rule).

---

## 1. Quick start (5 minutes)

1. **Requirements:** Unity **6.0.45+ or 6.3 LTS+** with Android Build Support; glasses firmware V128+; Meta AI app V292+;
   **Developer Mode** on and the **Device Access Toolkit installed on the glasses** (Meta AI → Settings → App Info → tap the version 5× → Install, while wearing the glasses).
2. Import the package: **Assets → Import Package → Custom Package… → `MetaDisplayToolkit.unitypackage`**.
3. Open **Meta Display → Project Setup** and click **Fix all**
   (Android, uGUI/TextMeshPro, API 31/35+, IL2CPP ARM64, Internet).
4. **Meta Display → Create Sample Scene**. Press **Play**: the Editor simulates the glasses and you can navigate the
   screens by clicking the mirror in the middle of the screen.
5. **File → Build Profiles → Android → Build And Run**. On the phone, use the **Meta Display** panel:
   *1. Register in Meta AI* → *2. Connect to the glasses*. The "Home" screen appears on the glasses.

There is no need to edit `AndroidManifest.xml` or `mainTemplate.gradle`: `MetaDisplayGradlePostProcessor` adds the
Maven Central dependencies, permissions, `APPLICATION_ID`/`CLIENT_TOKEN` and the Meta AI callback scheme.

---

## 2. What goes to the glasses and what stays on the phone

- **Phone:** any regular Unity Canvas.
- **Glasses:** objects with the **`GlassesScreen`** component (a 600×600 area). Each screen has a
  **Phone visibility** option:
  - *Glasses only*: hidden on the phone;
  - *Glasses + mirror on the phone*: the current screen appears centered on the phone (great for debugging);
  - *Glasses + thumbnail*: appears small in a corner.
- In the **`MetaDisplayManager`** Inspector, the **UI map** section lists every Canvas in the scene and lets you switch
  its destination (Phone ↔ Glasses) with one click.
- An object with **`GlassesIgnore`** only appears on the phone, even inside a glasses screen.

## 3. Drawing the glasses UI on the Canvas

Use **GameObject → Meta Display →** *Glasses Screen, Container (Column/Row/Card), Text (Heading/Body/Caption),
Button, Button Group, Image, Icon*. The Canvas is the **preview**: the `Glasses*` components adjust layout, colors
and sizes so it looks like the glasses.

| On the Canvas | On the glasses |
|---|---|
| `GlassesFlexBox` or Horizontal/Vertical/Grid **LayoutGroup** | `flexBox` (direction, gap, padding, alignments, *Card* background, click) |
| `GlassesText`, **TextMeshPro** or **Text** | `text` (Heading/Body/Meta; primary/secondary color) |
| `GlassesButton` or **Button** | `button` (style, icon, primary action, **Navigate To** another screen) |
| `GlassesImage`, **RawImage** or **Image** with a sprite | `image` (texture sent as PNG once, or an HTTPS URL) |
| `GlassesIcon` | one of the 116 native icons (`GlassesIconName`) |
| `GlassesButtonGroup` | `buttonGroup` |

Tips:
- **Black = transparent** on the glasses. The screen's black background is only for the preview.
- Content is converted **when it is sent**. With *Auto Refresh* on, changing a text re-sends the screen.
- Toggle, Slider, InputField and Dropdown do not exist on the glasses (the Inspector warns you).
- The `GlassesScreen` Inspector shows **the JSON sent** and the validation warnings.
- No-code navigation: on `GlassesButton`, set **Navigate To** to another `GlassesScreen`.

## 4. From code

```csharp
using MetaDisplay;

MetaGlassesDisplay.Show(
    Glasses.Column(gap: 12, padding: 24).Add(
        Glasses.Row(gap: 12).Add(Glasses.Icon(GlassesIconName.SmartGlasses), Glasses.Heading("Hello!")),
        Glasses.Card().Add(Glasses.Text("Body text"), Glasses.Meta("caption")),
        Glasses.Image(myTexture),
        Glasses.ButtonGroup(
            Glasses.Button("OK", () => Debug.Log("tap"), icon: GlassesIconName.Checkmark, primary: true),
            Glasses.Button("Cancel", null, GlassesButtonStyle.Secondary))));

GlassesScreen.Find("home").Show();            // screen drawn on the Canvas
MetaGlassesDisplay.PlayVideo("https://.../clip.mp4");

MetaCamera.Start(CameraQuality.Low, CameraFps.Fps15);
rawImage.texture = MetaCamera.Texture;        // RenderTexture updated every frame
MetaCamera.CapturePhoto(tex => photo = tex);

MetaMotion.SampleReceived += s => Debug.Log(s.Orientation);
MetaInputs.InputReceived += e => Debug.Log(e);
MetaSpeech.FinalTranscription += text => Debug.Log(text);
```

See `Samples/MetaDisplayCodeSample.cs` for a complete code-only example.

## 5. 3D objects and avatars

The glasses have no 3D API: DAT only shows screens (text, images, buttons, video). The toolkit offers every way to put
a 3D object there. Pick the **Strategy** on the `Glasses3DView`, or switch it at runtime in the phone panel's
**3D** tab and compare the metrics (frames per second, latency, KB per frame).

| Strategy | How it works | Interactive | Motion | Needs |
|---|---|---|---|---|
| **Live frames** | A Unity camera renders the object; each frame is sent as a JPEG | Fully | Few frames per second (each frame is a whole image over Bluetooth) | Nothing |
| **Baked frames** | Each action is pre-rendered into a few JPEG frames, played as a flipbook | Actions | Same link as live frames, no render cost on the phone | Nothing |
| **Video clips** | Each action is an MP4 played by the glasses' video player | Actions | Smooth | HTTPS hosting |
| **Web App** | Three.js renders the object **on the glasses**; Unity sends commands through a relay | Fully | Smooth, real time | HTTPS hosting; relay and GLB optional |

**Tested on real glasses:** live frames work, at a low frame rate. Baked frames, video clips and the Web App have not
been tested on hardware yet.

Every strategy accepts the same calls, so you can change strategy without changing your code:

```csharp
var view = FindAnyObjectByType<Glasses3DView>();
view.Play("wave");                  // the phone object, the flipbook, the MP4 clip or the Web App
view.PlayFor("talk", 2f);           // looping action for a while, then back to idle
view.Say("Hi!", 4f);                // text below the object (or in the Web App)
view.Rotate(30);                    // live frames and Web App
view.SetStrategy(Glasses3DStrategy.WebApp);
view.MetricsChanged += m => Debug.Log(m);
```

**Try it:** **Meta Display → 3D → Create Avatar Sample Scene** and press Play. The scene has a procedural robot
(`SampleAvatar`), the `Glasses3DView`, `Glasses3DInteraction` (swipe = rotate, tap = wave, speech = chat),
`SampleAvatarChat` (replies to "hello", "dance", "spin"...) and a `GlassesWebAppLink`.

**Your avatar:** select it and use **GameObject → Meta Display → Glasses 3D View**. List its actions under
*Actions (poses)*: each one is an Animator state, an `AnimationClip` (Generic/Legacy), or comes from a component that
implements `IGlasses3DPoseSource` (add `IGlasses3DLookTarget` to follow the wearer's head). Light it **from the
front** with **bright colors**: black and dark tones are transparent on the glasses.

### Live and baked frames

- Smaller **resolution** and lower **JPEG quality** = more frames per second. 200–300 px is a good start.
- *Only when the image changes* skips identical frames; *Max in flight* = 1 always sends the newest frame, no queue.
- **Direct JPEG** (recommended) sends your JPEG as a `data:` URI, encoded once. **SDK bitmap** hands a bitmap to the
  SDK, which re-encodes it (JPEG quality 85). Both are available so you can compare them on your glasses.
- Baked frames are picked by time: on a slow link, frames are skipped instead of slowing the animation down.
- **Buttons** below the object can be tapped on the glasses; the **caption** shows `Say()` texts.
- In Play Mode, *Simulated link (KB/s)* and *Simulated latency* in the Inspector give a feel of the frame rate before
  testing on the glasses.

### Video clips

In Play Mode, use **Record MP4 clips** in the Inspector (or **Meta Display → 3D → Record MP4 Clips**): one
`<action>.mp4` per action, 264×264 by default, H.264 with the index at the start ("fast start"). Upload the folder to
any HTTPS host and set **Video base URL**. Video takes the whole screen (no buttons or caption), and looping actions
restart when the clip ends, with a short gap. MP4 recording needs the Windows or macOS Editor.

### Web App (Three.js on the glasses)

**Meta Display → 3D → Export Web App** writes `index.html`, `app.js`, `config.js`, a `relay/` folder and a README:

1. Host the folder on HTTPS (GitHub Pages, Vercel, Netlify...). In the Meta AI app: **App Settings → Apps →
   Web Apps → Connect Web App** with the URL. The Web App appears in the glasses app grid.
2. Without a model it shows the same robot. With your avatar as **GLB with animations** (UnityGLTF or Blender), the
   animations are matched to actions by name. If UnityGLTF is installed, the exporter exports the target itself.
3. On the glasses: Left/Right rotate, Up/Down choose an action, Select plays it, and turning the head makes the avatar
   look at the wearer. Voice: the page registers WebMCP tools (`avatar_play_action`, `avatar_say`) for Meta AI.
4. To drive it from Unity, deploy `relay/` (Node.js, `wss://`) and set the same URL and room in `config.js` and in
   `GlassesWebAppLink`. `Play`, `Say`, `Rotate` and `Look` then reach the page, and actions chosen on the glasses come
   back to Unity (`onAction`). The relay forwards anything in a room: use an unguessable room name.

## 6. Phone screen off and app in the background

On Android, Unity stops running when the phone screen turns off or another app comes to the front. Two options in the
**`MetaDisplayManager`** Inspector (section *Phone screen off / app in the background*) keep the glasses working:

| Option | What it does | C# |
|---|---|---|
| **Keep alive (stay connected)** | While a session is on, a foreground service (type `connectedDevice`) keeps the app process and the connection to the glasses alive. It shows a notification with a **Disconnect** button. *Keep the CPU awake* adds a partial wake lock. | `MetaKeepAlive` |
| **Autopilot (glasses keep working)** | While Unity is paused, the Kotlin bridge drives the glasses on its own with a copy of the screens that Unity exported. | `MetaAutopilot` |

With **Keep alive only**, the session stays open and the glasses keep showing the last screen. Taps wait in a queue and
Unity runs them when the app returns.

With the **autopilot** too, the bridge takes over 0.6 s after the app leaves the screen. It handles what was set up in
the Inspector, without C#:

- **Navigate To** on a `GlassesButton` or a clickable `GlassesFlexBox`: shows the target screen.
- **Video screens**: play, then go to *Next screen when the video ends*.
- **`Glasses3DView` buttons with an action**: play the baked frames (*Live frames* and *Baked frames* strategies) or
  the MP4 clip of the action (*Video clips*). Live frames need Unity, so with the autopilot on the view bakes every pose
  once (`bakeForBackground`, on by default). One-shot actions return to idle, and loops rest after *Rest animations
  after (s)* without taps. The *Web App* strategy runs on the glasses by itself and needs none of this.
- **Screens built in code**: register them with `MetaAutopilot.RegisterScreen("settings", BuildSettings)`, show them with
  `MetaAutopilot.ShowScreen("settings")`, and give a button a background action:

```csharp
var settings = Glasses.Button("Settings", OpenSettings);
settings.BackgroundAction = MetaAutopilot.ScreenPrefix + "settings"; // "play:wave" plays an action of a 3D view
```

Some things wait for the app: `onClick` listeners, any other C# code, and live content such as counters, live frames
and the camera. A tap on such a button shows a notice on the glasses (*Notice on the glasses* and *Notice button*).
When the app returns, Unity shows the screen and action the bridge left on the glasses. Then *Taps that need the app*
(`MetaAutopilot.PendingClicks`) decides what happens to the taps that waited: discard them, run the last one, or run
them all. `MetaAutopilot.Released` reports the time in the background, the taps the bridge handled and the taps that
waited.

```csharp
MetaAutopilot.Released += report => Debug.Log(report); // "Autopilot: 312 s in the background, 4 taps handled..."
```

Screens are exported again when the app goes to the background, so the bridge has their latest content. Images that
come from a `Texture` are taken from the last time Unity sent them. After changing a screen that is not on the glasses,
`MetaAutopilot.Sync()` exports it again.

**Build.** *Project Setup → Keep-alive service* (on by default) declares the service and the `FOREGROUND_SERVICE`,
`FOREGROUND_SERVICE_CONNECTED_DEVICE`, `WAKE_LOCK` and `POST_NOTIFICATIONS` permissions. On Android 13+ the app asks
for the notification permission when the session starts. Without it the service still runs, but the notification
is hidden. On **Google Play**, declare the `connectedDevice` foreground service in the Play Console (App content →
Foreground service permissions).

**Testing in the Editor.** In Play Mode the `MetaDisplayManager` Inspector has *Simulate background* and *Back to the
app* buttons. In code, use `MetaEditorSimulation.SimulateBackground()`, then `SimulateGlassesTap("c0")`, then
`SimulateForeground()`.

**Limits.**
- Android starts the service only while the app is on screen. It starts when the session starts from the app, or
  when *Keep alive* is turned on with the app open and a session already on.
- Swiping the app away from the recent apps list ends the session and the service.
- Some phones (Samsung, Xiaomi...) stop apps in the background to save battery. If the glasses disconnect after a few
  minutes with the screen off, set the app's battery usage to *Unrestricted*.
- The wake lock costs battery while connected. Without it (*Keep the CPU awake* off), the phone may sleep between
  taps and animations played by the bridge may stall.
- Tap-and-hold on the glasses, or Back on the root screen, still ends the session.

## 7. Testing without the glasses

- **Editor (Play Mode):** automatic simulation of registration → session → display. Click the screen mirror to test the buttons.
  `MetaEditorSimulation.SimulateInput(...)` and `SimulateTranscription(...)` simulate gestures and speech.
- **Phone, no glasses:** check *Simulated glasses on the phone* on the `MetaDisplayManager` (or use the panel's *Mock* tab).
  MockDeviceKit draws the **simulated display on top of the app** and lets you inject inputs, speech and "Hey Meta".
  *Preview in the PC's Chrome*: *Preview in the PC's Chrome* button → `adb forward tcp:9000 tcp:9000` → open `http://127.0.0.1:9000/`.

## 8. Hardware/SDK limitations

- 600×600 screen. Each send replaces the whole screen (there are no partial updates).
- Everything goes over Bluetooth: large and many images make sending slow.
- The display dims after 20 s and sleeps after 25 s without interaction (the session stays alive).
- A two-finger Back on the temple, on the root screen, **ends the session**.
- Video: MP4 over HTTPS only, up to 400 px per side and 70,000 px total.
- The Unity 3D scene is **not** mirrored automatically. Section 5 shows the four ways to show a 3D object.
- Unity pauses when the phone screen turns off or the app leaves the screen. Section 6 explains how to keep the
  glasses working.

## 9. Troubleshooting

| Symptom | Fix |
|---|---|
| `NO_ELIGIBLE_DEVICE` when connecting | Glasses off, not being worn, or without a display. Check in Meta AI. |
| `DAT_APP_ON_THE_GLASSES_UPDATE_REQUIRED` | *Update the DAT app on the glasses* button on the panel (or `MetaWearables.OpenGlassesAppUpdate()`). |
| `CAPABILITY_DENIED` | Developer Mode off or DAT not installed on the glasses; experimental features must be enabled in the Wearables Developer Center for production builds. |
| Registration does not return to the app | Check the *Callback scheme* in Project Setup (the build injects the intent-filter). |
| Camera colors swapped | `MetaCamera.LayoutOverride = YuvLayout.NV21` (or the button on the panel). |
| Video does not come back after stopping | Check the panel log: if it says *Permission Camera: Denied*, the user picked "Allow once" in Meta AI (each start asks again). If the camera sends no frames within 12 s, the toolkit restarts the stream once on its own. |
| HQ photo is slow | The photo comes over Bluetooth: at full resolution (~1.6 MB) it takes ~1 min, plus a few seconds of HEIC → JPEG conversion. The video pauses during the capture and comes back on its own. Use `PhotoResolution.Medium` for tests. |
| "Start" during an HQ photo | The request is queued and the video starts when the photo is done. |
| Gradle error `minCompileSdk 35` / AGP | Old Unity. Use 6.0.45+ or 6.3+ and Target API ≥ 35. |
| `ClassNotFoundException com.metadisplay.bridge` | `MetaDisplayBridge.aar` must have the Android platform enabled. |
| 3D object invisible or faint on the glasses | Dark colors are transparent: light it from the front, use bright materials, keep the background black. |
| Live frames are slow | Lower the resolution (200 px) and the JPEG quality (30–50), use *Only when the image changes*, compare *Direct JPEG* and *SDK bitmap*, or move to Video clips or the Web App. |
| Glasses disconnect when the phone screen turns off | Turn on *Keep alive* on the `MetaDisplayManager` before connecting and check that its notification appears. If it still drops after a few minutes, set the app's battery usage to *Unrestricted*. |
| Glasses stop reacting with the app in the background | Turn on the *Autopilot*. Buttons that only have `onClick` listeners need the app: add *Navigate To* or a `BackgroundAction`. |
| Web App shows nothing | Open it in desktop Chrome first (`npx serve` in the folder) and check the console. It must be served over HTTPS, with `.js` files as JavaScript. |

Logs on the PC: `adb logcat -s MetaDisplayUnity Unity DAT:*`
(Android drops old logs of "chatty" apps; to investigate something that already happened, enlarge the buffer before testing with `adb logcat -G 16M`).

## 10. Structure

```
MetaDisplayToolkit/
├─ Plugins/Android/MetaDisplayBridge.aar   Kotlin bridge (source in android-bridge/)
├─ Runtime/Core          MetaWearables, events, Editor simulation
├─ Runtime/Display       GlassesNode (UI model), MetaGlassesDisplay, icons
├─ Runtime/Canvas        GlassesScreen, Glasses* components, Canvas → glasses converter
├─ Runtime/Capabilities  camera, IMU, inputs, speech, voice, MockDevice
├─ Runtime/ThreeD        Glasses3DView (4 strategies), Glasses3DInteraction, GlassesWebAppLink
├─ Runtime/Background    MetaKeepAlive (foreground service), MetaAutopilot (glasses without Unity)
├─ Runtime/Components    MetaDisplayManager, debug panel, samples (counter, robot avatar, avatar chat)
├─ Resources/MetaDisplay YUV → RGB camera shader
├─ Editor                Setup, Gradle post-processor, menus, inspectors, MP4 recorder, Web App exporter
├─ Editor/WebAppTemplate Three.js Web App and relay templates
└─ Samples               code-only example
```

Project settings live in `ProjectSettings/MetaDisplaySettings.json` (credentials, modules included in the APK, SDK version).
For production: replace `Application ID`/`Client Token` (Wearables Developer Center) and uncheck *Mock Device*.
