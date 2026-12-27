using Cysharp.Threading.Tasks;
using JunoFramework.Gameplay.PlayScene;
using UnityEngine;

namespace JunoFramework.Tests
{
    /// <summary>
    /// Gameplay 组测返回缝用的最小入口：不挂进场景、不走 OnEnter，只记录 ReturnAsync 被调了几次、按配置返回成功或失败。
    /// </summary>
    public sealed class ReturnSeamEntry : GameplayEntry
    {
        public int ReturnCalls;
        public bool NextResult = true;

        protected override void OnGameplayStart()
        {
        }

        protected override UniTask<bool> ReturnAsync()
        {
            ReturnCalls++;
            return UniTask.FromResult(NextResult);
        }
    }
}
