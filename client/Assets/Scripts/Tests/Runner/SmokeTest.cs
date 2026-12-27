using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using Cysharp.Threading.Tasks;
using JunoFramework.Game.UI;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;

namespace JunoFramework.Tests
{
    /// <summary>
    /// 冒烟测试用的公开合成账号与口令常量：只在本机开发服务器上由测试自动注册、结束时删除，不是任何线上服务的默认凭据。
    /// </summary>
    public static class PublicTestAccounts
    {
        public const string Password = "public-smoke-password";
        public const string Login = "public_smoke_login";
        public const string LoginSdkUser = "public_smoke_sdk";
        public const string LoginWaitUser = "public_smoke_sdkwait";
        public const string Growth = "public_smoke_growth";
        public const string GrowthDirect = "public_smoke_growth2";
        public const string UiWindow = "public_smoke_uiwin";
        public const string Daily = "public_smoke_daily";
        public const string DailyOther = "public_smoke_daily_b";
        public const string DailyDirect = "public_smoke_daily2";
        public const string DailyOffer = "public_smoke_daily3";
        public const string Net = "public_smoke_net";
        public const string NetPassword = "public-smoke-net-password";
        public const string PerfTour = "public_smoke_perftour";
        public const string SdkFakeUser = "public_smoke_sdkmode";
        public const string SdkSecondUser = "public_smoke_sdkmode2";
        public const string SdkNative = "public_smoke_native";
        public const string SdkNative2 = "public_smoke_native2";
        public const string SdkNativePassword = "public-smoke-native-password";
        public const string UiShotPrefix = "public_shots_";
    }

    /// <summary>
    /// 冒烟测试共用的检查和等待。每组测试的 Check 都转到这里：SmokeTestRunner 按这里打的那一行数每组的 PASS 和 FAIL，格式只写在这一处。
    /// 新的检查方式（比如失败时把预期值和实际值都打出来）加在这里，各组都能用。
    /// 等待都按真实时间算，不按帧数：Editor 失焦时帧率可能很高，几百帧一下就过了；也不受 timeScale 影响。
    /// </summary>
    public static class SmokeTest
    {
        /// <summary>打一行 "[组名] PASS: 说明"（Log）或 "[组名] FAIL: 说明"（Error）。</summary>
        public static void Check(string tag, bool ok, string message)
        {
            if (ok) Debug.Log($"{tag} PASS: {message}");
            else Debug.LogError($"{tag} FAIL: {message}");
        }

        /// <summary>
        /// 等条件成立，最多等 seconds 秒，等不到时打一条 FAIL（写明在哪里等的），返回成没成立。不用返回值的地方用这个：
        /// 不然等不到也不说，后面的检查失败了看不出是卡在哪。等到了什么都不打，所以不影响一组的 PASS 数。
        /// </summary>
        public static async UniTask<bool> WaitUntil(string tag, Func<bool> condition, float seconds, CancellationToken ct = default,
            [CallerMemberName] string caller = "", [CallerLineNumber] int line = 0)
        {
            bool ok = await WaitFor(condition, seconds, ct);
            if (!ok) Debug.LogError($"{tag} FAIL: timed out after {seconds:0.#} s waiting in {caller} (line {line})");
            return ok;
        }

        /// <summary>同 WaitUntil，但等不到时不打日志：返回值要放进 Check 的地方用这个（等不到由那项检查报出来）。</summary>
        public static async UniTask<bool> WaitFor(Func<bool> condition, float seconds, CancellationToken ct = default)
        {
            float deadline = Time.realtimeSinceStartup + seconds;
            while (!condition() && Time.realtimeSinceStartup < deadline)
                await UniTask.NextFrame(ct);
            return condition();
        }

        /// <summary>
        /// 在 rect 的这一点（本地坐标）点一下：和玩家一样经 EventSystem 的射线找最上面接点击的，发 pointerClick 给它（和它往上的）。
        /// 只覆盖"射线命中 + pointerClick"这一段：不模拟 pointerDown/pointerUp、拖动、按住和指针状态；要测这些的用例自己发对应事件。
        /// 返回射线打到的，什么都没打到返回 null；没有 EventSystem 或找不到 Canvas 时也返回 null（不抛异常）。
        /// accept：打到的不是想点的（比如还盖着过渡挡板）时不发点击，只返回打到的。
        /// </summary>
        public static GameObject RaycastClick(RectTransform rect, Vector2 local, Func<GameObject, bool> accept = null)
        {
            if (rect == null || EventSystem.current == null) return null;
            var canvas = rect.GetComponentInParent<Canvas>();
            if (canvas == null) return null;
            var root = canvas.rootCanvas;
            var camera = root.renderMode == RenderMode.ScreenSpaceOverlay ? null : root.worldCamera;
            var data = new PointerEventData(EventSystem.current) { position = RectTransformUtility.WorldToScreenPoint(camera, rect.TransformPoint(local)) };
            var hits = new List<RaycastResult>();
            EventSystem.current.RaycastAll(data, hits);
            if (hits.Count == 0) return null;
            var hit = hits[0].gameObject;
            if (accept != null && !accept(hit)) return hit;
            data.pointerPress = hit;
            ExecuteEvents.ExecuteHierarchy(hit, data, ExecuteEvents.pointerClickHandler);
            return hit;
        }

