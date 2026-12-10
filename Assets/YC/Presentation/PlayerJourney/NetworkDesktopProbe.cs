#if DEVELOPMENT_BUILD || UNITY_EDITOR || YC_EOS_ACCEPTANCE || YC_CROSSPLAY_TABLET || YC_CROSSPLAY_FIXTURE
using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.SceneManagement;
using UnityEngine.UI;

namespace YC.PlayerJourney
{
    // 夹具程序集不依赖具体联机后端；后端只发布诊断是否仍有效及首次失败原因。
    public static class NetworkProbeDiagnostics
    {
        private static int observationEnabled;
        private static string observationError;
        public static bool ObservationEnabled => Volatile.Read(ref observationEnabled) != 0;
        public static string ObservationError => Volatile.Read(ref observationError);
        public static void PublishObservationState(bool enabled, string error = null)
        {
            if (error != null) Interlocked.CompareExchange(ref observationError, error, null);
            Volatile.Write(ref observationEnabled, enabled ? 1 : 0);
        }
    }

    public static class NetworkProbeMapControl
    {
        private static Func<string, Func<GameObject, bool>, string> panHandler;
        public static void RegisterPanHandler(Func<string, Func<GameObject, bool>, string> handler) => panHandler = handler;
        public static void UnregisterPanHandler(Func<string, Func<GameObject, bool>, string> handler)
        {
            if (panHandler == handler) panHandler = null;
        }
        internal static string TryPan(string mode, Func<GameObject, bool> isReachable) =>
            panHandler != null ? panHandler(mode, isReachable) : "地图控制器不可用";
    }

