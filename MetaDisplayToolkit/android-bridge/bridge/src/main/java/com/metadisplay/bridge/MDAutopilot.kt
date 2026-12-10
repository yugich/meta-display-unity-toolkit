package com.metadisplay.bridge

import android.app.Activity
import android.app.Application
import android.os.Bundle
import android.os.Handler
import android.os.Looper
import android.os.SystemClock
import android.util.Base64
import android.util.Log
import com.metadisplay.bridge.Bridge.emit
import com.metadisplay.bridge.Bridge.json
import com.meta.wearable.dat.display.types.DisplayState
import java.util.Collections
import java.util.WeakHashMap
import java.util.concurrent.ConcurrentHashMap
import kotlinx.coroutines.Deferred
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.async
import kotlinx.coroutines.delay
import kotlinx.coroutines.isActive
import kotlinx.coroutines.launch
import org.json.JSONArray
import org.json.JSONObject

/**
 * Runs the glasses on its own while Unity is paused (phone screen off or app in the background), from a
 * package that Unity prepares ahead of time (MetaAutopilot.cs):
 *  - layout screens and their declarative taps: "screen:<key>" shows another screen, "play:<action>" plays an
 *    action of a 3D view;
 *  - video screens (MP4) and the screen that follows them;
 *  - 3D views: baked frames per action (flipbook; one-shot actions go back to idle) or one MP4 clip per action.
 *
 * Taps that need C# are kept and handed back to Unity when the app returns (optionally answered right away with
 * a notice screen). Takes over when no Activity of the app has been resumed for [ENGAGE_DELAY_MS] and gives
 * control back as soon as one resumes. Needs the process alive while in the background (MDKeepAlive).
 */
object MDAutopilot {
  private const val ENGAGE_DELAY_MS = 600L
  private const val MAX_PENDING = 64
  internal const val FRAME_SLOT = "@@frame@@"
  internal const val NOTICE_BACK_ID = "__autopilot_back"

  private class Action(val fps: Float, val loop: Boolean, val frames: List<String>, val url: String?)

  private class Screen(
      val kind: String,
      val layout: JSONObject?,
      /** Image node of [layout] whose uri receives each frame ("frames" kind). */
      val slot: JSONObject?,
      val clicks: Map<String, String>,
      val url: String?,
      val next: String?,
      val idle: String?,
      val actions: Map<String, Action>,
  )

  private var enabled = false
  private var notice = ""
  private var noticeBack = "Back"
  private var idleLoopMs = 30_000L

  private var screens: Map<String, Screen> = emptyMap()
  /** Baked frames: key → data URI (base64 encoded off the main thread). */
  private val frames = ConcurrentHashMap<String, Deferred<String>>()

  /** What is on the glasses: set by Unity while it runs, by the autopilot while it is active. */
  private var currentKey: String? = null
  private var currentAction: String? = null

  /** The autopilot is driving the glasses (Unity is paused). */
  @Volatile
  var active = false
    private set

  private var engagedAt = 0L
  private var lastInteraction = 0L
  private var handled = 0
  /** The autopilot sent something to the glasses: Unity must show its screen again when it returns. */
  private var changed = false
  private val pending = ArrayList<Pair<String, String>>()
  private var showingNotice = false
  private var loopJob: Job? = null

  private val resumedActivities: MutableSet<Activity> = Collections.newSetFromMap(WeakHashMap())
  private var installed = false
  private val handler = Handler(Looper.getMainLooper())
  private val engageTask = Runnable { engage() }

  // ───────────── called by C# ─────────────

  /**
   * [notice]: text shown on the glasses when a tap needs the app (empty = no notice, the tap is only kept).
   * [idleLoopSeconds]: looping animations stop after this long without taps (0 = never).
   */
  @JvmStatic
  fun configure(enabled: Boolean, notice: String, noticeBack: String, idleLoopSeconds: Float) {
    Bridge.scope.launch {
      this@MDAutopilot.enabled = enabled
      this@MDAutopilot.notice = notice
      this@MDAutopilot.noticeBack = noticeBack.ifBlank { "Back" }
      idleLoopMs = (idleLoopSeconds * 1000f).toLong().coerceAtLeast(0L)
      if (!enabled) release()
    }
  }

