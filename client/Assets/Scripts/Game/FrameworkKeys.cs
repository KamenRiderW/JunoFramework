namespace JunoFramework.Game
{
    /// <summary>
    /// 框架约定的 Addressables key 和 label：框架代码要用、新项目要提供的那些资源。
    /// 改成"框架约定的"。哪些资源：框架自己的字体、确认框这些随框架拷走；登录场景、主场景由新项目提供，docs/modules/assets-and-hot-update.md 的「分组、key 与标签」）。
    /// 随包代码只用这里的：生成的 AssetKeys / AssetLabels 归热更代码，每加一个资源都会变，放在随包代码里的话加资源就等于改了随包代码。
    /// 热更的框架代码用到游戏要提供的资源也用这里的，不用生成的 AssetKeys：拷走框架后 AssetKeys 按新项目的资源重新生成，没有的常量就编译不过。
    /// 常量名和 AssetKeys 里的一样。出包前的 key 和分组校验查这里的 key、label 都存在（第 12 条）。
    /// </summary>
    public static class FrameworkKeys
    {
        /// <summary>登录场景：Boot 之后进的第一个场景的默认值（Boot 场景里 Bootstrap 的字段才是实际用的），回到登录界面时切的场景（GameFlow）。</summary>
        public const string Scene_Login = "Scene/Login";

        /// <summary>主场景：登录成功后进、玩法场景结束时回的场景（GameFlow）。</summary>
        public const string Scene_Main = "Scene/Main";

        public const string Audio_Sounds = "Audio/Sounds";
        public const string Input_GameInput = "Input/GameInput";
        public const string UI_LoadingView = "UI/LoadingView";
        public const string UI_Font_Main = "UI/Font/Main";
        public const string UI_Font_CJK = "UI/Font/CJK";
        public const string UI_TextStyles = "UI/TextStyles";
        public const string UI_ConfirmPopup = "UI/ConfirmPopup";
        public const string UI_Toast = "UI/Toast";

        /// <summary>label：启动时预加载、常驻。</summary>
        public const string Label_Boot = "Boot";

        /// <summary>代码清单（Code 分组，出包时生成；Editor 里没有）。不在出包前的检查里（检查时还没生成）。</summary>
        public const string Code_Manifest = CodePrefix + "Manifest";

        /// <summary>Code 分组里的 key 都以它开头（Code 类别不生成 AssetKeys 常量）。</summary>
        public const string CodePrefix = "Code/";
    }
}
