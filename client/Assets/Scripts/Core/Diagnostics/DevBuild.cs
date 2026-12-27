namespace JunoFramework.Core.Diagnostics
{
    /// <summary>
    /// "现在是不是开发包"的判断：Unity 编辑器里和开发包里是 true，正式包里是 false。
    /// 它跟着编译开关走：和开发者功能、测试程序集的编译条件、
    /// 业务代码里的 #if UNITY_EDITOR || DEVELOPMENT_BUILD、GameLog.Info 的 [Conditional] 是同一个条件。
    /// 业务代码要按构建类型区分行为时用它（比如主界面去掉只给开发用的入口），不再用 Debug.isDebugBuild。
    /// 注意：只是"判断"，代码本身还在正式包里；只为测试存在的代码要用 #if 包起来，正式包里才没有。
    /// </summary>
    public static class DevBuild
    {
        public static bool Enabled =>
#if UNITY_EDITOR || DEVELOPMENT_BUILD
            true;
#else
            false;
#endif
    }
}
