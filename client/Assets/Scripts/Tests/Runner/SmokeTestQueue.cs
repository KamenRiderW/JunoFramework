using System.Collections.Generic;
using Cysharp.Threading.Tasks;
using JunoFramework.Game;
using JunoFramework.Game.HotUpdate;

namespace JunoFramework.Tests
{
    /// <summary>
    /// 让场景里自动运行的冒烟测试一个接一个跑。它们共用同一批测试资源，同时跑会互相影响：
    /// 别的测试已经加载了某个资源时，Addressables 再加载会当帧完成，"加载中途取消"就测不到，分帧预热的帧数也会变。
    /// 另外，场景还在经 SceneLoader 进入时（下载阶段、预加载）先等它结束：测试资源在远程组里，可能要先下载，不能和下载阶段抢。
    /// 用法：Start 里先 await EnterAsync()，结束时（finally）调用 Exit()。
    /// </summary>
    public static class SmokeTestQueue
    {
        static readonly Queue<UniTaskCompletionSource> Waiting = new Queue<UniTaskCompletionSource>();
        static bool _busy;

        public static async UniTask EnterAsync()
        {
            await UniTask.WaitWhile(() => Services.IsReady && Services.Scenes.IsLoading);
            if (!_busy)
            {
                _busy = true;
                return;
            }
            var turn = new UniTaskCompletionSource();
            Waiting.Enqueue(turn);
            await turn.Task;
        }

        public static void Exit()
        {
            if (Waiting.Count > 0) Waiting.Dequeue().TrySetResult();
            else _busy = false;
        }

        [GameInit(GameInitStage.Reset)]
        static void ResetOnLoad()
        {
            Waiting.Clear();
            _busy = false;
        }
    }
}
