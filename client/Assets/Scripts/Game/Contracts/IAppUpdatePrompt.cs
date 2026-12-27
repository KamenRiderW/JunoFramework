using System.Collections.Generic;
using System.Threading;
using Cysharp.Threading.Tasks;

namespace JunoFramework.Game.Contracts
{
    /// <summary>
    /// 强更提示要显示的地方（启动时是 Loading 画面）：一行文字加一到两个按钮，等玩家点一个。
    /// 不依赖 LoadingScreen，模块实现只通过这个接口提示。
    /// </summary>
    public interface IAppUpdatePrompt
    {
        /// <summary>
        /// 显示提示，返回被点的按钮序号（0 是第一个，1 是第二个）。同一时间只能有一个提示；
        /// ct 取消时收起提示并抛取消异常。
        /// </summary>
        UniTask<int> AskAsync(string message, IReadOnlyList<PromptChoice> choices, CancellationToken ct);
    }
}
