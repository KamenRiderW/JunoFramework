using JunoFramework.Core.Diagnostics;
using UnityEngine;

namespace JunoFramework.Game
{
    /// <summary>
    /// GameTime 的运行器，换场景不销毁：每帧核对时间和帧率的设置，量实际帧率和屏幕刷新率。
    /// GameTime 在第一个场景加载前创建它。每帧开头和结尾各核对一次时间和帧率参数（被绕过入口改掉的改回），
    /// 算最近一秒的实测帧率；桌面每隔一会儿看屏幕刷新率变了没有（换了显示器）；WebGL 启动后按浏览器的节奏量刷新率。
    /// </summary>
    [DefaultExecutionOrder(-32000)]
    sealed class GameTimeRunner : MonoBehaviour
    {
        const int WebGLSkipFrames = 30;
        const int WebGLSamples = 60;
        const float RefreshPollSeconds = 2f;

        float _windowStart;
        int _windowFrames;
        float _nextRefreshPoll;

#if UNITY_WEBGL && !UNITY_EDITOR
        readonly System.Collections.Generic.List<float> _samples = new System.Collections.Generic.List<float>();
        int _skipped;
#endif

        void Update()
        {
            GameTime.Watch();
            MeasureFrameRate();
            TrackRefreshRate();
        }

        void LateUpdate() => GameTime.Watch();

        // 切后台、拉下通知栏期间显示模式可能变了：回来时重新读支持的模式列表（原生手机上才读；GameTime.QueryRefreshRate）。
        void OnApplicationFocus(bool focus)
        {
            if (focus) GameTime.ForgetListedRefreshRates();
        }

        void OnApplicationPause(bool paused)
        {
            if (!paused) GameTime.ForgetListedRefreshRates();
        }

        void MeasureFrameRate()
        {
            float now = Time.realtimeSinceStartup;
            if (_windowFrames == 0) _windowStart = now;
            _windowFrames++;
            float elapsed = now - _windowStart;
            if (elapsed >= 1f)
            {
                GameTime.MeasuredFrameRate = (_windowFrames - 1) / elapsed;
                _windowFrames = 0;
            }
        }

        void TrackRefreshRate()
        {
#if UNITY_WEBGL && !UNITY_EDITOR
            // 浏览器不直接给刷新率：量出来之前帧率策略是"开垂直同步、跟刷新率"（浏览器按刷新率调度），这时的帧间隔就是刷新周期。
            // 跳过启动时的前几帧，只收 4–20 ms 的帧（页面在后台时浏览器停住，间隔会很大），取中位数再对齐到常见的刷新率。
            if (GameTime.DisplayRefreshRate > 0f) return;
            if (_skipped < WebGLSkipFrames)
            {
                _skipped++;
                return;
            }
            float dt = Time.unscaledDeltaTime;
            if (dt > 0.004f && dt < 0.02f) _samples.Add(dt);
            if (_samples.Count < WebGLSamples) return;
            _samples.Sort();
            float median = _samples[_samples.Count / 2];
            GameTime.SetDisplayRefreshRate(GameTime.SnapRefreshRate(1f / median));
            GameLog.Info($"[Time] Browser refresh rate measured: {GameTime.DisplayRefreshRate:F0} Hz (median frame {median * 1000f:F2} ms). Frame rate: {GameTime.Describe().Split('\n')[1].Trim()}");
#else
            if (Time.realtimeSinceStartup < _nextRefreshPoll) return;
            _nextRefreshPoll = Time.realtimeSinceStartup + RefreshPollSeconds;
            GameTime.SetDisplayRefreshRate(GameTime.QueryRefreshRate());
#endif
        }
    }
}
