using System;
using System.Collections.Generic;
using System.Reflection;
using JunoFramework.Core.Assets;
using JunoFramework.Game;
using JunoFramework.Game.UI;
using UnityEditor;
using UnityEditor.AddressableAssets.Settings;
using UnityEditor.AddressableAssets.Settings.GroupSchemas;
using UnityEngine;

namespace JunoFramework.EditorTools
{
    public enum IssueSeverity
    {
        Error,
        Warning,
    }

    public readonly struct AssetIssue
    {
        public readonly IssueSeverity Severity;
        public readonly string Message;

        public AssetIssue(IssueSeverity severity, string message)
        {
            Severity = severity;
            Message = message;
        }

        public override string ToString() => $"[{Severity}] {Message}";
    }

    /// <summary>一个 Addressable 条目的最小信息，与 Addressables 类型解耦，便于单独测试校验规则。</summary>
    public readonly struct AssetRecord
    {
        public readonly string Group;
        public readonly string Key;
        public readonly string AssetPath;
        /// <summary>资源是不是动画片段：.anim 文件，或带 AnimationClip 的模型文件。纯函数用例直接传，真实设置由 Validate(settings) 查。</summary>
        public readonly bool HasAnimationClip;

        public AssetRecord(string group, string key, string assetPath, bool hasAnimationClip = false)
        {
            Group = group;
            Key = key;
            AssetPath = assetPath;
            HasAnimationClip = hasAnimationClip;
        }
    }

    /// <summary>一个分组的打包配置（第 9、14 条规则用），与 Addressables 类型解耦。路径填 profile 变量名，不是变量时填 null。</summary>
    public readonly struct GroupRecord
    {
        public readonly string Name;
        public readonly string BuildPath;
        public readonly string LoadPath;
        public readonly bool StaticContent;
        /// <summary>bundle 文件名是否带内容 hash（Bundle Naming = Append Hash）。</summary>
        public readonly bool AppendHash;
        /// <summary>参与构建（BundledAssetGroupSchema.IncludeInBuild）；false 时这个分组的资源既不进包也不上传远程。</summary>
        public readonly bool IncludeInBuild;

        public GroupRecord(string name, string buildPath, string loadPath, bool staticContent, bool appendHash, bool includeInBuild = true)
        {
            Name = name;
            BuildPath = buildPath;
            LoadPath = loadPath;
            StaticContent = staticContent;
            AppendHash = appendHash;
            IncludeInBuild = includeInBuild;
        }
    }

    /// <summary>
    /// Key 和分组校验：检查 Addressables 的分组名、key 和分组设置，以及代码和配置里用到的 key 都存在。
    /// 菜单/构建检查入口 <see cref="ValidateAll"/> 另跑 KeyedContentValidator 的场景/预制体/SO 内容扫描（Validate 不含，自动同步只用 Validate）。
    /// 规范按 docs/modules/assets-and-hot-update.md。
    /// </summary>
    public static class AssetKeyValidator
    {
        public static List<AssetIssue> Validate(AddressableAssetSettings settings)
        {
            var groupNames = new List<string>();
            var records = new List<AssetRecord>();
            var groupConfigs = new List<GroupRecord>();
            foreach (var group in settings.groups)
            {
                if (group == null || group.Name == AssetConventions.BuiltInGroup) continue;
                groupNames.Add(group.Name);
                foreach (var entry in group.entries)
                {
                    bool hasAnimationClip = AssetConventions.IsAnimationClipFile(entry.AssetPath) ||
                        (entry.address != null &&
                         entry.address.StartsWith(AssetConventions.AnimCategory + "/", StringComparison.Ordinal) &&
                         ModelHasAnimationClip(entry.AssetPath));
                    records.Add(new AssetRecord(group.Name, entry.address, entry.AssetPath, hasAnimationClip));
                }

                var bundled = group.GetSchema<BundledAssetGroupSchema>();
                var update = group.GetSchema<ContentUpdateGroupSchema>();
                if (bundled != null)
                    groupConfigs.Add(new GroupRecord(group.Name, VariableName(settings, bundled.BuildPath), VariableName(settings, bundled.LoadPath),
                        update != null && update.StaticContent, bundled.BundleNaming == BundledAssetGroupSchema.BundleNamingStyle.AppendHash,
                        bundled.IncludeInBuild));
            }
            var issues = Validate(groupNames, records, settings.GetLabels(), groupConfigs, ExcludedGroupsForBuild(settings));
            var keys = new HashSet<string>(records.ConvertAll(r => r.Key));
            var configRefs = ConfigKeyRefs(settings);
            issues.AddRange(ValidateConfigKeys(configRefs.ConvertAll(r => (r.Where, r.Key)), keys));
            var paths = new Dictionary<string, string>();
            foreach (var record in records) paths[record.Key] = record.AssetPath;
            issues.AddRange(ValidatePanelArgs(configRefs, keys,
                key => paths.TryGetValue(key, out var path) ? AssetDatabase.LoadAssetAtPath<UnityEngine.GameObject>(path)?.GetComponent<UiPanel>() : null));
            issues.AddRange(ValidateFrameworkKeys(FrameworkKeyRefs(), keys, settings.GetLabels()));
            return issues;
        }

