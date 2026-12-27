using System;
using System.Collections.Generic;
using System.Runtime.ExceptionServices;

namespace JunoFramework.Tests
{
    /// <summary>
    /// 游戏侧测试环境的钩子：签到弹窗、玩法失焦暂停这些只有 Gameplay 程序集认识的全局状态。
    /// 框架程序集只定义接口和注册表，不引用 Gameplay；游戏测试的 provider 在 Register 时登记实现。
    /// </summary>
    public interface ITestEnvironmentHooks
    {
        /// <param name="tag">打日志用的前缀，比如 "[SmokeTestRunner]"。</param>
        /// <param name="stopGameplayAutoPause">关掉玩法场景失焦时的自动暂停（巡检要关；冒烟测试各组自己处理）。</param>
        void Configure(string tag, bool stopGameplayAutoPause);

        void Restore();
    }

    /// <summary>
    /// 登录 SDK 的测试钩子：Login 的实现只在可选模块/可选测试程序集里，框架测试只通过这个接口换假 SDK，
    /// 不认识登录 SDK 的实现类型（3b-B）。没登记时（offline 等没有 Login 模块的构建）什么都不做。
    /// </summary>
    public interface ITestEnvironmentLoginSdk
    {
        /// <summary>这个构建里有没有登录 SDK。</summary>
        bool HasSdk { get; }

        /// <summary>当前 SDK 是不是已经是假的（是的话不用换）。</summary>
        bool IsFake { get; }

        /// <summary>当前 SDK 的名字（打日志用）。</summary>
        string CurrentName { get; }

        /// <summary>换成假 SDK，返回换下来的 SDK（本来就是假的时返回 null）。</summary>
        object SwapToFake();

        /// <summary>把换下来的 SDK 放回去（可以重复调）。</summary>
        void Restore(object previous);
    }

    /// <summary>已登记的登录 SDK 测试钩子；只支持一个（可选测试程序集登记）。</summary>
    public static class TestEnvironmentLoginSdks
    {
        static ITestEnvironmentLoginSdk _hook;

        /// <summary>登记实现；同类型再登记会替换（Reset 后重新找 provider 时不会叠加）。</summary>
        public static void Register(ITestEnvironmentLoginSdk hook) => _hook = hook;

        /// <summary>测试程序集重新登记前清空（关掉 Domain Reload 时不留上一次的实例）。</summary>
        public static void Clear() => _hook = null;

        /// <summary>有没有登记实现；框架-only 副本里是 false。</summary>
        public static bool Registered => _hook != null;

        internal static bool HasSdk => _hook != null && _hook.HasSdk;

        internal static bool IsFake => _hook != null && _hook.IsFake;

        internal static string CurrentName => _hook?.CurrentName;

        internal static object SwapToFake() => _hook?.SwapToFake();

        internal static void Restore(object previous) => _hook?.Restore(previous);
    }

    /// <summary>已登记的游戏侧钩子；按登记顺序 Configure、反序 Restore。</summary>
    public static class TestEnvironmentHooks
    {
        static readonly List<ITestEnvironmentHooks> Registered = new List<ITestEnvironmentHooks>();
        static int _depth;

        /// <summary>登记一个钩子；同类型再登记会替换旧的（Reset 后重新找 provider 时不会叠加）。</summary>
        public static void Register(ITestEnvironmentHooks hooks)
        {
            if (hooks == null) return;
            for (int i = 0; i < Registered.Count; i++)
            {
                if (Registered[i].GetType() != hooks.GetType()) continue;
                Registered[i] = hooks;
                return;
            }
            Registered.Add(hooks);
        }

        /// <summary>已登记的数量；框架-only 副本里是 0。</summary>
        public static int Count => Registered.Count;

        /// <summary>测试程序集重新登记前清空（关掉 Domain Reload 时不留上一次的实例）。</summary>
        public static void Clear()
        {
            Registered.Clear();
            _depth = 0;
        }

        internal static void ConfigureAll(string tag, bool stopGameplayAutoPause)
        {
            if (_depth > 0)
            {
                _depth++;
                return;
            }
            _depth = 1;
            int configured = 0;
            try
            {
                for (; configured < Registered.Count; configured++)
                    Registered[configured].Configure(tag, stopGameplayAutoPause);
            }
            catch
            {
                // 配置到一半抛异常：把已经配置成功的按反序还原，再把深度归零，否则同一次 Play 里后面的 Configure 都会被当成嵌套调用。
                for (int i = configured - 1; i >= 0; i--)
                {
                    try { Registered[i].Restore(); }
                    catch { /* 保留原始的配置异常 */ }
                }
                _depth = 0;
                throw;
            }
        }

        internal static void RestoreAll()
        {
            if (_depth == 0) return;
            if (--_depth > 0) return;
            Exception first = null;
            for (int i = Registered.Count - 1; i >= 0; i--)
            {
                // 一个钩子还原失败也要把后面的钩子还原完，最后再把第一个异常抛出去。
                try { Registered[i].Restore(); }
                catch (Exception e) { if (first == null) first = e; }
            }
            if (first != null) ExceptionDispatchInfo.Capture(first).Throw();
        }
    }
}
