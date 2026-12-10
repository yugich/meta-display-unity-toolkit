using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using UnityEngine;

namespace MetaDisplay
{
    /// <summary>
    /// Keeps the glasses interactive while Unity is paused (phone screen off or app in the background).
    /// Unity prepares a package ahead of time and the Android bridge runs it on its own:
    /// <list type="bullet">
    /// <item>glasses screens (<c>GlassesScreen</c> and screens registered with <see cref="RegisterScreen"/>) and the
    /// navigation of their buttons (<c>Navigate To</c>, <see cref="ButtonNode.BackgroundAction"/>);</item>
    /// <item>video screens and the screen that follows them;</item>
    /// <item><see cref="Glasses3DView"/>: baked frames per action (a Live frames view uses its baked frames) or the MP4
    /// clips, including the action buttons on the glasses.</item>
    /// </list>
    /// Taps that need C# (UnityEvents, code callbacks) cannot run while Unity is paused: they are kept and handled
    /// when the app returns according to <see cref="PendingClicks"/>. Needs <see cref="MetaKeepAlive"/>, otherwise
    /// Android may freeze the app in the background.
    /// </summary>
    public static class MetaAutopilot
    {
        public enum PendingClickPolicy
        {
            [InspectorName("Discard them")] Discard,
            [InspectorName("Run the last one when the app returns")] RunLast,
            [InspectorName("Run all when the app returns")] RunAll,
        }

        public const string DefaultNotice = "Open the app on your phone to use this.";
        public const string DefaultNoticeBack = "Back";

        /// <summary>Background action prefix: shows a screen ("screen:home").</summary>
        public const string ScreenPrefix = "screen:";
        /// <summary>Background action prefix: plays an action of the 3D view ("play:wave").</summary>
        public const string PlayPrefix = "play:";

        public static bool Enabled { get; private set; }
        /// <summary>True between <see cref="Engaged"/> and <see cref="Released"/> (seen only once the app runs again).</summary>
        public static bool IsActive { get; private set; }
        /// <summary>What happens to taps that needed C# while the bridge drove the glasses.</summary>
        public static PendingClickPolicy PendingClicks { get; set; } = PendingClickPolicy.Discard;
        /// <summary>Screen key and action currently on the glasses, as far as Unity knows (null = content from code).</summary>
        public static string CurrentScreen { get; private set; }
        public static string CurrentAction { get; private set; }
        /// <summary>Last package sent to the bridge (debugging).</summary>
        public static string LastPackageJson { get; private set; }
        public static MetaAutopilotReport LastReport { get; private set; }

        /// <summary>The bridge took over the glasses (raised when the app runs again).</summary>
        public static event Action Engaged;
        /// <summary>The app is back: Unity drives the glasses again.</summary>
        public static event Action<MetaAutopilotReport> Released;

        // ───────────── registry ─────────────

        /// <summary>Something the bridge can show on its own.</summary>
        internal interface IScreen
        {
            string AutopilotKey { get; }
            /// <summary>What to export, or null when it cannot run without Unity.</summary>
            Export ExportAutopilot(bool dryRun);
            /// <summary>Click id → callback, as Unity builds them now (for the taps kept in the background).</summary>
            Dictionary<string, Action> AutopilotClicks();
            /// <summary>
            /// Unity drives the glasses again. <paramref name="resend"/>: the bridge changed what the glasses show (and
            /// the display is ready), so it must be shown again; otherwise the glasses still show what Unity sent.
            /// </summary>
            void RestoreAfterAutopilot(string action, bool resend);
        }

        internal sealed class Export
        {
            /// <summary>layout, video, frames or clips.</summary>
            public string Kind;
            public string LayoutJson;
            public Dictionary<string, string> Clicks = new Dictionary<string, string>();
            public string Url, Next, Idle;
            public readonly List<ExportAction> Actions = new List<ExportAction>();
        }

        internal sealed class ExportAction
        {
            public string Name;
            public float Fps = 6f;
            public bool Loop = true;
            public readonly List<string> Frames = new List<string>();
            public string Url;
        }

        /// <summary>Image uri replaced by each baked frame in a "frames" layout.</summary>
        internal const string FrameSlot = "@@frame@@";

        static readonly List<IScreen> s_Screens = new List<IScreen>();
        static readonly Dictionary<string, Export> s_Exported = new Dictionary<string, Export>();
        static readonly HashSet<string> s_UploadedFrames = new HashSet<string>();
        static bool s_Dirty;
        static float s_NextSync;
        static string s_ScopeKey, s_ScopeAction;

        /// <summary>Exported screens of the last package (Editor simulation and tests).</summary>
        internal static IReadOnlyDictionary<string, Export> Exported => s_Exported;

