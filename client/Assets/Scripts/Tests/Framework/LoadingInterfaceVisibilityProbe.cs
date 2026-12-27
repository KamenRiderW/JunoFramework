using JunoFramework.Game;
using JunoFramework.Game.Contracts;
using UnityEngine;

namespace JunoFramework.Tests
{
    /// <summary>
    /// 测试用逐帧探针：加载界面可见期间每帧统计激活的测试界面窗口数，记录空白帧和双活帧。
    /// 挂在测试驱动物体上，在 LateUpdate 采样。
    /// </summary>
    public sealed class LoadingInterfaceVisibilityProbe : MonoBehaviour
    {
        /// <summary>是否正在记录。</summary>
        public bool Recording;

        /// <summary>记录期间采样到的可见加载帧数。</summary>
        public int Frames;

        /// <summary>非公共界面激活时却没有任何可见测试窗口的帧数（空白帧）。</summary>
        public int BlankFrames;

        /// <summary>同时有多个可见测试窗口的帧数（双活帧）。</summary>
        public int DoubleFrames;

        /// <summary>记录期间见过的最大同时可见测试窗口数。</summary>
        public int MaxActive;

        /// <summary>记录期间是否见过非公共界面激活。</summary>
        public bool SeenNonPublic;

        public void ResetCounters()
        {
            Frames = 0;
            BlankFrames = 0;
            DoubleFrames = 0;
            MaxActive = 0;
            SeenNonPublic = false;
        }

        void LateUpdate()
        {
            if (!Recording) return;
            LoadingScreen screen = LoadingScreen.Instance;
            if (screen == null || !screen.IsVisible) return;
            Frames++;
            int active = 0;
            TestLoadingInterfaceWindow[] windows = FindObjectsOfType<TestLoadingInterfaceWindow>();
            for (int i = 0; i < windows.Length; i++)
            {
                if (windows[i] != null && windows[i].gameObject.activeInHierarchy) active++;
            }
            if (active > MaxActive) MaxActive = active;
            if (active > 1) DoubleFrames++;
            if (screen.ActiveInterfaceId != LoadingInterfaceRegistry.FrameworkPublic)
            {
                SeenNonPublic = true;
                if (active != 1) BlankFrames++;
            }
        }
    }
}
