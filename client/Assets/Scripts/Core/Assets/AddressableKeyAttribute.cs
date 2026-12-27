using System;

namespace JunoFramework.Core.Assets
{
    /// <summary>
    /// [AddressableKey] 标记：标在字符串或字符串列表字段上，表示它的值是 Addressables 的 key，出包前查这个 key 存在。
    /// 字段可以在配置（ScriptableObject 资源）里，也可以在场景/预制体上的组件（MonoBehaviour 的序列化字段）里。
    /// 出包前检查扫场景/预制体根及其依赖里的 JunoFramework 配置 SO（key 存在 + Required 空值），以及 Addressables 条目里的
    /// JunoFramework ScriptableObject（非空缺失由第 11 条，Required 空值也扫）。
    /// 出包前的资源规范校验（AssetKeyValidator 第 11 条）查这些 key 在 Addressables 里存在，写错不用等到运行时才发现；未标 Required 的空值不查。
    /// Required：true = 这个字段必填，空值（null/空串/空列表，或列表里有 null/空串元素）算构建前的配置错误（Error，阻断出包）；
    /// 默认 false = 可选，空值表示“不配置”，不报错。只影响出包前检查，不改运行时行为。
    /// PanelArgs（审查 B8）：key 指的是界面、打开时传这个类型的参数时填上，同一条检查再查预制体根节点上有界面（UiPanel），
    /// 而且它收这个类型的打开参数（不带类型的界面什么都收）。例：主场景入口的面板 key 写 [AddressableKey(PanelArgs = typeof(TextKey))]。
    /// </summary>
    [AttributeUsage(AttributeTargets.Field)]
    public sealed class AddressableKeyAttribute : Attribute
    {
        /// <summary>true = 字段必填，空值算构建前的配置错误；默认 false = 可选（空值 = 不配置）。只影响出包前检查。</summary>
        public bool Required { get; set; }

        /// <summary>key 指的界面打开时传的参数类型；null = 不是界面的 key（只查 key 存在）。</summary>
        public Type PanelArgs { get; set; }
    }
}