        /// <summary>
        /// 测试 seam：非 null 时 <see cref="ValidateAll"/> 用这个假扫描器代替真实的内容扫描（不开场景/预制体），
        /// 并跳过 CanOpenScenes 前置；生产默认 null，永远走真实扫描。CheckTest 在 try/finally 里设/复位。
        /// </summary>
        internal static Func<AddressableAssetSettings, List<AssetIssue>> ContentScanOverride;

        /// <summary>
        /// 菜单（check.keys）和构建检查（preflight.key-validation）共用入口：原有规则 + 场景/预制体组件和项目配置 SO 的
        /// [AddressableKey] 内容扫描（见 <see cref="KeyedContentValidator"/>）。自动同步、生成菜单、资源矩阵继续用
        /// <see cref="Validate"/>，避免后台 Addressables 改动时打开场景。真实扫描前先查能不能打开场景；不能时只返回这一条
        /// Error（不打开场景），让菜单/runner 都给出“先退出 Play/保存场景”的原因。
        /// </summary>
        public static List<AssetIssue> ValidateAll(AddressableAssetSettings settings)
        {
            if (settings == null)
                return new List<AssetIssue> { Error("找不到 Addressables 设置，Key 和分组校验没跑成。") };
            if (ContentScanOverride == null && !UiLayoutRules.CanOpenScenes(out string reason))
                return new List<AssetIssue> { Error($"Key 和分组校验没跑成：{reason}") };
            var issues = Validate(settings);
            var scan = ContentScanOverride;
            issues.AddRange(scan != null ? scan(settings) : KeyedContentValidator.Validate(settings));
            return issues;
        }

        /// <summary>
        /// 第 12 条：框架约定的 key、label（JunoFramework.Game.FrameworkKeys 的常量）都要存在。
        /// 随包代码只能用 FrameworkKeys，热更的框架代码用到游戏要提供的资源（登录场景、主场景）也用它；它们不会随资源改动自动更新，所以出包前查一遍。
        /// 拷走框架的新项目还没做登录场景、主场景时也是这一条报（docs/modules/startup-and-scenes.md 的「数据与配置约定」）。Code_ 开头的（出包时才生成的代码清单）不查。
        /// </summary>
        public static List<AssetIssue> ValidateFrameworkKeys(IEnumerable<(string Name, string Value, bool IsLabel)> refs, ICollection<string> keys, ICollection<string> labels)
        {
            var issues = new List<AssetIssue>();
            foreach (var (name, value, isLabel) in refs)
            {
                bool exists = isLabel ? labels.Contains(value) : keys.Contains(value);
                if (!exists)
                    issues.Add(Error($"框架约定的 {(isLabel ? "label" : "key")} FrameworkKeys.{name} = '{value}' 在 Addressables 里不存在" +
                                     "（新项目要提供这个资源，docs/modules/startup-and-scenes.md 的「数据与配置约定」；改了资源的 key 要同步改 FrameworkKeys）"));
            }
            return issues;
        }