  /** Screens and taps (JSON written by MetaAutopilot.cs). Replaces the previous package. */
  @JvmStatic
  fun setPackage(packageJson: String) {
    Bridge.scope.launch {
      screens =
          runCatching { parsePackage(JSONObject(packageJson)) }
              .getOrElse {
                Bridge.error("autopilot", "Invalid package: ${it.message}", "INVALID_PACKAGE")
                return@launch
              }
    }
  }

  /** A baked frame (JPEG) referenced by the package. */
  @JvmStatic
  fun setFrame(key: String, jpeg: ByteArray) {
    frames[key] = Bridge.scope.async(Dispatchers.Default) { "data:image/jpeg;base64," + Base64.encodeToString(jpeg, Base64.NO_WRAP) }
  }

  @JvmStatic
  fun removeFrames(prefix: String) {
    frames.keys.removeAll { it.startsWith(prefix) }
  }

  /** What Unity shows now (empty key = content the autopilot does not know). */
  @JvmStatic
  fun setCurrent(screenKey: String, action: String) {
    Bridge.scope.launch {
      if (active) return@launch
      currentKey = screenKey.ifEmpty { null }
      currentAction = action.ifEmpty { null }
    }
  }

  @JvmStatic fun isActive(): Boolean = active

  // ───────────── app lifecycle ─────────────

  /** Watches the app's Activities. [current] is the (resumed) Activity that initialized the bridge. */
  internal fun install(current: Activity?) {
    if (installed) return
    val app = Bridge.appContext as? Application ?: return
    installed = true
    if (current != null && !current.isFinishing) resumedActivities += current
    app.registerActivityLifecycleCallbacks(
        object : Application.ActivityLifecycleCallbacks {
          override fun onActivityResumed(activity: Activity) {
            resumedActivities += activity
            handler.removeCallbacks(engageTask)
            release()
          }

          override fun onActivityPaused(activity: Activity) {
            resumedActivities -= activity
            if (resumedActivities.isEmpty()) {
              handler.removeCallbacks(engageTask)
              handler.postDelayed(engageTask, ENGAGE_DELAY_MS)
            }
          }

          override fun onActivityDestroyed(activity: Activity) {
            resumedActivities -= activity
          }

          override fun onActivityCreated(activity: Activity, savedInstanceState: Bundle?) = Unit

          override fun onActivityStarted(activity: Activity) = Unit

          override fun onActivityStopped(activity: Activity) = Unit

          override fun onActivitySaveInstanceState(activity: Activity, outState: Bundle) = Unit
        }
    )
  }

  private fun engage() {
    if (active || !enabled || resumedActivities.isNotEmpty() || MDSession.session == null) return
    active = true
    engagedAt = SystemClock.elapsedRealtime()
    lastInteraction = engagedAt
    handled = 0
    changed = false
    pending.clear()
    showingNotice = false
    Log.i(Bridge.TAG, "[autopilot] Engaged on '${currentKey ?: "?"}' (${currentAction ?: "-"})")
    emit("autopilot.engaged", json("screen" to currentKey, "action" to currentAction))
    // The glasses already show the current screen: only animations need the autopilot to keep going.
    val s = currentKey?.let { screens[it] } ?: return
    if (s.kind == "frames") startFlipbook(s, currentAction)
  }

  private fun release() {
    if (!active) return
    stopLoop()
    active = false
    val list = JSONArray()
    pending.forEach { (screen, id) -> list.put(JSONObject().put("screen", screen).put("id", id)) }
    val seconds = (SystemClock.elapsedRealtime() - engagedAt) / 1000.0
    Log.i(Bridge.TAG, "[autopilot] Released on '${currentKey ?: "?"}' after ${"%.0f".format(seconds)} s: $handled taps handled, ${pending.size} kept for Unity")
    emit(
        "autopilot.released",
        json(
            "screen" to currentKey,
            "action" to currentAction,
            "handled" to handled,
            "changed" to changed,
            "pending" to list,
            "seconds" to seconds,
        ),
    )
    pending.clear()
    showingNotice = false
  }

  // ───────────── hooks (MDDisplay, MDSession, Bridge) ─────────────

  /** A tap on the glasses. Returns true when the autopilot takes it (it does not go to Unity now). */
  internal fun onClick(id: String): Boolean {
    if (!active) return false
    Bridge.scope.launch { handleClick(id) }
    return true
  }

