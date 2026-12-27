#if UNITY_EDITOR || DEVELOPMENT_BUILD
// 只给开发包的开发者面板用：正式包里没有这个接口。
using System.Collections.Generic;

namespace JunoFramework.Dev
{
    /// <summary>开发者动作注册表：模块登记动作，开发者面板只读。</summary>
    public interface IDevActionRegistry
    {
        /// <summary>登记表的版本号：有动作增加、替换或去掉时加一，面板据此重建。</summary>
        int Version { get; }

        /// <summary>当前登记的动作快照，按登记的先后。</summary>
        IReadOnlyList<DevAction> Actions { get; }

        /// <summary>JunoFramework.Dev 安装的面板对话框；还没安装时是 null。</summary>
        IDevActionDialog Dialog { get; }

        /// <summary>登记一个动作；同名的替换掉原来的（换了组的打一条 [Dev] 警告）。</summary>
        void Register(DevAction action);

        /// <summary>去掉一个动作，返回原来有没有。</summary>
        bool Unregister(string label);

        /// <summary>按按钮文字找一个动作；没有时返回 null。</summary>
        DevAction Find(string label);
    }
}
#endif