        /// <summary>FrameworkKeys 的常量：Label_ 开头的是 label，Code 开头的跳过（出包时才生成）。</summary>
        public static IEnumerable<(string Name, string Value, bool IsLabel)> FrameworkKeyRefs()
        {
            foreach (var field in typeof(FrameworkKeys).GetFields(BindingFlags.Public | BindingFlags.Static))
            {
                if (!field.IsLiteral || field.FieldType != typeof(string) || field.Name.StartsWith("Code", StringComparison.Ordinal)) continue;
#if JUNOFRAMEWORK_L3_STRIP
                // L3 副本（3a-4b）：登录/主场景模块和资源已剥离，这两个常量只为运行路径保留（FrameworkKeys 不删），
                // 不再要求 Addressables 里有对应的 key（A2）。
                if (field.Name == nameof(FrameworkKeys.Scene_Login) || field.Name == nameof(FrameworkKeys.Scene_Main)) continue;
#endif
                yield return (field.Name, (string)field.GetRawConstantValue(), field.Name.StartsWith("Label_", StringComparison.Ordinal));
            }
        }

        /// <summary>
        /// 第 11 条的配置 SO 部分（非空缺失）：Test 组以外的 Addressables 条目 SO 里标了 [AddressableKey] 的 string 字段，
        /// 值要是 Addressables 里存在的 key；空值不查（Required 空值由 KeyedContentValidator 负责）。
        /// </summary>
        public static List<AssetIssue> ValidateConfigKeys(IEnumerable<(string Where, string Key)> refs, ICollection<string> keys)
        {
            var issues = new List<AssetIssue>();
            foreach (var (where, key) in refs)
                if (!string.IsNullOrEmpty(key) && !keys.Contains(key))
                    issues.Add(Error($"{where}：'{key}' 不是 Addressables 里的 key（写错了？资源删了？）"));
            return issues;
        }

        /// <summary>
        /// 第 11 条的一部分（审查 B8）：标了 [AddressableKey(PanelArgs = …)] 的（打开时传这个类型的参数），key 指的预制体根节点上要有界面（UiPanel），
        /// 而且它收这个类型的打开参数（ArgsType 是空的什么都收）。不存在的 key 由 ValidateConfigKeys 报，这里跳过。panelOf：key → 预制体根节点上的界面（没有时 null）。
        /// 原来配成收别的参数的界面，只有运行时点了入口才发现（按打不开处理）。
        /// </summary>
        public static List<AssetIssue> ValidatePanelArgs(IEnumerable<(string Where, string Key, Type PanelArgs)> refs, ICollection<string> keys, Func<string, UiPanel> panelOf)
        {
            var issues = new List<AssetIssue>();
            foreach (var (where, key, args) in refs)
            {
                if (args == null || string.IsNullOrEmpty(key) || !keys.Contains(key)) continue;
                var panel = panelOf(key);
                if (panel == null)
                    issues.Add(Error($"{where}：'{key}' 的预制体根节点上没有界面（UiPanel），这里要按界面打开、传 {args.Name}"));
                else if (panel.ArgsType != null && !panel.ArgsType.IsAssignableFrom(args))
                    issues.Add(Error($"{where}：'{key}' 的界面 {panel.GetType().Name} 收的打开参数是 {panel.ArgsType.Name}，这里打开时传的是 {args.Name}（运行时按打不开处理）"));
            }
            return issues;
        }

        /// <summary>Test 组以外的 Addressables 条目里，我们自己的配置（ScriptableObject）中标了 [AddressableKey] 的字段的值和打开参数的类型（含列表、嵌套的可序列化类里的，SerializedFields）。</summary>
        static List<(string Where, string Key, Type PanelArgs)> ConfigKeyRefs(AddressableAssetSettings settings)
        {
            var result = new List<(string, string, Type)>();
            foreach (var group in settings.groups)
            {
                if (group == null || group.Name == AssetConventions.BuiltInGroup || group.Name == AssetConventions.TestGroup) continue;
                foreach (var entry in group.entries)
                {
                    if (!entry.AssetPath.EndsWith(".asset")) continue;
                    var asset = AssetDatabase.LoadMainAssetAtPath(entry.AssetPath);
                    if (asset is UnityEngine.ScriptableObject && asset.GetType().Namespace?.StartsWith("JunoFramework") == true)
                        SerializedFields.Walk(asset, entry.AssetPath, (field, value, at) =>
                        {
                            if (value is string key && field.GetCustomAttribute<AddressableKeyAttribute>() is AddressableKeyAttribute attribute)
                                result.Add((at, key, attribute.PanelArgs));
                        });
                }
            }
            return result;
        }

