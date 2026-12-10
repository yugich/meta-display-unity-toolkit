using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using UnityEngine;

namespace MetaDisplay
{
    /// <summary>
    /// Brings bridge events to the Unity main thread and polls frames, IMU and audio.
    /// Created automatically (hidden object, DontDestroyOnLoad).
    /// </summary>
    [AddComponentMenu("")]
    [DefaultExecutionOrder(-1000)]
    internal sealed class MetaDispatcher : MonoBehaviour
    {
        static readonly ConcurrentQueue<KeyValuePair<string, string>> s_Queue = new ConcurrentQueue<KeyValuePair<string, string>>();
        static MetaDispatcher s_Instance;
        static volatile bool s_Paused;

        /// <summary>While Unity is paused (background), only state events are queued past this many.</summary>
        const int MaxQueuedWhilePaused = 1000;

        /// <summary>Called every frame (main thread), after the events.</summary>
        internal static event Action Tick;

        internal static void Enqueue(string type, string payload)
        {
            // With the keep-alive, the app can stay in the background for hours while the bridge keeps talking:
            // do not let transient events (speech, inputs...) pile up until the app returns.
            if (s_Paused && s_Queue.Count > MaxQueuedWhilePaused && !IsStateEvent(type)) return;
            s_Queue.Enqueue(new KeyValuePair<string, string>(type, payload));
        }

        static bool IsStateEvent(string type) =>
            type.EndsWith(".state", StringComparison.Ordinal) || type.StartsWith("autopilot.", StringComparison.Ordinal) ||
            type == "registration" || type == "devices" || type == "device.removed" || type == "error" || type == "session.error";

        internal static void EnsureExists()
        {
            if (s_Instance != null || !Application.isPlaying) return;
            var go = new GameObject("[MetaDisplay Dispatcher]") { hideFlags = HideFlags.HideAndDontSave };
            DontDestroyOnLoad(go);
            s_Instance = go.AddComponent<MetaDispatcher>();
        }

        void Update()
        {
            int guard = 0;
            while (guard++ < 500 && s_Queue.TryDequeue(out var e))
            {
                try
                {
                    MetaEvents.Route(e.Key, e.Value);
                }
                catch (Exception ex)
                {
                    Debug.LogException(ex);
                }
            }
            try
            {
                Tick?.Invoke();
                MetaAutopilot.Tick();
            }
            catch (Exception ex)
            {
                Debug.LogException(ex);
            }
        }

        void OnApplicationFocus(bool focus)
        {
            if (focus && MetaWearables.IsInitialized) MetaVoiceInvocations.CheckLaunchIntent();
        }

        void OnApplicationPause(bool paused)
        {
            s_Paused = paused;
            try
            {
                MetaAutopilot.OnApplicationPause(paused);
            }
            catch (Exception ex)
            {
                Debug.LogException(ex);
            }
        }

        void OnDestroy()
        {
            if (s_Instance == this) s_Instance = null;
        }
    }
}
