using System.Threading;
using Cysharp.Threading.Tasks;
using JunoFramework.Core.Assets;

namespace JunoFramework.Game.Contracts
{
    /// <summary>
    /// 强更检查的契约：启动时取服务器上的版本要求、和本机版本比；太旧时在提示上停住，服务器回"需要更新"时弹框让玩家去更新。
    /// 消费者（Bootstrap、登录、断线处理）只依赖它；没有强更模块时由 <see cref="NullAppUpdate"/> 顶上。
    /// </summary>
    public interface IAppUpdate
    {
        /// <summary>启动时的检查（Bootstrap 调）：结果放进 <see cref="Status"/>。不抛异常（取消除外）。开发/Editor 例外。</summary>
        UniTask<AppUpdateStatus> CheckAsync(IAssetManager assets, CancellationToken ct);

        /// <summary>生产路径：只解析签名源按已验证索引校验过的 app_version.json 字节，不再自己 fetch。</summary>
        AppUpdateStatus CheckVerified(byte[] utf8, string source);

        /// <summary>有签名身份但这次签名源没验过：不取未签名版本要求（不静默降级），状态按不可用。</summary>
        void MarkUnavailable(string reason);

        /// <summary>最近一次检查的结果。</summary>
        AppUpdateStatus Status { get; }

        /// <summary>要更新才能进游戏时的提示文字。</summary>
        string RequiredMessage { get; }

        /// <summary>
        /// 按 <see cref="Status"/> 提示：UpdateRequired 时只有"去更新"、永远不返回（ct 取消时抛取消异常）；
        /// UpdateAvailable 时"去更新 / 以后再说"；其他直接返回。
        /// </summary>
        UniTask PromptAsync(IAppUpdatePrompt prompt, CancellationToken ct);

        /// <summary>
        /// 服务器回"需要更新"（客户端的协议版本比服务器旧）后的界面：signed 构建只使用启动时已验证的版本要求
        /// （不 fetch 未签名文件，没有就 fail closed）；Editor/无签名开发例外才重新取一次。再弹只有"去更新"的确认框。
        /// 返回玩家点没点"去更新"。要在 UI 系统可用以后调。
        /// </summary>
        UniTask<bool> ShowNeedUpdateAsync(CancellationToken ct = default);
    }
}
