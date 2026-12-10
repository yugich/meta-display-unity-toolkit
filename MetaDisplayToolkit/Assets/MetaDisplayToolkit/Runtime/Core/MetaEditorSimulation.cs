using System.Collections.Generic;
using System.Globalization;
using UnityEngine;

namespace MetaDisplay
{
    /// <summary>
    /// Outside Android there is no native bridge. So the flow can be tested in the Editor (Play Mode),
    /// this class answers calls as if a Meta Ray-Ban Display were connected:
    /// registration, session, display and screen sending. Camera/sensors only change state.
    /// Clicks are tested by clicking the screen mirror (GlassesScreen) or through the MetaDisplayManager.
    /// </summary>
    public static class MetaEditorSimulation
    {
        /// <summary>Turns the simulation on/off (the MetaDisplayManager controls this).</summary>
        public static bool Enabled = true;
        /// <summary>Starts as an app already registered in Meta AI (connects right away on Play).</summary>
        public static bool StartRegistered = true;

        /// <summary>Simulated Bluetooth speed for screens sent to the glasses (bytes/s, 0 = instant).</summary>
        public static float LinkBytesPerSecond;
        /// <summary>Simulated latency added to each screen sent to the glasses.</summary>
        public static float LinkLatencyMs;

        struct Delayed { public float Due; public string Type, Json; }
        static readonly List<Delayed> s_Delayed = new List<Delayed>();
        static float s_LinkFreeAt;
        static bool s_TickHooked;

        static bool s_Registered = true;
        static bool s_SessionStarted;
        static bool s_DisplayWanted;
        static bool s_KeepAlive;

        // Simulated background (SimulateBackground / SimulateForeground)
        static bool s_Background;
        static readonly List<KeyValuePair<string, string>> s_Held = new List<KeyValuePair<string, string>>();
        static bool s_AutopilotActive;
        static string s_AutopilotScreen, s_AutopilotAction;
        static int s_AutopilotHandled;
        static float s_AutopilotSince;
        static readonly List<KeyValuePair<string, string>> s_AutopilotPending = new List<KeyValuePair<string, string>>();

        /// <summary>The simulated app is in the background (Unity "paused": events wait for <see cref="SimulateForeground"/>).</summary>
        public static bool IsInBackground => s_Background;

        static string Q(string s) => "\"" + s + "\"";

        static void Emit(string type, string json = "{}")
        {
            // In the background Unity is paused on the phone: the events wait in the queue until the app returns.
            if (s_Background) s_Held.Add(new KeyValuePair<string, string>(type, json));
            else MetaDispatcher.Enqueue(type, json);
        }

