using Cysharp.Threading.Tasks;
using JunoFramework.Game;
using JunoFramework.Game.HotUpdate;
using JunoFramework.Game.Tables;

namespace JunoFramework.Dev.Hot
{
    /// <summary>
    /// 开发者面板 Status 组里表格的按钮：看表格读进来没有、每张表几行多大、有没有出错。
    /// "Tables" 显示 GameTables.Describe()（读过没有、每张表的行数和大小、结构 hash、错误）。
    /// </summary>
    public static class TableDevActions
    {
        public const string TablesAction = "Tables";

        [GameInit(GameInitStage.Install)]
        static void Install() =>
            DevOverlay.RegisterAction(DevGroups.Status, TablesAction, "Loaded tables: rows, size, structure hash, errors.",
                () => DevOverlay.ShowPanelDialogAsync(TablesAction, GameTables.Describe(), DevHooks.CloseButtons).Forget());
    }
}
