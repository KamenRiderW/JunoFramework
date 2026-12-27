using UnityEngine;

namespace JunoFramework.Dev
{
    /// <summary>
    /// 判断有没有在画面左上角连点够次数：够了就打开或关上开发者面板，开发者模式关着时也能用。
    /// 隐藏操作的判定：在安全区左上角的方块里，WindowSeconds 秒内连点 RequiredTaps 次。
    /// 纯逻辑、不读输入，由 DevOverlay 喂点击数据，便于单独测试。
    /// </summary>
    public sealed class CornerTapDetector
    {
        public const int RequiredTaps = 5;
        public const float WindowSeconds = 2f;

        /// <summary>角落方块的边长占安全区短边的比例。</summary>
        public const float CornerFraction = 0.2f;

        readonly float[] _times = new float[RequiredTaps];
        int _count;

        /// <param name="position">点击的屏幕坐标，左下角为原点（与 GameInput.TryGetPointerDown 一致）。</param>
        /// <param name="safeArea">Screen.safeArea。</param>
        /// <param name="time">点击时刻（秒），用不受 timeScale 影响的时间。</param>
        /// <returns>true 表示本次点击触发了隐藏操作（计数随之清零）。</returns>
        public bool Tap(Vector2 position, Rect safeArea, float time)
        {
            if (!IsInCorner(position, safeArea))
            {
                // 点到别处就重新计数，避免正常游戏中零散的点击凑够次数。
                _count = 0;
                return false;
            }

            // 丢掉超出时间窗口的旧点击。
            int kept = 0;
            for (int i = 0; i < _count; i++)
            {
                if (time - _times[i] <= WindowSeconds)
                    _times[kept++] = _times[i];
            }
            _count = kept;

            _times[_count++] = time;
            if (_count < RequiredTaps) return false;

            _count = 0;
            return true;
        }

        public void Reset() => _count = 0;

        public static bool IsInCorner(Vector2 position, Rect safeArea)
        {
            float size = Mathf.Min(safeArea.width, safeArea.height) * CornerFraction;
            return position.x >= safeArea.xMin && position.x <= safeArea.xMin + size
                && position.y <= safeArea.yMax && position.y >= safeArea.yMax - size;
        }
    }
}
