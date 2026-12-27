using System.Collections.Generic;

namespace JunoFramework.Game.Localization
{
    /// <summary>
    /// 文本表交给 GameText 的接口：读表代码在热更里，随包的 GameText 引用不到，读完表经它交过来。
    /// 读表代码在热更代码里（JunoFramework.Game.Hot 的 GameTables），GameText 随包、引用不到它，
    /// 所以由 GameTables 读完表以后调 GameText.SetTable 交过来。
    /// </summary>
    public interface ITextTable
    {
        /// <summary>表名（日志、开发者面板用），如 Text.TbText。</summary>
        string Name { get; }

        int RowCount { get; }

        /// <summary>表里的语言列（如 zh、en）。</summary>
        IReadOnlyList<string> Languages { get; }

        /// <summary>某种语言的 key → 文字（空的不放进来）；表里没有这一列时返回 null。</summary>
        Dictionary<string, string> Build(string language);
    }
}