    // 双机验收通过各自的可见窗口操作。结果中的实例号只用于在下一次点击前重新验证命中。
    internal sealed class NetworkDesktopProbe : MonoBehaviour
    {
        [Serializable] private class Request { public int seq, target, destination; public string action, text; }
        [Serializable] private class Control { public int id; public string name, caption, marker; }
        [Serializable] private class Reply
        {
            public int seq;
            public long inputTick, observedTick, frequency;
            public string scene, error;
            public bool observationEnabled;
            public string observationError;
            public Control[] controls;
            public string[] captions;
        }
        private readonly PlayerPointerDriver pointer = new PlayerPointerDriver();
        private readonly Dictionary<int, GameObject> lastTargets = new Dictionary<int, GameObject>();
        private string directory;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        private static void Begin()
        {
#if YC_CROSSPLAY_FIXTURE
            return;
#else
#if UNITY_ANDROID && YC_CROSSPLAY_TABLET
            var path = TabletProbeLink.DirectoryPath;
            Directory.CreateDirectory(path);
            TabletProbeLink.Attach(path);
#elif YC_EOS_ACCEPTANCE
            if (EosAcceptanceRun.Root == null) return;
            var path = Path.Combine(EosAcceptanceRun.Root, "probe-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(path);
#else
            const string prefix = "--yc-network-desktop-probe=";
            var arg = Environment.GetCommandLineArgs().FirstOrDefault(s => s.StartsWith(prefix, StringComparison.Ordinal));
            if (arg == null || !Path.IsPathRooted(arg.Substring(prefix.Length))) return;
            var path = Path.GetFullPath(arg.Substring(prefix.Length));
            if (!Directory.Exists(path)) return;
#endif
            var host = new GameObject(nameof(NetworkDesktopProbe));
            DontDestroyOnLoad(host);
            host.AddComponent<NetworkDesktopProbe>().directory = path;
#endif
        }

        private GameObject ResolveTarget(int id)
        {
            if (id != 0 && lastTargets.TryGetValue(id, out var cached) &&
                cached != null && cached.activeInHierarchy && PlayerPointerDriver.Reachable(cached))
                return cached;
            return Targets().FirstOrDefault(x => x.GetInstanceID() == id);
        }

        private static readonly List<GameObject> ScratchTargets = new List<GameObject>(128);
        private static readonly HashSet<int> ScratchSeenIds = new HashSet<int>();

        private static GameObject[] Targets()
        {
            ScratchTargets.Clear();
            ScratchSeenIds.Clear();
            var behaviours = FindObjectsOfType<MonoBehaviour>();
            for (var i = 0; i < behaviours.Length; i++)
            {
                var c = behaviours[i];
                if (c == null || !c.isActiveAndEnabled) continue;
                if (!(c is IPointerClickHandler || c is IDragHandler || c is IDropHandler || c is PlayerAutomationId)) continue;
                var go = c.gameObject;
                if (ScratchSeenIds.Add(go.GetInstanceID()) && PlayerPointerDriver.Reachable(go))
                    ScratchTargets.Add(go);
            }
            return ScratchTargets.ToArray();
        }
        private static string PathName(Transform t) => t.parent == null ? t.name : PathName(t.parent) + "/" + t.name;

        private static IEnumerator ObservePointer(IEnumerator gesture, Reply reply)
        {
            while (true)
            {
                bool moved;
                try { moved = gesture.MoveNext(); }
                catch (Exception error) when (error is InvalidOperationException || error is MissingReferenceException)
                {
                    reply.error = error.Message;
                    moved = false;
                }
                if (!moved) yield break;
                yield return gesture.Current;
            }
        }

        private IEnumerator Start()
        {
            var last = 0;
            var input = Path.Combine(directory, "request.json");
            while (true)
            {
                yield return new WaitForSecondsRealtime(.02f);
                if (!File.Exists(input)) continue;
                Request request;
                try { request = JsonUtility.FromJson<Request>(File.ReadAllText(input)); }
                catch (Exception e) when (e is IOException || e is UnauthorizedAccessException || e is ArgumentException) { continue; }
                if (request == null || request.seq <= last) continue;
                last = request.seq;
                var reply = new Reply { seq = last, frequency = System.Diagnostics.Stopwatch.Frequency };
                if (request.action == "capture") ScreenCapture.CaptureScreenshot(Path.Combine(directory, "screen-" + last + ".png"));
                else if (request.action == "pan")
                {
                    var panError = NetworkProbeMapControl.TryPan(request.text ?? "focus_interactive", PlayerPointerDriver.Reachable);
                    if (!string.IsNullOrEmpty(panError)) reply.error = panError;
                }
#if UNITY_ANDROID && YC_CROSSPLAY_TABLET
                else if (request.action == "lab-route-relay" || request.action == "lab-route-auto" || request.action == "lab-route-direct" ||
                    request.action == "lab-retry-on" || request.action == "lab-retry-off" ||
                    request.action == "lab-timing-on" || request.action == "lab-timing-off" ||
                    request.action == "lab-memory-on" || request.action == "lab-memory-off")
                {
                    if (SceneManager.GetActiveScene().name != "StartScene") reply.error = "请回到主菜单后设置下次对局";
                    else if (request.action.StartsWith("lab-route-", StringComparison.Ordinal))
                    {
                        TabletProbeLink.ForceRelayForNextRoom = request.action == "lab-route-relay";
                        TabletProbeLink.DirectOnlyForNextRoom = request.action == "lab-route-direct";
                    }
                    else if (request.action.StartsWith("lab-retry-", StringComparison.Ordinal))
                        TabletProbeLink.UseReliableRetryForNextRoom = request.action == "lab-retry-on";
                    else if (request.action.StartsWith("lab-memory-", StringComparison.Ordinal))
                        TabletProbeLink.MeasureMemoryForNextGame = request.action == "lab-memory-on";
                    else TabletProbeLink.MeasureOwnerForNextGame = request.action == "lab-timing-on";
                }
#endif
                else if (request.action != "inspect")
                {
                    var target = ResolveTarget(request.target);
                    reply.inputTick = System.Diagnostics.Stopwatch.GetTimestamp();
                    if (target == null) reply.error = "目标已不可操作";
                    else if (request.action == "click") yield return ObservePointer(pointer.Click(target), reply);
                    else if (request.action == "drag")
                    {
                        var end = ResolveTarget(request.destination);
                        if (end != null) yield return ObservePointer(pointer.Drag(target, end), reply); else reply.error = "落点已不可达";
                    }
                    else if (request.action == "enter" && target.TryGetComponent<InputField>(out var field))
                    {
                        var desiredText = request.text ?? string.Empty;
                        if (TouchScreenKeyboard.isSupported)
                        {
                            field.DeactivateInputField();
                            field.text = desiredText;
                            field.ForceLabelUpdate();
                            if (field.text != desiredText) reply.error = "输入框没有接收完整文本";
                        }
                        else
                        {
                            yield return ObservePointer(pointer.Click(target), reply);
                            yield return null;
                            if (string.IsNullOrEmpty(reply.error) && field != null)
                            {
                                field.ProcessEvent(Event.KeyboardEvent("^a"));
                                foreach (var ch in desiredText) field.ProcessEvent(new Event { type = EventType.KeyDown, character = ch });
                                field.ForceLabelUpdate();
                                if (field.text != desiredText) reply.error = "输入框没有接收完整文本";
                            }
                        }
                    }
                    else reply.error = "无法执行此控件动作";
                }
                yield return null;
                reply.scene = SceneManager.GetActiveScene().name;
                reply.observationEnabled = NetworkProbeDiagnostics.ObservationEnabled;
                reply.observationError = NetworkProbeDiagnostics.ObservationError;
                var currentTargets = Targets();
                lastTargets.Clear();
                for (var i = 0; i < currentTargets.Length; i++)
                    lastTargets[currentTargets[i].GetInstanceID()] = currentTargets[i];
                reply.controls = currentTargets.Select(go => new Control { id = go.GetInstanceID(), name = PathName(go.transform),
                    marker = go.GetComponent<PlayerAutomationId>()?.Id,
                    caption = string.Join(" ", go.GetComponentsInChildren<Text>().Where(t => t.isActiveAndEnabled).Select(t => t.text)) }).ToArray();
                reply.observedTick = System.Diagnostics.Stopwatch.GetTimestamp();
                reply.captions = FindObjectsOfType<Text>().Where(t => t.isActiveAndEnabled && t.canvas && t.canvas.isActiveAndEnabled &&
                    t.canvasRenderer.GetInheritedAlpha() > .01f && !string.IsNullOrWhiteSpace(t.text))
                    .Select(t => t.text).Distinct().ToArray();
                var output = Path.Combine(directory, "ack-" + last + ".json");
                var tmp = output + ".tmp";
                File.WriteAllText(tmp, JsonUtility.ToJson(reply));
                File.Move(tmp, output);
            }
        }
    }
}
#endif