        internal static void OnNativeCall(string cls, string method, object[] args)
        {
            if (!Application.isPlaying) return;
            if (!Enabled)
            {
                if (cls == "MDCore" && method == "initialize")
                    Debug.Log("[MetaDisplay] Not on Android and the simulation is off: nothing to do.");
                return;
            }

            switch (cls + "." + method)
            {
                case "MDCore.initialize":
                    Emit("initialized", "{\"sdkVersion\":\"1.0.1\",\"bridgeVersion\":\"editor\",\"devMode\":true,\"modules\":[\"core\",\"display\",\"camera\",\"inputs\",\"motion\",\"speech\",\"mockdevice\"]}");
                    Emit("registration", "{\"state\":" + Q(s_Registered ? "REGISTERED" : "AVAILABLE") + "}");
                    Emit("devices", "{\"ids\":[\"editor-glasses\"]}");
                    Emit("device", "{\"id\":\"editor-glasses\",\"name\":\"Simulated glasses (Editor)\",\"type\":\"META_RAYBAN_DISPLAY\",\"linkState\":\"CONNECTED\",\"compatibility\":\"COMPATIBLE\",\"firmware\":\"editor\",\"battery\":87,\"charging\":\"NOT_CHARGING\",\"don\":\"DONNED\",\"hinge\":\"OPEN\",\"thermal\":\"NONE\",\"displayCapable\":true}");
                    break;

                case "MDCore.startRegistration":
                    s_Registered = true;
                    Emit("registration", "{\"state\":\"REGISTERING\"}");
                    Emit("registration", "{\"state\":\"REGISTERED\"}");
                    break;

                case "MDCore.startUnregistration":
                    s_Registered = false;
                    Emit("registration", "{\"state\":\"AVAILABLE\"}");
                    break;

                case "MDCore.checkPermission":
                case "MDCore.requestPermission":
                {
                    var permission = args[args.Length - 1] as string;
                    Emit("permission", "{\"permission\":" + Q(permission) + ",\"status\":\"GRANTED\"}");
                    break;
                }

                case "MDCore.startSession":
                    if (!s_Registered)
                    {
                        Emit("session.error", "{\"error\":\"NO_ELIGIBLE_DEVICE\",\"message\":\"(Editor) Register the app before connecting\"}");
                        break;
                    }
                    if (s_SessionStarted) break;
                    s_SessionStarted = true;
                    Emit("session.state", "{\"state\":\"STARTING\"}");
                    Emit("session.state", "{\"state\":\"STARTED\"}");
                    if (s_KeepAlive) Emit("keepalive.state", "{\"state\":\"RUNNING\"}");
                    if (s_DisplayWanted) EmitDisplayStarted();
                    break;

                case "MDCore.stopSession":
                    s_SessionStarted = false;
                    Emit("display.state", "{\"state\":\"STOPPED\"}");
                    Emit("session.state", "{\"state\":\"STOPPED\"}");
                    ReleaseAutopilot(); // like the bridge: the report goes out when the session ends
                    if (s_KeepAlive) Emit("keepalive.state", "{\"state\":\"STOPPED\"}");
                    break;

                case "MDKeepAlive.configure":
                {
                    bool enabled = args.Length > 0 && args[0] is bool b && b;
                    if (enabled != s_KeepAlive && s_SessionStarted)
                        Emit("keepalive.state", enabled ? "{\"state\":\"RUNNING\"}" : "{\"state\":\"STOPPED\"}");
                    s_KeepAlive = enabled;
                    break;
                }

                case "MDDisplay.enable":
                    s_DisplayWanted = true;
                    if (s_SessionStarted) EmitDisplayStarted();
                    break;

                case "MDDisplay.disable":
                    s_DisplayWanted = false;
                    Emit("display.state", "{\"state\":\"STOPPED\"}");
                    break;

                case "MDDisplay.sendLayout":
                case "MDDisplay.playVideo":
                {
                    int id = args.Length > 1 && args[1] is int i ? i : 0;
                    var idJson = id.ToString(CultureInfo.InvariantCulture);
                    if (!s_SessionStarted || !s_DisplayWanted)
                    {
                        Emit("display.sendFailed", "{\"requestId\":" + idJson + ",\"error\":\"NOT_READY\",\"message\":\"(Editor) Display is not ready\"}");
                        break;
                    }
                    if (method == "sendLayout" && (LinkBytesPerSecond > 0 || LinkLatencyMs > 0))
                    {
                        int bytes = args.Length > 0 && args[0] is string layout ? layout.Length : 0;
                        float now = Time.realtimeSinceStartup;
                        float start = Mathf.Max(now, s_LinkFreeAt);
                        s_LinkFreeAt = start + (LinkBytesPerSecond > 0 ? bytes / LinkBytesPerSecond : 0f);
                        EmitLater(s_LinkFreeAt + LinkLatencyMs / 1000f, "display.sent", "{\"requestId\":" + idJson + "}");
                        break;
                    }
                    Emit("display.sent", "{\"requestId\":" + idJson + "}");
                    if (method == "playVideo") Emit("video.state", "{\"state\":\"PLAYING\"}");
                    break;
                }

                case "MDCamera.startStream":
                    Emit("camera.state", "{\"state\":\"STARTING\"}");
                    Emit("camera.error", "{\"error\":\"EDITOR\",\"message\":\"(Editor) The glasses camera only works on the device. Use MockDeviceKit on the phone.\"}");
                    break;

                case "MDCamera.stopStream":
                    Emit("camera.state", "{\"state\":\"STOPPED\"}");
                    break;

                case "MDMotion.start":
                    Emit("motion.state", "{\"state\":\"STARTED\"}");
                    break;
                case "MDMotion.stop":
                    Emit("motion.state", "{\"state\":\"STOPPED\"}");
                    break;
                case "MDInputs.start":
                    Emit("inputs.state", "{\"state\":\"ACTIVE\"}");
                    break;
                case "MDInputs.stop":
                    Emit("inputs.state", "{\"state\":\"INACTIVE\"}");
                    break;
                case "MDSpeech.start":
                    Emit("speech.state", "{\"state\":\"STARTED\"}");
                    break;
                case "MDSpeech.stop":
                    Emit("speech.state", "{\"state\":\"STOPPED\"}");
                    break;
                case "MDVoice.start":
                    Emit("voice.state", "{\"state\":\"STARTED\"}");
                    break;
                case "MDVoice.stop":
                    Emit("voice.state", "{\"state\":\"STOPPED\"}");
                    break;
            }
        }

