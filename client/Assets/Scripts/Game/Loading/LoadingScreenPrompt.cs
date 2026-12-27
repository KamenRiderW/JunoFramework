using System.Collections.Generic;
using System.Threading;
using Cysharp.Threading.Tasks;
using JunoFramework.Game.Contracts;

namespace JunoFramework.Game
{
    /// <summary>把强更提示接到 Loading 画面上：一行文字加一到两个按钮，进度条是否收起由第一个选项决定。</summary>
    public sealed class LoadingScreenPrompt : IAppUpdatePrompt
    {
        readonly LoadingScreen _screen;

        public LoadingScreenPrompt(LoadingScreen screen) =>
            _screen = screen ?? throw new System.ArgumentNullException(nameof(screen));

        public UniTask<int> AskAsync(string message, IReadOnlyList<PromptChoice> choices, CancellationToken ct)
        {
            if (choices == null || choices.Count == 0)
                throw new System.ArgumentException("At least one choice is required.", nameof(choices));
            var first = choices[0];
            var second = choices.Count > 1 ? choices[1].Text : null;
            return _screen.ChooseAsync(message, first.Text, second, first.HideProgress, ct);
        }
    }
}