        // ProfileValueReference.GetName 在值不是 profile 变量时会打错误日志，这里自己按 id 查。
        static string VariableName(AddressableAssetSettings settings, ProfileValueReference reference)
            => settings.profileSettings.GetProfileDataById(reference.Id)?.ProfileName;

        /// <summary>模型文件里有没有 AnimationClip（GameKit 的动画在 FBX 里，Anim/ 类别不能用扩展名判断）。</summary>
        static bool ModelHasAnimationClip(string assetPath)
        {
            if (string.IsNullOrEmpty(assetPath) || !(AssetImporter.GetAtPath(assetPath) is ModelImporter)) return false;
            var assets = AssetDatabase.LoadAllAssetsAtPath(assetPath);
            if (assets == null) return false;
            foreach (var asset in assets)
                if (asset is AnimationClip) return true;
            return false;
        }

        /// <summary>
        /// Include in Build 的例外表：只有正式构建（Production profile）会由 ExcludeTestGroupForProduction 临时排除 Test 组。
        /// 这里按 profile 名先算出来，不读 Test 组当前的 IncludeInBuild、也不依赖 ExcludeTestGroupForProduction 是否已经执行：
        /// 完整构建、热更构建、出包三个入口的预检顺序不同，预检时 Test 组可能还没被排除。
        /// 开发 profile 没有例外：Test 组的 Include in Build 被手动关掉也要报错（否则开发包静默缺 Test 资源）。
        /// </summary>
        public static List<string> ExcludedGroupsForBuild(AddressableAssetSettings settings)
        {
            var excluded = new List<string>();
            if (settings != null && settings.profileSettings.GetProfileName(settings.activeProfileId) == AssetConventions.ProductionProfile)
                excluded.Add(AssetConventions.TestGroup);
            return excluded;
        }