        // ───────────── public API ─────────────

        /// <summary>
        /// Turns the autopilot on. <paramref name="notice"/> is shown on the glasses when a tap needs the app
        /// (empty = no notice). Looping animations rest after <paramref name="idleLoopSeconds"/> without taps (0 = never).
        /// </summary>
        public static void Enable(PendingClickPolicy pendingClicks = PendingClickPolicy.Discard, string notice = DefaultNotice,
            string noticeBackLabel = DefaultNoticeBack, float idleLoopSeconds = 30f)
        {
            Enabled = true;
            PendingClicks = pendingClicks;
            MetaDispatcher.EnsureExists();
            MetaNative.Call("MDAutopilot", "configure", true, notice ?? "", string.IsNullOrEmpty(noticeBackLabel) ? DefaultNoticeBack : noticeBackLabel, Mathf.Max(0f, idleLoopSeconds));
            MetaNative.Call("MDAutopilot", "setCurrent", CurrentScreen ?? "", CurrentAction ?? "");
            s_Dirty = true;
        }

        public static void Disable()
        {
            Enabled = false;
            MetaNative.Call("MDAutopilot", "configure", false, "", DefaultNoticeBack, 0f);
        }

        /// <summary>
        /// Registers a screen built in code so the bridge can show it on its own ("screen:&lt;key&gt;" in
        /// <see cref="ButtonNode.BackgroundAction"/>). Show it with <see cref="ShowScreen"/>.
        /// </summary>
        public static void RegisterScreen(string key, Func<GlassesNode> build)
        {
            if (string.IsNullOrEmpty(key)) throw new ArgumentException("Empty key", nameof(key));
            if (build == null) throw new ArgumentNullException(nameof(build));
            UnregisterScreen(key);
            Register(new CodeScreen(key, build));
        }

        public static void UnregisterScreen(string key)
        {
            for (int i = s_Screens.Count - 1; i >= 0; i--)
                if (s_Screens[i] is CodeScreen c && c.Key == key) s_Screens.RemoveAt(i);
            s_Dirty = true;
        }

        /// <summary>Shows a screen registered with <see cref="RegisterScreen"/>. Returns the request id (-1 if unknown).</summary>
        public static int ShowScreen(string key)
        {
            foreach (var s in s_Screens)
                if (s is CodeScreen c && c.Key == key)
                    using (Showing(key)) return MetaGlassesDisplay.Show(c.Build());
            Debug.LogWarning($"[MetaDisplay] MetaAutopilot: no screen registered as '{key}'.");
            return -1;
        }

        /// <summary>Exports the screens again soon (call it after changing a screen that is not being shown).</summary>
        public static void Sync() => s_Dirty = true;

        // ───────────── toolkit internals ─────────────

        internal static void Register(IScreen screen)
        {
            if (screen != null && !s_Screens.Contains(screen)) s_Screens.Add(screen);
            s_Dirty = true;
        }

        internal static void Unregister(IScreen screen)
        {
            s_Screens.Remove(screen);
            s_Dirty = true;
        }

        /// <summary>Content sent inside this scope belongs to the screen <paramref name="key"/>.</summary>
        internal static ShowScope Showing(string key, string action = null) => new ShowScope(key, action);

        internal readonly struct ShowScope : IDisposable
        {
            readonly string m_PreviousKey, m_PreviousAction;

            internal ShowScope(string key, string action)
            {
                m_PreviousKey = s_ScopeKey;
                m_PreviousAction = s_ScopeAction;
                s_ScopeKey = key;
                s_ScopeAction = action;
            }

            public void Dispose()
            {
                s_ScopeKey = m_PreviousKey;
                s_ScopeAction = m_PreviousAction;
            }
        }

        /// <summary>MetaGlassesDisplay sent something: it belongs to the current scope (or to no known screen).</summary>
        internal static void OnContentSent()
        {
            string key = s_ScopeKey, action = s_ScopeAction;
            if (key == CurrentScreen && action == CurrentAction) return;
            CurrentScreen = key;
            CurrentAction = action;
            if (Enabled) MetaNative.Call("MDAutopilot", "setCurrent", key ?? "", action ?? "");
        }

        /// <summary>Sends a baked frame (JPEG) once; the package references it by key.</summary>
        internal static void UploadFrame(string key, byte[] jpg)
        {
            if (jpg == null || !s_UploadedFrames.Add(key)) return;
            MetaNative.Call("MDAutopilot", "setFrame", key, MetaNative.ToJava(jpg));
        }

        internal static void ForgetFrames(string prefix)
        {
            s_UploadedFrames.RemoveWhere(k => k.StartsWith(prefix, StringComparison.Ordinal));
            MetaNative.Call("MDAutopilot", "removeFrames", prefix);
        }

