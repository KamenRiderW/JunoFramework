#if UNITY_EDITOR || DEVELOPMENT_BUILD
// 只给开发包的开发者面板用：正式包里没有这个类型（出包前代码规矩会查以 Dev 开头的方法有没有包在编译开关里）。
using System;

namespace JunoFramework.Dev
{
    /// <summary>
    /// 开发者面板上的一组按钮：面板左边一列是分组，点了右边列出这一组的按钮；常用的几组也在这个文件里。
    /// 按名字认，名字一样就是同一组；
    /// 顺序号小的排在上面。常用的组在 DevGroups 里（写错名字编译不过）；热更代码要新的组自己 new 一个，不用发新包。
    /// </summary>
    public sealed class DevGroup
    {
        public string Name { get; }
        public int Order { get; }

        public DevGroup(string name, int order)
        {
            if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("Group name is null or empty.", nameof(name));
            Name = name;
            Order = order;
        }

        public override string ToString() => Name;
    }

    /// <summary>开发者面板上常用的组，按面板上从上到下的顺序。顺序号隔 100，热更代码加的组可以插在中间。</summary>
    public static class DevGroups
    {
        /// <summary>冒烟测试、大下载测试、试验场景、演示界面、回主场景、清下载缓存。</summary>
        public static readonly DevGroup TestsAndScenes = new DevGroup("Tests & Scenes", 100);

        /// <summary>看状态的：包、事件、时间、日志、界面栈、语言、表格、强更检查、性能显示。</summary>
        public static readonly DevGroup Status = new DevGroup("Status", 200);

        /// <summary>屏幕适配、显示设置、画质、渲染调试。</summary>
        public static readonly DevGroup ScreenAndGraphics = new DevGroup("Screen & Graphics", 300);

        public static readonly DevGroup Audio = new DevGroup("Audio", 400);

        public static readonly DevGroup Input = new DevGroup("Input", 500);

        /// <summary>连接、模拟断线，服务器的开发指令（踢掉、卡住、删会话）。</summary>
        public static readonly DevGroup Network = new DevGroup("Network", 600);

        /// <summary>登录失败的模拟、登录 SDK、广告。</summary>
        public static readonly DevGroup LoginAndSdk = new DevGroup("Login & SDK", 700);

        /// <summary>拨服务器的业务时间（全服）。</summary>
        public static readonly DevGroup ServerTime = new DevGroup("Server Time", 800);

        /// <summary>游戏自己的功能（成长、签到这类作弊和重置），框架拷走后由新项目自己登记。</summary>
        public static readonly DevGroup Gameplay = new DevGroup("Gameplay", 900);

        /// <summary>测量工具（测试程序集）。</summary>
        public static readonly DevGroup Benchmarks = new DevGroup("Benchmarks", 1000);
    }
}
#endif