        /// <summary>
        /// 规则本身（正反例也用它）：groupNames 是分组名、records 是条目；labels 是 Addressables 的 label 表（条目上的 label 一定来自这张表），为 null 时不查 label；
        /// groupConfigs 是分组的打包配置，为 null 时跳过第 9、14 条；excludedGroups 是这次构建不参与的分组（见 ExcludedGroupsForBuild）。
        /// </summary>
        public static List<AssetIssue> Validate(IEnumerable<string> groupNames, IEnumerable<AssetRecord> records, IEnumerable<string> labels = null,
            IEnumerable<GroupRecord> groupConfigs = null, IEnumerable<string> excludedGroups = null)
        {
            var issues = new List<AssetIssue>();
            var excluded = new HashSet<string>();
            if (excludedGroups != null)
                foreach (var name in excludedGroups) excluded.Add(name);

            if (groupConfigs != null)
            {
                foreach (var group in groupConfigs)
                {
                    // 内置数据组不参与构建也不归我们管；Patch_* 是热更构建临时建的，预检的 recover-leftovers（order 50）
                    // 在 Key 校验（order 70）之前会挪回原分组并删掉，这里不再按 Include in Build 报一遍。
                    if (group.Name == AssetConventions.BuiltInGroup ||
                        group.Name.StartsWith(AssetConventions.PatchGroupPrefix, StringComparison.Ordinal)) continue;
                    // 第 14 条：参与构建的分组必须 Include in Build。关掉时资源既不进安装包也不上传远程，
                    // 校验器别的规则都查不出来，运行到才缺资源。例外只有上面算出来的 excludedGroups（正式构建的 Test）。
                    if (!group.IncludeInBuild && !excluded.Contains(group.Name))
                        issues.Add(Error($"分组 {group.Name} 不参与构建（Include in Build = false，应为 true）：它的资源不进安装包、也不会上传远程，运行时按缺失处理。" +
                                         $"修复：在 Groups 窗口选中分组，勾选 BundledAssetGroupSchema 的 Include in Build；或点「{JunoFrameworkTools.MenuApplyRemoteSettings}」按模板恢复" +
                                         $"（{AssetConventions.RemoteTemplate} 模板是参与构建的）"));

                    // Default Local Group 必须为空（第 2 条），但也要是远程组：Addressables 按默认分组的设置构建内置着色器 bundle。
                    if (AssetConventions.IsLocalGroup(group.Name))
                    {
                        if (group.BuildPath != AssetConventions.LocalBuildPath || group.LoadPath != AssetConventions.LocalLoadPath || !group.StaticContent)
                            issues.Add(Error($"分组 {group.Name} 应该随包、不可热更：{AssetConventions.LocalBuildPath} / {AssetConventions.LocalLoadPath}、Cannot Change Post Release" +
                                             $"（当前 {Describe(group)}）"));
                    }
                    else
                    {
                        if (group.BuildPath != AssetConventions.RemoteBuildPath || group.LoadPath != AssetConventions.RemoteLoadPath || group.StaticContent)
                            issues.Add(Error($"分组 {group.Name} 应该放远程、可热更：{AssetConventions.RemoteBuildPath} / {AssetConventions.RemoteLoadPath}、Can Change Post Release" +
                                             $"（当前 {Describe(group)}）。用 {AssetConventions.RemoteTemplate} 模板套用"));
                        // CDN 和 WebGL 模板（第 12 项）都按"内容变了文件名一定变"长期缓存远程 bundle，文件名必须带内容 hash。
                        if (!group.AppendHash)
                            issues.Add(Error($"分组 {group.Name} 是远程组，Bundle Naming 必须是 Append Hash（文件名带内容 hash，CDN 和 WebGL 靠它长期缓存）。" +
                                             $"用 {AssetConventions.RemoteTemplate} 模板套用"));
                    }
                }
            }

            if (labels != null)
            {
                foreach (var label in labels)
                {
                    if (label != AssetConventions.BuiltInLabel && !AssetConventions.LabelPattern.IsMatch(label))
                        issues.Add(Error($"label '{label}' 不符合规范（只能是 {AssetConventions.BootLabel}，或 {AssetConventions.PreloadLabelPrefix} + PascalCase）"));
                }
            }

            foreach (var name in groupNames)
            {
                if (name != AssetConventions.DefaultGroup && !AssetConventions.IsValidGroupName(name))
                    issues.Add(Error($"分组名 '{name}' 不符合规范（固定名 {string.Join("/", AssetConventions.FixedGroups)}，或 UI_/Scene_/Battle_/Shared_ + PascalCase）"));
            }

            var keyToGroup = new Dictionary<string, string>();
            foreach (var record in records)
            {
                string key = record.Key;

                if (record.Group == AssetConventions.DefaultGroup)
                    issues.Add(Error($"'{key}' 在 {AssetConventions.DefaultGroup} 里，请移到具体分组"));

                if (!AssetConventions.KeyPattern.IsMatch(key))
                {
                    issues.Add(Error($"key '{key}'（分组 {record.Group}）格式不对：应为 类别/名字，每段 PascalCase、纯 ASCII、无扩展名"));
                    continue;
                }

                string category = AssetConventions.GetCategory(key);
                if (Array.IndexOf(AssetConventions.KeyCategories, category) < 0)
                    issues.Add(Error($"key '{key}' 的类别 '{category}' 未登记（在 AssetConventions.KeyCategories 里添加）"));

                if (record.AssetPath != null && record.AssetPath.Contains("/Resources/"))
                    issues.Add(Error($"'{key}' 的资源在 Resources 目录里（{record.AssetPath}），会同时被打进包体和 Addressables"));

                // 第 13 条：Code/ 开头的 key 只在 Code 分组里（出包时由 CodeBuild 临时登记），Code 分组里只能是 Code/ 开头的。
                bool isCodeKey = category == AssetConventions.CodeCategory;
                if (isCodeKey != (record.Group == AssetConventions.CodeGroup))
                    issues.Add(Error(isCodeKey
                        ? $"'{key}' 是代码的 key，只能在 {AssetConventions.CodeGroup} 分组（出包时自动生成、登记，不要手动加；当前 {record.Group}）"
                        : $"{AssetConventions.CodeGroup} 分组只放出包时自动生成的代码文件（{AssetConventions.CodeCategory}/ 开头），'{key}' 不属于这里"));

                bool isTestKey = category == AssetConventions.TestCategory;
                bool inTestGroup = record.Group == AssetConventions.TestGroup;
                if (isTestKey && !inTestGroup)
                    issues.Add(Error($"'{key}' 是测试 key，必须放在 {AssetConventions.TestGroup} 分组（当前 {record.Group}）"));
                else if (!isTestKey && inTestGroup)
                    issues.Add(Error($"{AssetConventions.TestGroup} 分组只能放 {AssetConventions.TestCategory}/ 开头的 key，'{key}' 不属于这里"));

                // 第 15 条（4a/P3）：Anim/Timeline 的 key 类别和资源类型要对上。GameKit 的动画在 FBX 里，
                // 所以 Anim/ 接受 .anim 和带 AnimationClip 的模型文件；Timeline/ 只接受 .playable（TimelineAsset）。
                if (category == AssetConventions.AnimCategory && !record.HasAnimationClip)
                    issues.Add(Error($"'{key}' 的类别是 {AssetConventions.AnimCategory}，但资源不是动画片段（{record.AssetPath}）：" +
                                     $"{AssetConventions.AnimCategory}/ 只给 {AssetConventions.AnimationClipFileExtension} 或带 AnimationClip 的模型文件"));
                else if (category == AssetConventions.TimelineCategory && !AssetConventions.IsTimelineFile(record.AssetPath))
                    issues.Add(Error($"'{key}' 的类别是 {AssetConventions.TimelineCategory}，但资源不是 Timeline 资产（{record.AssetPath}）：" +
                                     $"{AssetConventions.TimelineCategory}/ 只给 {AssetConventions.TimelineFileExtension} 文件"));

                // 第 10 条：场景。业务场景 Scene/ 开头、放 Scene_ 组；测试场景 Test/ 开头（放 Test 组，上面第 6 条管）；
                // Scene/ 开头的只能是场景文件；Boot 场景留在 Build Settings 里，不能是 Addressable。
                bool isScene = AssetConventions.IsSceneFile(record.AssetPath);
                if (isScene && record.AssetPath == AssetConventions.BootScenePath)
                    issues.Add(Error($"'{key}' 是 Boot 场景（{record.AssetPath}）：它必须留在 Build Settings 里、不能是 Addressable（Addressables 初始化之前就要用它）"));
                else if (isScene && category != AssetConventions.SceneCategory && !isTestKey)
                    issues.Add(Error($"'{key}' 是场景文件（{record.AssetPath}），key 要以 {AssetConventions.SceneCategory}/ 开头（测试场景用 {AssetConventions.TestCategory}/）"));
                else if (isScene && category == AssetConventions.SceneCategory && !record.Group.StartsWith(AssetConventions.SceneGroupPrefix))
                    issues.Add(Error($"场景 '{key}' 要放在 {AssetConventions.SceneGroupPrefix} 开头的分组（当前 {record.Group}）"));
                else if (!isScene && category == AssetConventions.SceneCategory)
                    issues.Add(Error($"'{key}' 以 {AssetConventions.SceneCategory}/ 开头，但不是场景文件（{record.AssetPath}）：{AssetConventions.SceneCategory}/ 只给场景用"));

                if (keyToGroup.TryGetValue(key, out var otherGroup))
                    issues.Add(Error($"key '{key}' 重复：分组 {otherGroup} 和 {record.Group}"));
                else
                    keyToGroup.Add(key, record.Group);
            }

            return issues;
        }

        static string Describe(GroupRecord group) =>
            $"{group.BuildPath ?? "自定义路径"} / {group.LoadPath ?? "自定义路径"}、{(group.StaticContent ? "Cannot" : "Can")} Change Post Release";

        static AssetIssue Error(string message) => new AssetIssue(IssueSeverity.Error, message);
    }
}