        /// <summary>经射线点 target 的中心：射线打到的是它（或它里面的东西）才发点击，返回点到没有。target 是 null 时返回 false。</summary>
        public static bool RaycastClick(RectTransform target)
        {
            if (target == null) return false;
            var hit = RaycastClick(target, target.rect.center, h => h.transform.IsChildOf(target));
            return hit != null && hit.transform.IsChildOf(target);
        }

        /// <summary>
        /// 和玩家一样点按钮的中心（经 EventSystem 的射线）：射线打到的是这个按钮（或它里面的东西）才算点到，返回点到没有。
        /// 刚打开的窗口、刚进的场景上面还盖着过渡挡板、Loading 或正在打开窗口时打到的是它们：等一等再点（最多 3 秒），一直被盖住就算没点到。
        /// 只发 pointerClick（见 RaycastClick），不模拟 down/up；没有 UiManager 的测试场景也能用。
        /// </summary>
        public static async UniTask<bool> PressAsync(Button button, CancellationToken ct = default)
        {
            float deadline = Time.realtimeSinceStartup + 3f;
            while (true)
            {
                if (button == null) return false;
                var rect = (RectTransform)button.transform;
                if (button.isActiveAndEnabled && !(UiManager.Instance != null && UiManager.Instance.IsOpeningWindow))
                {
                    var hit = RaycastClick(rect, rect.rect.center, h => h.transform.IsChildOf(button.transform));
                    if (hit != null && hit.transform.IsChildOf(button.transform)) return true;
                }
                if (Time.realtimeSinceStartup > deadline) return false;
                await UniTask.NextFrame(ct);
            }
        }

        /// <summary>
        /// 临时采集日志：构造时订阅 Application.logMessageReceived，Dispose 时退订（可以重复 Dispose）。
        /// **handler 只把行存进列表、绝不回显**：回显的文字可能再被自己收进来，越积越多（docs/modules/testing-and-dev-tools.md 的 78 GB 工作集事故）。
        /// 要回显先 Dispose（或 using 结束后）再打；Dispose 之后收到的日志不再进 Lines。
        /// 匹配都按消息的第一行（和 SmokeTestRunner 数 PASS/额外日志的口径一致）。
        /// </summary>
        public sealed class LogScope : IDisposable
        {
            public readonly struct LogLine
            {
                public readonly string Message;
                public readonly string FirstLine;
                public readonly LogType Type;

                public LogLine(string message, LogType type)
                {
                    Message = message ?? "";
                    int nl = Message.IndexOf('\n');
                    FirstLine = (nl >= 0 ? Message.Substring(0, nl) : Message).TrimEnd('\r');
                    Type = type;
                }
            }

            readonly List<LogLine> _lines = new List<LogLine>();
            bool _disposed;

            public LogScope()
            {
                Application.logMessageReceived += OnLog;
            }

            /// <summary>采集到的行（按收到的顺序）。只读；Dispose 前也可以看。</summary>
            public IReadOnlyList<LogLine> Lines => _lines;

            public bool IsDisposed => _disposed;

            /// <summary>采集到的条数（所有级别）。</summary>
            public int Total => _lines.Count;

            public int Count(LogType type)
            {
                int n = 0;
                foreach (var line in _lines)
                    if (line.Type == type) n++;
                return n;
            }

            /// <summary>第一行包含 contains 的条数（区分大小写的序号比较，和 string.Contains(string) 相同）。</summary>
            public int Count(string contains) => Count(line => line.FirstLine.IndexOf(contains, StringComparison.Ordinal) >= 0);

            public int Count(LogType type, string contains) =>
                Count(line => line.Type == type && line.FirstLine.IndexOf(contains, StringComparison.Ordinal) >= 0);

            public int Count(Func<LogLine, bool> predicate)
            {
                int n = 0;
                foreach (var line in _lines)
                    if (predicate(line)) n++;
                return n;
            }

            /// <summary>第一条匹配的行；没有时返回 null。</summary>
            public LogLine? First(Func<LogLine, bool> predicate)
            {
                foreach (var line in _lines)
                    if (predicate(line)) return line;
                return null;
            }

            /// <summary>第一行包含 contains 的第一条消息（完整消息）；没有时返回 null。</summary>
            public string FirstMatch(string contains) => First(line => line.FirstLine.IndexOf(contains, StringComparison.Ordinal) >= 0)?.Message;

            public string FirstMatch(LogType type, string contains) =>
                First(line => line.Type == type && line.FirstLine.IndexOf(contains, StringComparison.Ordinal) >= 0)?.Message;

            public void Dispose()
            {
                if (_disposed) return;
                _disposed = true;
                Application.logMessageReceived -= OnLog;
            }

            void OnLog(string message, string stackTrace, LogType type)
            {
                // 只记录，绝不在这里打日志：回显会被这次订阅再收进来（docs/modules/testing-and-dev-tools.md 的事故）。
                if (_disposed) return;
                _lines.Add(new LogLine(message, type));
            }
        }

    }
}
