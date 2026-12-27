using System;

namespace JunoFramework.Game.UI
{
    /// <summary>
    /// [UiText] 标记：标出配置里会显示在界面上的固定文字，让检查把这些字收进主字体；现在没有字段用它。
    /// 标在配置（ScriptableObject、界面脚本）里"会显示在界面上的固定文字"的 string 字段上，例如主界面按钮配置的 Title。
    /// 编辑器的收集菜单（JunoFramework/资源/收集界面用到的字）和构建前的界面文字检查会把这些字段里的字算进"界面固定文字"：
    /// 它们要在主字体里（登录界面出来时中文补充字体还没下好）。预制体、场景里的 TextMeshPro 文字不用标，自动算。
    /// 代码里拼出来的文字收集不到，ASCII 以外的字手写进 Tools/font_extra_chars.txt。
    /// 可以标在列表、数组、嵌套的可序列化类里的字段上。
    /// </summary>
    [AttributeUsage(AttributeTargets.Field)]
    public sealed class UiTextAttribute : Attribute
    {
    }
}
