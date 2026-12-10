package com.metadisplay.bridge

import android.app.Notification
import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.PendingIntent
import android.app.Service
import android.content.Intent
import android.content.pm.ServiceInfo
import android.graphics.drawable.Icon
import android.os.Build
import android.os.Handler
import android.os.IBinder
import android.os.Looper
import android.os.PowerManager
import android.util.Log
import com.metadisplay.bridge.Bridge.emit
import com.metadisplay.bridge.Bridge.json
import com.meta.wearable.dat.core.session.DeviceSessionState
import kotlinx.coroutines.launch

/**
 * Keeps the app process alive while the phone screen is off or the app is in the background, so the DAT
 * session (and what the glasses show) does not die with it: a foreground service of type `connectedDevice`
 * with a notification and, optionally, a partial wake lock. Same approach as Meta's CameraAccess sample
 * (`StreamingService`).
 *
 * The service runs only while a session is STARTED or PAUSED and stops when the session stops. It must be
 * declared in the app manifest: the Unity build adds it (MetaDisplayGradlePostProcessor, "Keep-alive service").
 * Android only lets an app start it while the app is in the foreground, which is the case when the user connects.
 */
object MDKeepAlive {
  internal const val CHANNEL_ID = "metadisplay_keepalive"
  internal const val NOTIFICATION_ID = 0x4D44

  @Volatile private var enabled = false
  @Volatile internal var title = "Glasses connected"
    private set
  @Volatile internal var text = "Tap to open the app"
    private set
  @Volatile internal var disconnectLabel = "Disconnect"
    private set
  @Volatile internal var useWakeLock = true
    private set

  /** The session is STARTED or PAUSED. */
  @Volatile private var sessionActive = false
  private var startRequested = false

  /**
   * Turns the keep-alive on/off. Can be called before [MDCore.initialize]: the service starts when a session
   * starts. Empty texts keep the current ones; an empty [disconnectLabel] hides the notification button.
   */
  @JvmStatic
  fun configure(enabled: Boolean, title: String, text: String, disconnectLabel: String, wakeLock: Boolean) {
    Bridge.scope.launch {
      this@MDKeepAlive.enabled = enabled
      if (title.isNotBlank()) this@MDKeepAlive.title = title
      if (text.isNotBlank()) this@MDKeepAlive.text = text
      this@MDKeepAlive.disconnectLabel = disconnectLabel
      useWakeLock = wakeLock
      update()
    }
  }

  /** The foreground service is running. */
  @JvmStatic fun isRunning(): Boolean = MDKeepAliveService.instance?.inForeground == true

  internal fun wanted(): Boolean = enabled && sessionActive

  internal fun onSessionState(state: DeviceSessionState) {
    sessionActive = state == DeviceSessionState.STARTED || state == DeviceSessionState.PAUSED
    update()
  }

  private fun update() {
    if (!Bridge.isReady) return
    if (wanted()) start() else MDKeepAliveService.instance?.finish()
    // If the service was requested but has not been created yet, onStartCommand sees wanted() == false and stops.
  }

  private fun start() {
    MDKeepAliveService.instance?.let {
      it.refresh()
      return
    }
    if (startRequested) return
    val ctx = Bridge.appContext
    try {
      val component =
          ctx.startForegroundService(Intent(ctx, MDKeepAliveService::class.java).setPackage(ctx.packageName))
      if (component == null) {
        Bridge.error(
            "keepalive",
            "MDKeepAliveService is not declared in the manifest (Meta Display > Project Setup > Keep-alive service).",
            "SERVICE_NOT_DECLARED",
        )
        return
      }
      startRequested = true
    } catch (t: Throwable) {
      // ForegroundServiceStartNotAllowedException: the app was not in the foreground when the session started.
      Log.w(Bridge.TAG, "[keepalive] Could not start the foreground service", t)
      Bridge.error("keepalive", t.message ?: t.toString(), "START_NOT_ALLOWED")
    }
  }

  internal fun onServiceGone() {
    startRequested = false
  }

  internal fun emitState(running: Boolean) =
      emit("keepalive.state", json("state" to if (running) "RUNNING" else "STOPPED"))
}

/**
 * Foreground service of [MDKeepAlive]. Declared by the Unity build:
 * `<service android:name="com.metadisplay.bridge.MDKeepAliveService" android:exported="false"
 * android:foregroundServiceType="connectedDevice" />` plus the FOREGROUND_SERVICE,
 * FOREGROUND_SERVICE_CONNECTED_DEVICE, WAKE_LOCK and POST_NOTIFICATIONS permissions.
 */
class MDKeepAliveService : Service() {
  companion object {
    internal const val ACTION_DISCONNECT = "com.metadisplay.bridge.keepalive.DISCONNECT"
    private const val WAKELOCK_TAG = "MetaDisplay::KeepAlive"
    // Safety backstop for a leaked lock; renewed while the session lasts.
    private const val WAKELOCK_TIMEOUT_MS = 60L * 60L * 1000L
    private const val WAKELOCK_RENEW_MS = 30L * 60L * 1000L

    @Volatile
    internal var instance: MDKeepAliveService? = null
      private set
  }

  internal var inForeground = false
    private set

  private var wakeLock: PowerManager.WakeLock? = null
  private val handler = Handler(Looper.getMainLooper())
  private val renewWakeLock =
      object : Runnable {
        override fun run() {
          wakeLock?.acquire(WAKELOCK_TIMEOUT_MS)
          handler.postDelayed(this, WAKELOCK_RENEW_MS)
        }
      }