        /// <summary>Every frame (MetaDispatcher): exports the package when something changed.</summary>
        internal static void Tick()
        {
            if (!Enabled || !s_Dirty || Time.unscaledTime < s_NextSync) return;
            s_Dirty = false;
            s_NextSync = Time.unscaledTime + 0.5f;
            Push(false);
        }

        /// <summary>
        /// The app is going to the background: last chance to export the screens as they are now. Dry run: no texture
        /// is read back from the GPU here (images were registered by earlier exports or when shown).
        /// </summary>
        internal static void OnApplicationPause(bool paused)
        {
            if (paused && Enabled) Push(true);
        }

        static void Push(bool dryRun)
        {
            s_Exported.Clear();
            var sb = new StringBuilder(4096);
            sb.Append("{\"screens\":{");
            bool first = true;
            for (int i = 0; i < s_Screens.Count; i++)
            {
                var screen = s_Screens[i];
                if (screen == null || screen is UnityEngine.Object o && o == null) continue;
                string key = screen.AutopilotKey;
                if (string.IsNullOrEmpty(key) || s_Exported.ContainsKey(key)) continue;
                Export e;
                try
                {
                    e = screen.ExportAutopilot(dryRun);
                }
                catch (Exception ex)
                {
                    Debug.LogException(ex);
                    continue;
                }
                if (e == null) continue;
                s_Exported[key] = e;
                if (!first) sb.Append(',');
                first = false;
                sb.Append(GlassesJson.Quote(key)).Append(':');
                Write(sb, e);
            }
            sb.Append("}}");
            LastPackageJson = sb.ToString();
            MetaNative.Call("MDAutopilot", "setPackage", LastPackageJson);
        }

        static void Write(StringBuilder sb, Export e)
        {
            sb.Append("{\"kind\":").Append(GlassesJson.Quote(e.Kind));
            if (!string.IsNullOrEmpty(e.LayoutJson)) sb.Append(",\"layout\":").Append(e.LayoutJson);
            if (e.Clicks.Count > 0)
            {
                sb.Append(",\"clicks\":{");
                bool first = true;
                foreach (var kv in e.Clicks)
                {
                    if (!first) sb.Append(',');
                    first = false;
                    sb.Append(GlassesJson.Quote(kv.Key)).Append(':').Append(GlassesJson.Quote(kv.Value));
                }
                sb.Append('}');
            }
            if (!string.IsNullOrEmpty(e.Url)) sb.Append(",\"url\":").Append(GlassesJson.Quote(e.Url));
            if (!string.IsNullOrEmpty(e.Next)) sb.Append(",\"next\":").Append(GlassesJson.Quote(e.Next));
            if (!string.IsNullOrEmpty(e.Idle)) sb.Append(",\"idle\":").Append(GlassesJson.Quote(e.Idle));
            if (e.Actions.Count > 0)
            {
                sb.Append(",\"actions\":{");
                bool first = true;
                foreach (var a in e.Actions)
                {
                    if (string.IsNullOrEmpty(a.Name)) continue;
                    if (!first) sb.Append(',');
                    first = false;
                    sb.Append(GlassesJson.Quote(a.Name)).Append(":{\"fps\":").Append(a.Fps.ToString("0.###", CultureInfo.InvariantCulture))
                        .Append(",\"loop\":").Append(a.Loop ? "true" : "false");
                    if (!string.IsNullOrEmpty(a.Url)) sb.Append(",\"url\":").Append(GlassesJson.Quote(a.Url));
                    if (a.Frames.Count > 0)
                    {
                        sb.Append(",\"frames\":[");
                        for (int i = 0; i < a.Frames.Count; i++)
                        {
                            if (i > 0) sb.Append(',');
                            sb.Append(GlassesJson.Quote(a.Frames[i]));
                        }
                        sb.Append(']');
                    }
                    sb.Append('}');
                }
                sb.Append('}');
            }
            sb.Append('}');
        }

        /// <summary>Layout export shared by screens: JSON plus the background action of each click id.</summary>
        internal static Export ExportLayout(GlassesNode root, bool dryRun, string kind = "layout")
        {
            if (root == null) return null;
            var ctx = new GlassesSendContext { DryRun = dryRun };
            var e = new Export { Kind = kind, LayoutJson = GlassesJson.Serialize(root, ctx) };
            foreach (var kv in ctx.Background) e.Clicks[kv.Key] = kv.Value;
            return e;
        }

        /// <summary>Click id → callback of a layout, built the same way as when it is sent.</summary>
        internal static Dictionary<string, Action> ClicksOf(GlassesNode root)
        {
            if (root == null) return null;
            var ctx = new GlassesSendContext { DryRun = true };
            GlassesJson.Serialize(root, ctx);
            return ctx.Clicks;
        }