  /** Events Unity must not receive while the autopilot drives the display (they would be stale on return). */
  internal fun suppresses(type: String): Boolean =
      active && (type == "display.sent" || type == "display.sendFailed" || type.startsWith("video."))

  internal fun onVideoState(state: String) {
    if (!active || state != "ENDED") return
    Bridge.scope.launch {
      val s = currentKey?.let { screens[it] } ?: return@launch
      when (s.kind) {
        "video" -> s.next?.takeIf { screens.containsKey(it) }?.let { show(it, null) }
        "clips" -> {
          val clip = currentAction?.let { s.actions[it] }
          if (clip?.loop == true) {
            // Looping clips rest after a while without taps (the last frame stays).
            if (!idleExpired()) playClip(s, currentAction)
          } else if (currentAction != s.idle) {
            playClip(s, s.idle) // one-shot action ended: back to idle
          }
        }
      }
    }
  }

  internal fun onDisplayState(state: DisplayState) {
    // The display came back (e.g. reconnection) while Unity is paused: show the current screen again.
    if (active && state == DisplayState.STARTED) Bridge.scope.launch { show(currentKey, currentAction) }
  }

  /** The session ended (glasses removed, tap-and-hold, Disconnect...): hand the report to Unity right away. */
  internal fun onSessionStopped() {
    handler.removeCallbacks(engageTask)
    stopLoop()
    release()
  }

  // ───────────── driving the glasses ─────────────

  private suspend fun handleClick(id: String) {
    if (!active) {
      emit("display.click", json("id" to id)) // released in the meantime: Unity handles it
      return
    }
    lastInteraction = SystemClock.elapsedRealtime()
    if (id == NOTICE_BACK_ID) {
      showingNotice = false
      show(currentKey, currentAction)
      return
    }
    if (showingNotice) return
    val screen = currentKey?.let { screens[it] }
    val spec = screen?.clicks?.get(id)
    if (screen != null && spec != null) {
      if (spec.startsWith("screen:")) {
        val target = spec.removePrefix("screen:")
        if (screens.containsKey(target)) {
          handled++
          show(target, null)
          return
        }
      } else if (spec.startsWith("play:") && play(screen, spec.removePrefix("play:"))) {
        handled++
        return
      }
    }
    // Needs C#: keep it for when the app returns.
    pending += (currentKey ?: "") to id
    if (pending.size > MAX_PENDING) pending.removeAt(0)
    Log.i(Bridge.TAG, "[autopilot] Tap '$id' on '${currentKey ?: "?"}' needs the app: kept")
    if (notice.isNotEmpty()) showNotice()
  }

  private suspend fun show(key: String?, action: String?) {
    stopLoop()
    val s = key?.let { screens[it] }
    if (s == null) {
      // Content the autopilot does not know: Unity's last layout.
      changed = true
      MDDisplay.resendLast()
      return
    }
    currentKey = key
    when (s.kind) {
      "layout" -> {
        currentAction = null
        s.layout?.let { sendLayout(it) }
      }
      "video" -> {
        currentAction = null
        s.url?.let { playVideo(it) }
      }
      "frames" -> startFlipbook(s, action)
      "clips" -> playClip(s, action)
    }
  }

  private fun play(s: Screen, action: String): Boolean =
      when (s.kind) {
        "frames" ->
            if (s.actions[action]?.frames?.isNotEmpty() == true) {
              startFlipbook(s, action)
              true
            } else false
        "clips" ->
            if (s.actions[action]?.url != null) {
              Bridge.scope.launch { playClip(s, action) }
              true
            } else false
        else -> false
      }

  private fun hasFrames(s: Screen, action: String?) = action != null && s.actions[action]?.frames?.isNotEmpty() == true

