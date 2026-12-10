using System;
using UnityEngine;

namespace MetaDisplay
{
    /// <summary>
    /// Keeps the connection to the glasses (and what they show) alive when the phone screen turns off or the app
    /// goes to the background. On Android this is a foreground service with a notification ("Glasses connected",
    /// with a Disconnect button) and a partial wake lock, the same approach as Meta's CameraAccess sample.
    /// <para>
    /// The service runs only while a session is active. Unity itself still pauses in the background: use
    /// <see cref="MetaAutopilot"/> to keep the glasses interactive meanwhile. The Unity build declares the service
    /// (Meta Display &gt; Project Setup &gt; "Keep-alive service").
    /// </para>
    /// </summary>
    public static class MetaKeepAlive
    {
        public const string DefaultTitle = "Glasses connected";
        public const string DefaultText = "Tap to open the app";
        public const string DefaultDisconnectLabel = "Disconnect";

        const string NotificationsPermission = "android.permission.POST_NOTIFICATIONS";

        public static bool Enabled { get; private set; }
        /// <summary>The foreground service is running (the session is active and keep-alive is on).</summary>
        public static bool IsRunning { get; private set; }
        public static event Action<bool> RunningChanged;

        static bool s_AskNotifications;
        static bool s_AskedNotifications;

        /// <summary>
        /// Turns the keep-alive on. Can be called before connecting: the service starts with the session.
        /// </summary>
        /// <param name="disconnectLabel">Notification button that ends the session. Empty = no button.</param>
        /// <param name="wakeLock">Keeps the phone CPU awake while the screen is off (recommended).</param>
        /// <param name="askNotificationPermission">Android 13+: asks to show the notification when the session starts
        /// (without it the service still runs, but the notification is hidden).</param>
        public static void Enable(string notificationTitle = DefaultTitle, string notificationText = DefaultText,
            string disconnectLabel = DefaultDisconnectLabel, bool wakeLock = true, bool askNotificationPermission = true)
        {
            Enabled = true;
            s_AskNotifications = askNotificationPermission;
            MetaDispatcher.EnsureExists();
            MetaNative.Call("MDKeepAlive", "configure", true, notificationTitle ?? "", notificationText ?? "", disconnectLabel ?? "", wakeLock);
            MetaWearables.SessionStateChanged -= OnSession;
            MetaWearables.SessionStateChanged += OnSession;
            if (MetaWearables.IsSessionStarted) OnSession(SessionState.Started);
        }

        /// <summary>Turns the keep-alive off (the service stops if it is running).</summary>
        public static void Disable()
        {
            Enabled = false;
            MetaWearables.SessionStateChanged -= OnSession;
            MetaNative.Call("MDKeepAlive", "configure", false, "", "", "", false);
        }

        static void OnSession(SessionState state)
        {
            if (state != SessionState.Started || !Enabled || !s_AskNotifications || s_AskedNotifications) return;
            s_AskedNotifications = true;
            RequestNotificationPermission();
        }

        static void RequestNotificationPermission()
        {
#if UNITY_ANDROID && !UNITY_EDITOR
            int sdk;
            using (var version = new AndroidJavaClass("android.os.Build$VERSION")) sdk = version.GetStatic<int>("SDK_INT");
            if (sdk >= 33 && !UnityEngine.Android.Permission.HasUserAuthorizedPermission(NotificationsPermission))
                UnityEngine.Android.Permission.RequestUserPermission(NotificationsPermission);
#endif
        }

        internal static void Handle(string type, MetaPayload p)
        {
            if (type != "keepalive.state") return;
            bool running = p.state == "RUNNING";
            if (running == IsRunning) return;
            IsRunning = running;
            RunningChanged?.Invoke(running);
        }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        static void ResetStatics()
        {
            Enabled = false;
            IsRunning = false;
            RunningChanged = null;
            s_AskNotifications = false;
            s_AskedNotifications = false;
        }
    }
}