        static IScreen Find(string key)
        {
            if (string.IsNullOrEmpty(key)) return null;
            for (int i = s_Screens.Count - 1; i >= 0; i--)
            {
                var s = s_Screens[i];
                if (s == null || s is UnityEngine.Object o && o == null) continue;
                if (s.AutopilotKey == key) return s;
            }
            return null;
        }

        // ───────────── bridge events ─────────────

        internal static void Handle(string type, MetaPayload p)
        {
            switch (type)
            {
                case "autopilot.engaged":
                    IsActive = true;
                    Engaged?.Invoke();
                    break;
                case "autopilot.released":
                    OnReleased(p);
                    break;
            }
        }

        static void OnReleased(MetaPayload p)
        {
            IsActive = false;
            string key = string.IsNullOrEmpty(p.screen) ? null : p.screen;
            string action = string.IsNullOrEmpty(p.action) ? null : p.action;

            // Unity takes the glasses back where the bridge left them: same screen, same click ids. Nothing is re-sent
            // when the bridge did not touch the display: a duplicate would supersede what Unity is sending right now.
            var screen = Find(key);
            bool resend = p.changed && MetaGlassesDisplay.IsReady && MetaWearables.Session != SessionState.Stopped;
            try
            {
                if (screen != null) screen.RestoreAfterAutopilot(action, resend);
                else if (resend) MetaGlassesDisplay.Resend(); // e.g. the notice was showing over a screen built in code
            }
            catch (Exception e)
            {
                Debug.LogException(e);
            }

            int ran = 0;
            var pending = p.pending ?? Array.Empty<AutopilotClick>();
            int from = PendingClicks == PendingClickPolicy.RunAll ? 0 : PendingClicks == PendingClickPolicy.RunLast ? pending.Length - 1 : pending.Length;
            for (int i = Mathf.Max(0, from); i < pending.Length; i++)
            {
                var clicks = Find(pending[i].screen)?.AutopilotClicks();
                if (clicks == null || !clicks.TryGetValue(pending[i].id ?? "", out var callback) || callback == null) continue;
                try
                {
                    callback();
                    ran++;
                }
                catch (Exception e)
                {
                    Debug.LogException(e);
                }
            }

            LastReport = new MetaAutopilotReport
            {
                Screen = key,
                Action = action,
                Seconds = p.seconds,
                Handled = p.handled,
                Pending = pending.Length,
                PendingRun = ran,
            };
            Debug.Log("[MetaDisplay] " + LastReport);
            Released?.Invoke(LastReport);
        }

        // ───────────── screens built in code ─────────────

        sealed class CodeScreen : IScreen
        {
            internal readonly string Key;
            readonly Func<GlassesNode> m_Build;

            internal CodeScreen(string key, Func<GlassesNode> build)
            {
                Key = key;
                m_Build = build;
            }

            internal GlassesNode Build() => m_Build();

            public string AutopilotKey => Key;
            public Export ExportAutopilot(bool dryRun) => ExportLayout(m_Build(), dryRun);
            public Dictionary<string, Action> AutopilotClicks() => ClicksOf(m_Build());
            public void RestoreAfterAutopilot(string action, bool resend)
            {
                if (resend) ShowScreen(Key);
            }
        }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        static void ResetStatics()
        {
            Enabled = false;
            IsActive = false;
            PendingClicks = PendingClickPolicy.Discard;
            CurrentScreen = CurrentAction = null;
            LastPackageJson = null;
            LastReport = default;
            Engaged = null;
            Released = null;
            s_Screens.Clear();
            s_Exported.Clear();
            s_UploadedFrames.Clear();
            s_Dirty = false;
            s_NextSync = 0f;
            s_ScopeKey = s_ScopeAction = null;
        }
    }

    /// <summary>What happened while the bridge drove the glasses (see <see cref="MetaAutopilot.Released"/>).</summary>
    public struct MetaAutopilotReport
    {
        /// <summary>Screen on the glasses when the app came back (null = content built in code).</summary>
        public string Screen;
        public string Action;
        public double Seconds;
        /// <summary>Taps handled by the bridge (navigation, 3D actions).</summary>
        public int Handled;
        /// <summary>Taps that needed C#.</summary>
        public int Pending;
        /// <summary>Pending taps run now (see <see cref="MetaAutopilot.PendingClicks"/>).</summary>
        public int PendingRun;

        public override string ToString() =>
            $"Autopilot: {Seconds:0} s in the background, {Handled} taps handled on the glasses, {Pending} needed the app ({PendingRun} run now). Screen: {Screen ?? "-"}";
    }

    [Serializable]
    internal class AutopilotClick
    {
        public string screen, id;
    }
}