  override fun onBind(intent: Intent?): IBinder? = null

  override fun onCreate() {
    super.onCreate()
    instance = this
    val channel =
        NotificationChannel(MDKeepAlive.CHANNEL_ID, "Glasses connection", NotificationManager.IMPORTANCE_LOW).apply {
          description = "Keeps the connection to the glasses while the app is in the background"
          setShowBadge(false)
        }
    getSystemService(NotificationManager::class.java).createNotificationChannel(channel)
  }

  override fun onStartCommand(intent: Intent?, flags: Int, startId: Int): Int {
    // Always enter the foreground first, even for a stop: startForegroundService() requires startForeground().
    if (!enterForeground()) {
      stopSelf()
      return START_NOT_STICKY
    }
    if (intent?.action == ACTION_DISCONNECT) {
      Log.i(Bridge.TAG, "[keepalive] Disconnect tapped in the notification")
      if (MDSession.session == null) finish() else Bridge.scope.launch { MDSession.stop() }
      // The service stops itself when the session reports STOPPED.
      return START_NOT_STICKY
    }
    if (!MDKeepAlive.wanted()) {
      finish()
      return START_NOT_STICKY
    }
    refresh()
    // Not sticky: if the system kills the process, the session is gone too.
    return START_NOT_STICKY
  }

  private fun enterForeground(): Boolean {
    if (inForeground) return true
    return try {
      startForeground(
          MDKeepAlive.NOTIFICATION_ID,
          buildNotification(),
          ServiceInfo.FOREGROUND_SERVICE_TYPE_CONNECTED_DEVICE,
      )
      inForeground = true
      Log.i(Bridge.TAG, "[keepalive] Foreground service running")
      MDKeepAlive.emitState(true)
      true
    } catch (t: Throwable) {
      // SecurityException: FOREGROUND_SERVICE_CONNECTED_DEVICE missing or BLUETOOTH_CONNECT not granted.
      Log.e(Bridge.TAG, "[keepalive] Could not enter the foreground", t)
      Bridge.error("keepalive", t.message ?: t.toString(), "FOREGROUND_FAILED")
      false
    }
  }

  /** Applies the current settings (notification texts, wake lock). */
  internal fun refresh() {
    if (!inForeground) return
    getSystemService(NotificationManager::class.java).notify(MDKeepAlive.NOTIFICATION_ID, buildNotification())
    if (MDKeepAlive.useWakeLock) acquireWakeLock() else releaseWakeLock()
  }

  internal fun finish() {
    releaseWakeLock()
    if (inForeground) stopForeground(STOP_FOREGROUND_REMOVE)
    inForeground = false
    stopSelf()
  }

  override fun onTaskRemoved(rootIntent: Intent?) {
    // The user swiped the app away: end the session, as closing the app would.
    Log.i(Bridge.TAG, "[keepalive] Task removed: stopping the session")
    Bridge.scope.launch { MDSession.stop() }
    finish()
    super.onTaskRemoved(rootIntent)
  }

  override fun onDestroy() {
    releaseWakeLock()
    instance = null
    inForeground = false
    MDKeepAlive.onServiceGone()
    MDKeepAlive.emitState(false)
    Log.i(Bridge.TAG, "[keepalive] Service stopped")
    super.onDestroy()
  }

  private fun acquireWakeLock() {
    if (wakeLock != null) return
    val pm = getSystemService(PowerManager::class.java)
    wakeLock =
        pm.newWakeLock(PowerManager.PARTIAL_WAKE_LOCK, WAKELOCK_TAG).apply {
          setReferenceCounted(false)
          acquire(WAKELOCK_TIMEOUT_MS)
        }
    handler.postDelayed(renewWakeLock, WAKELOCK_RENEW_MS)
  }

  private fun releaseWakeLock() {
    handler.removeCallbacks(renewWakeLock)
    wakeLock?.let { if (it.isHeld) it.release() }
    wakeLock = null
  }

  private fun buildNotification(): Notification {
    val flags = PendingIntent.FLAG_IMMUTABLE or PendingIntent.FLAG_UPDATE_CURRENT
    val open =
        packageManager.getLaunchIntentForPackage(packageName)?.let {
          it.addFlags(Intent.FLAG_ACTIVITY_NEW_TASK or Intent.FLAG_ACTIVITY_RESET_TASK_IF_NEEDED)
          PendingIntent.getActivity(this, 0, it, flags)
        }
    val builder =
        Notification.Builder(this, MDKeepAlive.CHANNEL_ID)
            .setContentTitle(MDKeepAlive.title)
            .setContentText(MDKeepAlive.text)
            .setSmallIcon(android.R.drawable.stat_sys_data_bluetooth)
            .setOngoing(true)
            .setShowWhen(false)
            .setCategory(Notification.CATEGORY_SERVICE)
    if (open != null) builder.setContentIntent(open)
    val label = MDKeepAlive.disconnectLabel
    if (label.isNotBlank()) {
      val disconnect =
          PendingIntent.getService(
              this,
              1,
              Intent(this, MDKeepAliveService::class.java).setAction(ACTION_DISCONNECT).setPackage(packageName),
              flags,
          )
      builder.addAction(
          Notification.Action.Builder(
                  Icon.createWithResource(this, android.R.drawable.ic_menu_close_clear_cancel),
                  label,
                  disconnect,
              )
              .build()
      )
    }
    if (Build.VERSION.SDK_INT >= 31) builder.setForegroundServiceBehavior(Notification.FOREGROUND_SERVICE_IMMEDIATE)
    return builder.build()
  }
}