        static void EmitLater(float due, string type, string json)
        {
            if (!s_TickHooked)
            {
                s_TickHooked = true;
                MetaDispatcher.Tick += FlushDelayed;
            }
            s_Delayed.Add(new Delayed { Due = due, Type = type, Json = json });
        }

        static void FlushDelayed()
        {
            if (s_Delayed.Count == 0) return;
            float now = Time.realtimeSinceStartup;
            for (int i = 0; i < s_Delayed.Count; i++)
            {
                if (s_Delayed[i].Due > now) continue;
                Emit(s_Delayed[i].Type, s_Delayed[i].Json);
                s_Delayed.RemoveAt(i--);
            }
        }

        static void EmitDisplayStarted()
        {
            Emit("display.state", "{\"state\":\"STARTING\"}");
            Emit("display.state", "{\"state\":\"STARTED\"}");
        }

        /// <summary>Simulates speech on the glasses (Editor).</summary>
        public static void SimulateTranscription(string text, bool isFinal = true) =>
            Emit("speech.transcription", "{\"text\":" + JsonString(text) + ",\"isFinal\":" + (isFinal ? "true" : "false") + ",\"confidence\":0.9}");

        /// <summary>Simulates a glasses input (Editor). kind: NAV, SELECT, BACK, CAPTURE...</summary>
        public static void SimulateInput(InputKind kind, NavDirection direction = NavDirection.Down) =>
            Emit("input", "{\"kind\":" + Q(MetaEnum.ToSdk(kind)) + ",\"direction\":" + Q(MetaEnum.ToSdk(direction)) + ",\"source\":\"CAPTOUCH\"}");

        static string JsonString(string s) => "\"" + (s ?? "").Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";

        // ───────────── simulated background ─────────────

        /// <summary>
        /// Simulates the phone screen turning off / the app going to the background (Editor). Bridge events wait for
        /// <see cref="SimulateForeground"/>; with <see cref="MetaAutopilot"/> on, taps from
        /// <see cref="SimulateGlassesTap"/> are handled as the bridge would (navigation, 3D actions, kept taps).
        /// </summary>
        public static void SimulateBackground()
        {
            if (s_Background) return;
            MetaAutopilot.OnApplicationPause(true); // what MetaDispatcher does when Unity pauses on the phone
            s_Background = true;
            s_AutopilotActive = MetaAutopilot.Enabled && s_SessionStarted;
            if (!s_AutopilotActive) return;
            s_AutopilotScreen = MetaAutopilot.CurrentScreen;
            s_AutopilotAction = MetaAutopilot.CurrentAction;
            s_AutopilotHandled = 0;
            s_AutopilotPending.Clear();
            s_AutopilotSince = Time.realtimeSinceStartup;
            Emit("autopilot.engaged", "{\"screen\":" + JsonString(s_AutopilotScreen) + ",\"action\":" + JsonString(s_AutopilotAction) + "}");
        }

