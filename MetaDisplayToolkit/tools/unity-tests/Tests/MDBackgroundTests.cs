using System.Collections;
using MetaDisplay;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.TestTools;

/// <summary>
/// Phone screen off / app in the background, in the Editor simulation: keep-alive service and the autopilot that
/// drives the glasses while Unity is paused (run MDTestRunner.Demo and MDTestRunner.Avatar first).
/// </summary>
public class MDBackgroundTests
{
    /// <summary>Waits by real time (batchmode runs thousands of frames per second).</summary>
    static IEnumerator WaitUntil(System.Func<bool> condition, float seconds = 5f)
    {
        float end = Time.realtimeSinceStartup + seconds;
        while (!condition() && Time.realtimeSinceStartup < end) yield return null;
    }

    static string Json => MetaGlassesDisplay.LastLayoutJson ?? "";
    static string Package => MetaAutopilot.LastPackageJson ?? "";

    static MetaAutopilotReport? s_Report;
    static void OnReleased(MetaAutopilotReport r) => s_Report = r;

    /// <summary>Puts the simulated app in the background, runs the taps on the glasses, brings it back.</summary>
    static IEnumerator Background(params string[] taps)
    {
        s_Report = null;
        MetaEditorSimulation.SimulateBackground();
        Assert.IsTrue(MetaEditorSimulation.IsInBackground);
        foreach (var id in taps)
        {
            MetaEditorSimulation.SimulateGlassesTap(id);
            yield return null;
        }
        MetaEditorSimulation.SimulateForeground();
        yield return WaitUntil(() => s_Report != null);
        Assert.IsNotNull(s_Report, "autopilot.released reached Unity");
        Debug.Log("MDTEST background: " + s_Report);
    }

    [UnityTest]
    public IEnumerator SampleScene_AutopilotDrivesTheScreensInTheBackground()
    {
        SceneManager.LoadScene("MetaDisplayDemo");
        yield return null;
        yield return WaitUntil(() => MetaGlassesDisplay.IsReady && GlassesScreen.Current != null);
        // Sends and failures seen by Unity after each return
        int sent = 0, failed = 0;
        System.Action<int> onSent = _ => sent++;
        System.Action<int, MetaError> onFailed = (_, e) => { failed++; Debug.Log("MDTEST send failed: " + e); };
        MetaAutopilot.Released += OnReleased;
        try
        {
            Assert.AreEqual("Home", GlassesScreen.Current.name);
            Assert.IsTrue(MetaKeepAlive.Enabled, "sample scene turns the keep-alive on");
            yield return WaitUntil(() => MetaKeepAlive.IsRunning);
            Assert.IsTrue(MetaKeepAlive.IsRunning, "service runs while the session is on");
            Assert.IsTrue(MetaAutopilot.Enabled, "sample scene turns the autopilot on");
            Assert.AreEqual(MetaAutopilot.PendingClickPolicy.RunAll, MetaAutopilot.PendingClicks);
            Assert.AreEqual("home", MetaAutopilot.CurrentScreen);

            // Package: every screen, navigation buttons as background actions, "+1" left to C#
            yield return WaitUntil(() => Package.Contains("\"c0\":\"screen:counter\""));
            Debug.Log("MDTEST package: " + Package);
            StringAssert.Contains("\"home\":{\"kind\":\"layout\"", Package);
            StringAssert.Contains("\"c1\":\"screen:about\"", Package);
            StringAssert.Contains("\"c1\":\"screen:home\"", Package);
            StringAssert.Contains("Taps: 0", Package);

            MetaGlassesDisplay.Sent += onSent;
            MetaGlassesDisplay.SendFailed += onFailed;

            // 0) Background and back without touching the glasses: nothing to re-send (it would supersede Unity's sends)
            yield return Background();
            Assert.AreEqual("home", s_Report.Value.Screen);
            Assert.AreEqual(0, s_Report.Value.Handled + s_Report.Value.Pending);
            for (int i = 0; i < 5; i++) yield return null;
            Assert.AreEqual(0, sent, "no re-send when the bridge did not change the display");

            // 1) Home -> "Counter" (bridge navigates) -> "+1" (needs C#: kept, run on return)
            string before = Json;
            yield return Background("c0", "c0");
            Assert.AreEqual("counter", s_Report.Value.Screen);
            Assert.AreEqual(1, s_Report.Value.Handled, "navigation handled by the bridge");
            Assert.AreEqual(1, s_Report.Value.Pending, "+1 needed the app");
            Assert.AreEqual(1, s_Report.Value.PendingRun, "RunAll");
            Assert.Greater(sent, 0, "the bridge changed the display: Unity shows its screen again");
            Assert.AreEqual("Counter", GlassesScreen.Current.name, "Unity continues where the bridge left the glasses");
            Assert.AreNotEqual(before, Json);
            StringAssert.Contains("Taps: 1", Json);
            Assert.IsFalse(MetaAutopilot.IsActive);
            Assert.AreEqual(s_Report.Value.Screen, MetaAutopilot.LastReport.Screen);

            // 2) Discard: "+1" is dropped, "Back" is handled by the bridge
            MetaAutopilot.PendingClicks = MetaAutopilot.PendingClickPolicy.Discard;
            yield return Background("c0", "c1");
            Assert.AreEqual("home", s_Report.Value.Screen);
            Assert.AreEqual(1, s_Report.Value.Handled);
            Assert.AreEqual(1, s_Report.Value.Pending);
            Assert.AreEqual(0, s_Report.Value.PendingRun, "Discard");
            Assert.AreEqual("Home", GlassesScreen.Current.name);
            MetaGlassesDisplay.SimulateClick("c0");
            yield return null;
            Assert.AreEqual("Counter", GlassesScreen.Current.name);
            StringAssert.Contains("Taps: 1", Json, "discarded tap did not run");

            // 3) RunLast on a tap the bridge cannot resolve twice
            MetaAutopilot.PendingClicks = MetaAutopilot.PendingClickPolicy.RunLast;
            yield return Background("c0", "c0");
            Assert.AreEqual(2, s_Report.Value.Pending);
            Assert.AreEqual(1, s_Report.Value.PendingRun, "RunLast");
            StringAssert.Contains("Taps: 2", Json);

            // 4) Autopilot off: taps wait in the queue and reach Unity when it runs again
            MetaAutopilot.Disable();
            s_Report = null;
            MetaEditorSimulation.SimulateBackground();
            MetaEditorSimulation.SimulateGlassesTap("c0");
            yield return null;
            yield return null;
            StringAssert.Contains("Taps: 2", Json, "nothing runs while the app is in the background");
            MetaEditorSimulation.SimulateForeground();
            yield return WaitUntil(() => Json.Contains("Taps: 3"));
            StringAssert.Contains("Taps: 3", Json, "queued tap delivered on return");
            Assert.IsNull(s_Report, "no autopilot report without the autopilot");

            // 5) The session ends while the app is in the background (glasses removed, tap-and-hold...)
            MetaAutopilot.Enable(MetaAutopilot.PendingClickPolicy.Discard);
            yield return null;
            s_Report = null;
            failed = 0;
            MetaEditorSimulation.SimulateBackground();
            MetaEditorSimulation.SimulateGlassesTap("c0");
            MetaWearables.StopSession();
            yield return null;
            MetaEditorSimulation.SimulateForeground();
            yield return WaitUntil(() => s_Report != null);
            Assert.IsNotNull(s_Report, "report sent when the session ended");
            Assert.AreEqual(1, s_Report.Value.Pending);
            Assert.AreEqual(0, s_Report.Value.PendingRun);
            for (int i = 0; i < 5; i++) yield return null;
            Assert.AreEqual(0, failed, "nothing re-sent to a session that ended");
            Assert.AreEqual(SessionState.Stopped, MetaWearables.Session);
            yield return WaitUntil(() => !MetaKeepAlive.IsRunning);
            Assert.IsFalse(MetaKeepAlive.IsRunning, "service stops with the session");
            Debug.Log("MDTEST background demo: OK");
        }
        finally
        {
            MetaAutopilot.Released -= OnReleased;
            MetaGlassesDisplay.Sent -= onSent;
            MetaGlassesDisplay.SendFailed -= onFailed;
        }
    }

