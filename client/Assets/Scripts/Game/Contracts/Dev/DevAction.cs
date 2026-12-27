#if UNITY_EDITOR || DEVELOPMENT_BUILD
// 只给开发包的开发者面板用：正式包里没有这个类型（出包前代码规矩会查以 Dev 开头的方法有没有包在编译开关里）。
using System;
using Cysharp.Threading.Tasks;

namespace JunoFramework.Dev
{
    /// <summary>开发者面板上的一个动作：普通按钮、轮换行或模块自己的对话框；面板只负责显示。</summary>
    public sealed class DevAction
    {
        public DevAction(DevGroup group, string label, string description, Action onClick,
            Func<string> current = null, Func<string> details = null, Func<IDevActionDialog, UniTask> dialog = null)
        {
            if (group == null) throw new ArgumentNullException(nameof(group));
            if (string.IsNullOrEmpty(label)) throw new ArgumentException("Label is null or empty.", nameof(label));
            if (string.IsNullOrWhiteSpace(description)) throw new ArgumentException($"Developer action '{label}' needs a description.", nameof(description));
            if (onClick == null && dialog == null) throw new ArgumentNullException(nameof(onClick));

            Group = group;
            Label = label;
            Description = description;
            OnClick = onClick;
            Current = current;
            Details = details;
            Dialog = dialog;
        }

        public DevGroup Group { get; }
        public string Label { get; }
        public string Description { get; }

        /// <summary>普通按钮：点了做什么；轮换行：换到下一个值。有 Dialog 时可以是 null。</summary>
        public Action OnClick { get; }

        /// <summary>轮换行的现在的值；普通按钮是 null。</summary>
        public Func<string> Current { get; }

        /// <summary>对话框的详细内容（例如 AppUpdate.Describe()）；可以没有。</summary>
        public Func<string> Details { get; }

        /// <summary>模块自己的对话框回调；参数是 JunoFramework.Dev 安装的面板对话框。</summary>
        public Func<IDevActionDialog, UniTask> Dialog { get; }

        public bool IsSetting => Current != null;
    }
}
#endif
