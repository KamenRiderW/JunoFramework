using System;
using System.Runtime.CompilerServices;
using Cysharp.Threading.Tasks;

[assembly: InternalsVisibleTo("JunoFramework.Tests.Framework")]
[assembly: InternalsVisibleTo("JunoFramework.Tests.Gameplay")]

namespace JunoFramework.Game.Hot
{
    /// <summary>
    /// 场景流程的兼容门面（3a-2），原来的成员都保留、行为不变。
    /// 内部转发到三个更小的入口：<see cref="SceneFlow"/>（JunoFramework.Game，随包：通用场景路由、场景 key、MainAvailable、SceneLoader 测试缝）、
    /// <see cref="LoginFlow"/>（JunoFramework.Game.Hot：退出登录、回登录场景、回登录失败的兜底、结束这一次登录）、
    /// <see cref="QuitFlow"/>（JunoFramework.Game.Hot：退出游戏的确认框和退出动作）。
    /// 新代码可以直接用这三个；离线入口只用 SceneFlow + Application.Quit，不引用 LoginFlow / QuitFlow。
    /// 日志标签沿用 [GameFlow]（冒烟预期和文档按它计数）。
    /// </summary>
    public static class GameFlow
    {
        // 两个场景是框架约定、新项目提供的（FrameworkKeys）。
        public const string MainSceneKey = SceneFlow.MainSceneKey;
        public const string LoginSceneKey = SceneFlow.LoginSceneKey;

        // 退出确认的文字（文本表的 Common sheet）。
        public static string QuitTitle => QuitFlow.QuitTitle;
        public static string QuitMessage => QuitFlow.QuitMessage;
        public static string QuitButton => QuitFlow.QuitButton;
        public static string QuitCancelButton => QuitFlow.QuitCancelButton;

        /// <summary>
        /// 切场景用的动作（测试换成失败/挂起）：转发到 SceneFlow.SceneLoader。null 表示用默认的。只给门面和测试用。
        /// </summary>
        internal static Func<string, UniTask<bool>> SceneLoader
        {
            get => SceneFlow.SceneLoader;
            set => SceneFlow.SceneLoader = value;
        }

        public static bool IsInMain => SceneFlow.IsInMain;

        /// <summary>游戏能不能自己退出：安卓、桌面平台能；WebGL、iOS 不能。</summary>
        public static bool CanQuit => QuitFlow.CanQuit;

        /// <summary>退出动作，默认 Application.Quit（Editor 里它不起作用，只打日志）。测试替换成记录调用。</summary>
        public static Action QuitAction
        {
            get => QuitFlow.QuitAction;
            set => QuitFlow.QuitAction = value;
        }

        /// <summary>根场景的返回键：退出游戏的确认框（登录 SDK 有自己的退出框时弹 SDK 的）。</summary>
        public static bool RequestQuit() => QuitFlow.RequestQuit();

        /// <summary>登录成功后进入通用主场景。</summary>
        public static UniTask<bool> EnterMainAsync() => SceneFlow.EnterMainAsync();

        /// <summary>进入玩法场景。</summary>
        public static UniTask<bool> EnterGameplayAsync(string sceneKey) => SceneFlow.EnterGameplayAsync(sceneKey);

        /// <summary>回通用主场景（玩法场景结束时调用）。</summary>
        public static UniTask<bool> ReturnToMainAsync() => SceneFlow.ReturnToMainAsync();

        /// <summary>退出登录（SDK 登录的让 SDK 在后台登出），然后回登录场景。正在退出登录时再调用返回 false。</summary>
        public static UniTask<bool> LogoutAsync() => LoginFlow.LogoutAsync();

        /// <summary>回到登录场景（先结束这一次登录、断开连接）；单一 in-flight，失败重试一次。</summary>
        public static UniTask<bool> ReturnToLoginAsync() => LoginFlow.ReturnToLoginAsync();

        /// <summary>回登录两次都失败的最终兜底：问玩家重试 / 退出。</summary>
        public static UniTaskVoid ShowLoginFailureAsync() => LoginFlow.ShowLoginFailureAsync();

        /// <summary>结束这一次登录（结束 PlayerSession、断开连接）。</summary>
        public static void EndLogin() => LoginFlow.EndLogin();
    }
}