    [UnityTest]
    public IEnumerator AvatarScene_AutopilotPlaysBakedFramesInTheBackground()
    {
        SceneManager.LoadScene("MetaDisplayAvatarDemo");
        yield return null;
        yield return WaitUntil(() => MetaGlassesDisplay.IsReady);
        var view = Object.FindAnyObjectByType<Glasses3DView>();
        Assert.IsNotNull(view, "Glasses3DView");
        MetaAutopilot.Released += OnReleased;
        try
        {
            Assert.IsTrue(MetaAutopilot.Enabled, "avatar scene turns the autopilot on");
            Assert.AreEqual(Glasses3DStrategy.LiveFrames, view.strategy);

            // Live frames need Unity: the view bakes every pose so the bridge can play them alone
            yield return WaitUntil(() => view.Metrics.FramesSent > 0 && !view.IsBaking && view.HasBaked("wave"), 20f);
            Assert.IsTrue(view.HasBaked("wave"), "baked for the background");
            string key = view.AutopilotKey;
            yield return WaitUntil(() => Package.Contains("frames/" + key + "/wave/0"));
            Debug.Log("MDTEST package 3d: " + (Package.Length > 600 ? Package.Substring(0, 600) + "..." : Package));
            StringAssert.Contains("\"" + key + "\":{\"kind\":\"frames\"", Package);
            StringAssert.Contains("@@frame@@", Package);
            StringAssert.Contains("\"c0\":\"play:wave\"", Package);
            StringAssert.Contains("\"idle\":\"idle\"", Package);
            StringAssert.DoesNotContain("data:image", Package, "frames go by key, not inside the package");
            Assert.AreEqual(key, MetaAutopilot.CurrentScreen);

            // "Wave" on the glasses while the app is in the background: played by the bridge
            yield return Background("c0");
            Assert.AreEqual(key, s_Report.Value.Screen);
            Assert.AreEqual("wave", s_Report.Value.Action);
            Assert.AreEqual(1, s_Report.Value.Handled);
            Assert.AreEqual(0, s_Report.Value.Pending);
            Assert.AreEqual("wave", view.CurrentAction, "Unity continues the action the bridge was playing");
            Assert.IsTrue(view.IsShowing);
            int sent = view.Metrics.FramesSent;
            yield return WaitUntil(() => view.Metrics.FramesSent > sent);
            Assert.Greater(view.Metrics.FramesSent, sent, "live frames resume");

            // Web App strategy: nothing to export (it runs on the glasses by itself)
            view.SetStrategy(Glasses3DStrategy.WebApp);
            yield return WaitUntil(() => !Package.Contains(key), 3f);
            StringAssert.DoesNotContain(key, Package);

            MetaWearables.StopSession();
            yield return null;
            yield return null;
            Debug.Log("MDTEST background avatar: OK");
        }
        finally
        {
            MetaAutopilot.Released -= OnReleased;
        }
    }
}