  private fun startFlipbook(s: Screen, action: String?) {
    stopLoop()
    val layout = s.layout ?: return
    val slot = s.slot ?: return
    var current = action?.takeIf { hasFrames(s, it) } ?: s.idle?.takeIf { hasFrames(s, it) } ?: return
    currentAction = current
    loopJob =
        Bridge.scope.launch {
          var start = SystemClock.elapsedRealtime()
          var last = -1
          while (isActive) {
            val clip = s.actions[current] ?: break
            val now = SystemClock.elapsedRealtime()
            // Frames are picked by time: a slow link skips frames instead of slowing the animation down.
            var index = ((now - start) * clip.fps / 1000f).toInt()
            if (index >= clip.frames.size) {
              if (clip.loop) index %= clip.frames.size
              else {
                val idle = s.idle
                if (idle != null && idle != current && hasFrames(s, idle)) {
                  current = idle
                  currentAction = idle
                  start = now
                  last = -1
                  continue
                }
                index = clip.frames.size - 1
              }
            }
            if (index != last) {
              val uri = frames[clip.frames[index]]?.await()
              if (uri != null) {
                slot.put("uri", uri)
                sendLayout(layout)
              }
              last = index
            }
            // Looping animations rest after a while without taps: the display sleeps and each frame costs Bluetooth.
            if (clip.loop && idleExpired()) break
            delay((500f / clip.fps.coerceAtLeast(0.5f)).toLong().coerceIn(20L, 250L))
          }
        }
  }

  private suspend fun playClip(s: Screen, action: String?) {
    val name = action?.takeIf { s.actions[it]?.url != null } ?: s.idle?.takeIf { s.actions[it]?.url != null } ?: return
    currentAction = name
    playVideo(s.actions.getValue(name).url!!)
  }

  private suspend fun sendLayout(root: JSONObject) {
    changed = true
    MDDisplay.sendInternal(root)
  }

  private suspend fun playVideo(url: String) {
    changed = true
    MDDisplay.playVideoInternal(url)
  }

  private fun idleExpired() = idleLoopMs > 0 && SystemClock.elapsedRealtime() - lastInteraction > idleLoopMs

  private suspend fun showNotice() {
    stopLoop()
    showingNotice = true
    val root =
        JSONObject()
            .put("type", "flex")
            .put("direction", "COLUMN")
            .put("alignment", "CENTER")
            .put("crossAlignment", "CENTER")
            .put("gap", 20)
            .put("padding", 32)
            .put(
                "children",
                JSONArray()
                    .put(JSONObject().put("type", "icon").put("icon", "PHONE").put("iconStyle", "OUTLINE"))
                    .put(JSONObject().put("type", "text").put("text", notice).put("style", "BODY").put("color", "PRIMARY"))
                    .put(
                        JSONObject()
                            .put("type", "button")
                            .put("label", noticeBack)
                            .put("style", "PRIMARY")
                            .put("icon", "ARROW_LEFT")
                            .put("primary", true)
                            .put("clickId", NOTICE_BACK_ID)
                    ),
            )
    sendLayout(root)
  }

  private fun stopLoop() {
    loopJob?.cancel()
    loopJob = null
  }

  // ───────────── package ─────────────

  private fun parsePackage(root: JSONObject): Map<String, Screen> {
    val result = HashMap<String, Screen>()
    val all = root.optJSONObject("screens") ?: return result
    for (key in all.keys()) {
      val s = all.optJSONObject(key) ?: continue
      val layout = s.optJSONObject("layout")
      val clicks = HashMap<String, String>()
      s.optJSONObject("clicks")?.let { c -> for (id in c.keys()) clicks[id] = c.optString(id) }
      val actions = HashMap<String, Action>()
      s.optJSONObject("actions")?.let { a ->
        for (name in a.keys()) {
          val o = a.optJSONObject(name) ?: continue
          val list = o.optJSONArray("frames")
          val keys = if (list == null) emptyList() else (0 until list.length()).map { list.getString(it) }
          actions[name] = Action(o.optDouble("fps", 6.0).toFloat(), o.optBoolean("loop", true), keys, o.optString("url").ifEmpty { null })
        }
      }
      result[key] =
          Screen(
              kind = s.optString("kind"),
              layout = layout,
              slot = layout?.let { findSlot(it) },
              clicks = clicks,
              url = s.optString("url").ifEmpty { null },
              next = s.optString("next").ifEmpty { null },
              idle = s.optString("idle").ifEmpty { null },
              actions = actions,
          )
    }
    return result
  }

  private fun findSlot(node: JSONObject): JSONObject? {
    if (node.optString("uri") == FRAME_SLOT) return node
    val children = node.optJSONArray("children") ?: return null
    for (i in 0 until children.length()) children.optJSONObject(i)?.let { c -> findSlot(c)?.let { return it } }
    return null
  }
}
