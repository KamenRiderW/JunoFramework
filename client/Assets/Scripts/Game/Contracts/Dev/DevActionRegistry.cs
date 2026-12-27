#if UNITY_EDITOR || DEVELOPMENT_BUILD
// 只给开发包的开发者面板用：正式包里没有这个注册表。
using System;
using System.Collections.Generic;
using Cysharp.Threading.Tasks;
using JunoFramework.Core.Diagnostics;

namespace JunoFramework.Dev
{
    /// <summary>进程内的开发者动作注册表：模块往这里登记，开发者面板只读它。</summary>
    public static class DevActionRegistry
    {
        static readonly Registry Instance = new Registry();

        /// <summary>注册表的只读面（版本号、动作快照、已安装的对话框）。</summary>
        public static IDevActionRegistry Current => Instance;

        public static int Version => Instance.Version;

        public static IReadOnlyList<DevAction> Actions => Instance.Actions;

        public static IDevActionDialog Dialog => Instance.Dialog;

        /// <summary>
        /// 登记一个普通按钮：点了先关面板再执行 onClick。description 是按钮旁边的一行英文说明（必须给）。
        /// 面板创建之前也可以调用。按钮文字全局唯一：同名的只保留最后一次登记（换了组的打一条 [Dev] 警告）。
        /// details/dialog 给模块自己的动作：dialog 由面板调用，参数是已安装的 IDevActionDialog。
        /// </summary>
        public static void RegisterAction(DevGroup group, string label, string description, Action onClick,
            Func<string> details = null, Func<IDevActionDialog, UniTask> dialog = null) =>
            Instance.Register(new DevAction(group, label, description, onClick, null, details, dialog));

        /// <summary>登记一个轮换的设置：点了调 next，面板不关，那一行显示 current() 的值。其余同 RegisterAction。</summary>
        public static void RegisterSetting(DevGroup group, string label, string description,
            Func<string> current, Action next)
        {
            if (next == null) throw new ArgumentNullException(nameof(next));
            if (current == null) throw new ArgumentNullException(nameof(current));
            Instance.Register(new DevAction(group, label, description, next, current));
        }

        public static bool UnregisterAction(string label) => Instance.Unregister(label);

        public static DevAction Find(string label) => Instance.Find(label);

        /// <summary>由 JunoFramework.Dev 在启动时安装面板对话框的实现。</summary>
        public static void InstallDialog(IDevActionDialog dialog) => Instance.InstallDialog(dialog);

        /// <summary>清空所有动作和已安装的对话框（每次进入 Play / 启动时由 JunoFramework.Dev 调）。</summary>
        public static void Reset() => Instance.Reset();

        sealed class Registry : IDevActionRegistry
        {
            readonly List<DevAction> _actions = new List<DevAction>();
            IDevActionDialog _dialog;
            int _version;

            public int Version => _version;

            public IReadOnlyList<DevAction> Actions => _actions.ToArray();

            public IDevActionDialog Dialog => _dialog;

            public void Register(DevAction action)
            {
                if (action == null) throw new ArgumentNullException(nameof(action));
                int index = _actions.FindIndex(a => a.Label == action.Label);
                if (index >= 0)
                {
                    var old = _actions[index];
                    if (old.Group.Name != action.Group.Name)
                        GameLog.Warn($"[Dev] Developer action '{action.Label}' moved from group '{old.Group.Name}' to '{action.Group.Name}' (the last registration wins).");
                    _actions.RemoveAt(index);
                }
                _actions.Add(action);
                _version++;
            }

            public bool Unregister(string label)
            {
                int removed = _actions.RemoveAll(a => a.Label == label);
                if (removed > 0) _version++;
                return removed > 0;
            }

            public DevAction Find(string label) => _actions.Find(a => a.Label == label);

            public void InstallDialog(IDevActionDialog dialog) => _dialog = dialog;

            public void Reset()
            {
                _actions.Clear();
                _dialog = null;
                _version++;
            }
        }
    }
}
#endif