        /// <summary>A tap on a glasses element (click id "c0", "c1"...), in the foreground or in the simulated background.</summary>
        public static void SimulateGlassesTap(string clickId)
        {
            if (!s_AutopilotActive)
            {
                Emit("display.click", "{\"id\":" + JsonString(clickId) + "}");
                return;
            }
            var exported = MetaAutopilot.Exported;
            if (s_AutopilotScreen != null && exported.TryGetValue(s_AutopilotScreen, out var screen) && screen.Clicks.TryGetValue(clickId, out var spec))
            {
                if (spec.StartsWith(MetaAutopilot.ScreenPrefix, System.StringComparison.Ordinal))
                {
                    var target = spec.Substring(MetaAutopilot.ScreenPrefix.Length);
                    if (exported.ContainsKey(target))
                    {
                        s_AutopilotScreen = target;
                        s_AutopilotAction = null;
                        s_AutopilotHandled++;
                        return;
                    }
                }
                else if (spec.StartsWith(MetaAutopilot.PlayPrefix, System.StringComparison.Ordinal))
                {
                    var action = spec.Substring(MetaAutopilot.PlayPrefix.Length);
                    foreach (var a in screen.Actions)
                        if (a.Name == action && (a.Frames.Count > 0 || !string.IsNullOrEmpty(a.Url)))
                        {
                            s_AutopilotAction = action;
                            s_AutopilotHandled++;
                            return;
                        }
                }
            }
            s_AutopilotPending.Add(new KeyValuePair<string, string>(s_AutopilotScreen ?? "", clickId));
        }

        /// <summary>The app returns: the held events arrive and, with the autopilot, Unity takes the glasses back.</summary>
        public static void SimulateForeground()
        {
            if (!s_Background) return;
            s_Background = false;
            ReleaseAutopilot();
            foreach (var e in s_Held) MetaDispatcher.Enqueue(e.Key, e.Value);
            s_Held.Clear();
            MetaAutopilot.OnApplicationPause(false);
        }

        static void ReleaseAutopilot()
        {
            if (s_AutopilotActive)
            {
                s_AutopilotActive = false;
                // The bridge changes the display when it navigates, shows the notice or plays baked frames.
                bool changed = s_AutopilotHandled > 0 || s_AutopilotPending.Count > 0 ||
                               s_AutopilotScreen != null && MetaAutopilot.Exported.TryGetValue(s_AutopilotScreen, out var screen) && screen.Kind == "frames";
                var pending = new System.Text.StringBuilder("[");
                for (int i = 0; i < s_AutopilotPending.Count; i++)
                {
                    if (i > 0) pending.Append(',');
                    pending.Append("{\"screen\":").Append(JsonString(s_AutopilotPending[i].Key)).Append(",\"id\":").Append(JsonString(s_AutopilotPending[i].Value)).Append('}');
                }
                pending.Append(']');
                float seconds = Time.realtimeSinceStartup - s_AutopilotSince;
                s_Held.Add(new KeyValuePair<string, string>("autopilot.released",
                    "{\"screen\":" + JsonString(s_AutopilotScreen) + ",\"action\":" + JsonString(s_AutopilotAction) +
                    ",\"handled\":" + s_AutopilotHandled.ToString(CultureInfo.InvariantCulture) + ",\"pending\":" + pending +
                    ",\"changed\":" + (changed ? "true" : "false") +
                    ",\"seconds\":" + seconds.ToString("0.###", CultureInfo.InvariantCulture) + "}"));
            }
        }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        static void ResetStatics()
        {
            s_Registered = StartRegistered;
            s_SessionStarted = false;
            s_DisplayWanted = false;
            s_KeepAlive = false;
            s_Background = false;
            s_Held.Clear();
            s_AutopilotActive = false;
            s_AutopilotScreen = s_AutopilotAction = null;
            s_AutopilotHandled = 0;
            s_AutopilotPending.Clear();
            Enabled = true;
            LinkBytesPerSecond = 0;
            LinkLatencyMs = 0;
            s_Delayed.Clear();
            s_LinkFreeAt = 0;
            if (s_TickHooked) MetaDispatcher.Tick -= FlushDelayed;
            s_TickHooked = false;
        }
    }
}
