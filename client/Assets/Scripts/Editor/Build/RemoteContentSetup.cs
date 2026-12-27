using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using JunoFramework.Core.Assets;
using UnityEditor;
using UnityEditor.AddressableAssets;
using UnityEditor.AddressableAssets.HostingServices;
using UnityEditor.AddressableAssets.Settings;
using UnityEditor.AddressableAssets.Settings.GroupSchemas;
using UnityEngine;
using UnityEngine.ResourceManagement.ResourceProviders;
using UnityEngine.ResourceManagement.Util;

namespace JunoFramework.EditorTools
{
    /// <summary>
    /// 分组套用本地远程模板：把 Addressables 的分组和远程下载设置调成规定的样子，已经对的不动。
    /// 来历：第 10 项的远程分发配置，docs/modules/assets-and-hot-update.md。可以重复执行，已经符合的不会改动：
    /// Remote 组模板；Boot 用 Local 模板、其余分组用 Remote 模板；远程 catalog 开、启动时自动检查更新关（由 Bootstrap 控制）、catalog 请求超时；
    /// Production profile（CDN 占位地址）；内容状态文件写到 Library；Editor 内置的 Hosting Service。
    /// </summary>
    public static class RemoteContentSetup
    {
        const string RemoteTemplateDescription = "远程、可热更：LZ4、Remote 路径、文件名带 hash、缓存 + CRC、旧版本留到首场景后清理、重试 3 次、超时 30 秒。";

        internal static void ApplyMenu() => Apply();

        public static void Apply()
        {
            var settings = AddressableAssetSettingsDefaultObject.Settings;
            if (settings == null)
            {
                Debug.LogError("[Build] 找不到 Addressables 设置。");
                return;
            }

            var changes = new List<string>();
            var remote = EnsureRemoteTemplate(settings, changes);
            var local = FindTemplate(settings, AssetConventions.LocalTemplate);
            if (local == null)
            {
                Debug.LogError($"[Build] 找不到 {AssetConventions.LocalTemplate} 组模板。");
                return;
            }
            var localBundled = (BundledAssetGroupSchema)local.GetSchemaByType(typeof(BundledAssetGroupSchema));
            if (EnsureProvider(localBundled, localGroup: true, changes, AssetConventions.LocalTemplate))
            {
                EditorUtility.SetDirty(localBundled);
                EditorUtility.SetDirty(local);
            }

            // Default Local Group 也套用 Remote：它必须为空，但 Addressables 把内置着色器 bundle（场景的默认天空盒等引用的
            // Unity 内置着色器）按默认分组的设置构建。它要是本地的，就会随包、热更时改不了（场景进 bundle 后发现）。
            foreach (var group in settings.groups.ToList())
            {
                if (group == null || group.Name == AssetConventions.BuiltInGroup) continue;
                var template = AssetConventions.IsLocalGroup(group.Name) ? local : remote;
                if (!MatchesTemplate(group, template))
                {
                    template.ApplyToAddressableAssetGroup(group);
                    if (AssetConventions.IsLocalGroup(group.Name))
                        group.GetSchema<ContentUpdateGroupSchema>().StaticContent = true; // Local 模板默认可热更，Boot 单独设为随包不可变
                    MarkDirty(group);
                    changes.Add($"分组 {group.Name} 套用 {template.Name} 模板");
                }

                // 远程组统一写 VerifiedAssetBundleProvider，ForceUniqueProvider 关闭；本地组保持默认 provider（pass-through）。
                var bundledSchema = group.GetSchema<BundledAssetGroupSchema>();
                if (bundledSchema != null && EnsureProvider(bundledSchema, AssetConventions.IsLocalGroup(group.Name), changes, group.Name))
                    EditorUtility.SetDirty(bundledSchema);

                // Test 组每个资源一个 bundle，这样才测得出"热更只下载变化的 bundle"。
                var bundled = group.GetSchema<BundledAssetGroupSchema>();
                if (group.Name == AssetConventions.TestGroup && bundled.BundleMode != BundledAssetGroupSchema.BundlePackingMode.PackSeparately)
                {
                    bundled.BundleMode = BundledAssetGroupSchema.BundlePackingMode.PackSeparately;
                    EditorUtility.SetDirty(bundled);
                    changes.Add($"分组 {group.Name} 改为每个资源一个 bundle（Pack Separately）");
                }
            }

            if (!settings.BuildRemoteCatalog)
            {
                settings.BuildRemoteCatalog = true;
                changes.Add("开启 Build Remote Catalog");
            }
            if (settings.RemoteCatalogBuildPath.Id != VariableId(settings, AssetConventions.RemoteBuildPath))
            {
                settings.RemoteCatalogBuildPath.SetVariableByName(settings, AssetConventions.RemoteBuildPath);
                changes.Add($"远程 catalog 构建路径 = {AssetConventions.RemoteBuildPath}");
            }
            if (settings.RemoteCatalogLoadPath.Id != VariableId(settings, AssetConventions.RemoteLoadPath))
            {
                settings.RemoteCatalogLoadPath.SetVariableByName(settings, AssetConventions.RemoteLoadPath);
                changes.Add($"远程 catalog 加载路径 = {AssetConventions.RemoteLoadPath}");
            }
            if (!settings.DisableCatalogUpdateOnStartup)
            {
                settings.DisableCatalogUpdateOnStartup = true;
                changes.Add("关闭启动时自动检查 catalog 更新（由 Bootstrap 自己做，才能重试和提示）");
            }
            // catalog 请求的超时：默认 0 是不限，网络连得上但不回话时会一直等。启动时的检查另有总时限（RemoteContent），
            // 这个管的是检查到更新后下载新 catalog 那一步（它开始后停不下来，只能等它结束），和下载资源包的超时一样。
            if (settings.CatalogRequestsTimeout != AssetConventions.RemoteTimeoutSeconds)
            {
                settings.CatalogRequestsTimeout = AssetConventions.RemoteTimeoutSeconds;
                changes.Add($"catalog 请求超时 = {AssetConventions.RemoteTimeoutSeconds} 秒");
            }
            if (settings.ContentStateBuildPath != AssetConventions.ContentStateWorkingPath)
            {
                settings.ContentStateBuildPath = AssetConventions.ContentStateWorkingPath;
                changes.Add($"内容状态文件写到 {AssetConventions.ContentStateWorkingPath}（存档见 {AssetConventions.ContentStateArchiveFolder}/）");
            }

            // 出包时不让 Addressables 自己再构建一遍内容：出包菜单（PlayerBuild）会先做完整构建，那样才会跑校验、存档内容状态。
            if (settings.BuildAddressablesWithPlayerBuild != AddressableAssetSettings.PlayerBuildOption.DoNotBuildWithPlayer)
            {
                settings.BuildAddressablesWithPlayerBuild = AddressableAssetSettings.PlayerBuildOption.DoNotBuildWithPlayer;
                changes.Add("出包时不自动构建 Addressables 内容（由 JunoFramework/出包 下的出包菜单先做完整构建）");
            }

            EnsureProductionProfile(settings, changes);
            EnsureHostingService(settings, changes);

            if (changes.Count == 0)
            {
                Debug.Log("[Build] 远程分发设置已经符合规范，没有改动。");
                return;
            }
            settings.SetDirty(AddressableAssetSettings.ModificationEvent.BatchModification, null, true, true);
            AssetDatabase.SaveAssets();
            Debug.Log("[Build] 已调整远程分发设置：\n- " + string.Join("\n- ", changes));
        }

        static AddressableAssetGroupTemplate EnsureRemoteTemplate(AddressableAssetSettings settings, List<string> changes)
        {
            var template = FindTemplate(settings, AssetConventions.RemoteTemplate);
            if (template == null)
            {
                // 之前从列表里摘掉过的模板，.asset 文件还在，CreateAndAddGroupTemplate 会拒绝同名，要重新登记（见 docs/modules/assets-and-hot-update.md）。
                string path = $"{settings.GroupTemplateFolder}/{AssetConventions.RemoteTemplate}.asset";
                var existing = AssetDatabase.LoadAssetAtPath<AddressableAssetGroupTemplate>(path);
                if (existing != null) settings.AddGroupTemplateObject(existing);
                else settings.CreateAndAddGroupTemplate(AssetConventions.RemoteTemplate, RemoteTemplateDescription,
                    typeof(BundledAssetGroupSchema), typeof(ContentUpdateGroupSchema));
                template = FindTemplate(settings, AssetConventions.RemoteTemplate);
                changes.Add($"新建 {AssetConventions.RemoteTemplate} 组模板");
            }

            var bundled = (BundledAssetGroupSchema)template.GetSchemaByType(typeof(BundledAssetGroupSchema));
            var update = (ContentUpdateGroupSchema)template.GetSchemaByType(typeof(ContentUpdateGroupSchema));
            bool changed = false;
            if (bundled.BuildPath.Id != VariableId(settings, AssetConventions.RemoteBuildPath)) { bundled.BuildPath.SetVariableByName(settings, AssetConventions.RemoteBuildPath); changed = true; }
            if (bundled.LoadPath.Id != VariableId(settings, AssetConventions.RemoteLoadPath)) { bundled.LoadPath.SetVariableByName(settings, AssetConventions.RemoteLoadPath); changed = true; }
            // WebGL 不支持 LZMA（Addressables 文档），统一 LZ4。
            if (bundled.Compression != BundledAssetGroupSchema.BundleCompressionMode.LZ4) { bundled.Compression = BundledAssetGroupSchema.BundleCompressionMode.LZ4; changed = true; }
            if (bundled.BundleMode != BundledAssetGroupSchema.BundlePackingMode.PackTogether) { bundled.BundleMode = BundledAssetGroupSchema.BundlePackingMode.PackTogether; changed = true; }
            // 文件名带 hash：热更后的 bundle 和旧的不同名，CDN 缓存不会返回旧文件。
            if (bundled.BundleNaming != BundledAssetGroupSchema.BundleNamingStyle.AppendHash) { bundled.BundleNaming = BundledAssetGroupSchema.BundleNamingStyle.AppendHash; changed = true; }
            if (!bundled.UseAssetBundleCache) { bundled.UseAssetBundleCache = true; changed = true; }
            if (!bundled.UseAssetBundleCrc) { bundled.UseAssetBundleCrc = true; changed = true; }
            // 旧版本不自动清（热更新流程调整用户 2026-10-30 决定）：B+ 先下载、加载代码（Patch_Code 会加载新版本），
            // 再激活、进第一个场景；失败时回退到上一个可用版本，需要旧 bundle 还在缓存里。设成“加载新版本就清”会在回退前把旧版本删掉。
            // 首个场景成功后由启动协调器清旧版本；CleanBundleCache 只删新 catalog 完全不再引用的 bundle 名，同名 bundle 的旧版本要另外
            // 按当前版本清（第 3/5 块落实）。不主动清时，缓存空间不够时系统仍会自己删。
            if (bundled.AssetBundledCacheClearBehavior != BundledAssetGroupSchema.CacheClearBehavior.ClearWhenSpaceIsNeededInCache)
            {
                bundled.AssetBundledCacheClearBehavior = BundledAssetGroupSchema.CacheClearBehavior.ClearWhenSpaceIsNeededInCache;
                changed = true;
            }
            if (bundled.RetryCount != AssetConventions.RemoteRetryCount) { bundled.RetryCount = AssetConventions.RemoteRetryCount; changed = true; }
            if (bundled.Timeout != AssetConventions.RemoteTimeoutSeconds) { bundled.Timeout = AssetConventions.RemoteTimeoutSeconds; changed = true; }
            if (bundled.IncludeInBuild != true) { bundled.IncludeInBuild = true; changed = true; }
            if (update.StaticContent) { update.StaticContent = false; changed = true; }
            if (template.Description != RemoteTemplateDescription) { template.Description = RemoteTemplateDescription; changed = true; }
            if (EnsureProvider(bundled, localGroup: false, changes, AssetConventions.RemoteTemplate)) changed = true;
            if (changed)
            {
                EditorUtility.SetDirty(bundled);
                EditorUtility.SetDirty(update);
                EditorUtility.SetDirty(template);
                changes.Add($"{AssetConventions.RemoteTemplate} 模板的值按规范设置");
            }
            return template;
        }

        /// <summary>组的关键设置和模板一致（路径、压缩、打包方式、命名、缓存、CRC、重试、超时、是否可热更、是否参与构建）。</summary>
        static bool MatchesTemplate(AddressableAssetGroup group, AddressableAssetGroupTemplate template)
        {
            var g = group.GetSchema<BundledAssetGroupSchema>();
            var gu = group.GetSchema<ContentUpdateGroupSchema>();
            var t = (BundledAssetGroupSchema)template.GetSchemaByType(typeof(BundledAssetGroupSchema));
            var tu = (ContentUpdateGroupSchema)template.GetSchemaByType(typeof(ContentUpdateGroupSchema));
            if (g == null || gu == null) return false;
            bool expectStatic = AssetConventions.IsLocalGroup(group.Name) || tu.StaticContent;
            return g.BuildPath.Id == t.BuildPath.Id && g.LoadPath.Id == t.LoadPath.Id
                && g.Compression == t.Compression && g.BundleNaming == t.BundleNaming
                // Include in Build 也要和模板一致：关掉它时分组静默不进包，校验器现在会拦，这里也要能把它恢复回来。
                && g.IncludeInBuild == t.IncludeInBuild
                && g.UseAssetBundleCache == t.UseAssetBundleCache && g.UseAssetBundleCrc == t.UseAssetBundleCrc
                && g.AssetBundledCacheClearBehavior == t.AssetBundledCacheClearBehavior
                && g.RetryCount == t.RetryCount && g.Timeout == t.Timeout
                && gu.StaticContent == expectStatic
                // 远程组 = VerifiedAssetBundleProvider、ForceUniqueProvider=false；本地组 = 默认 AssetBundleProvider。
                && IsProvider(g, AssetConventions.IsLocalGroup(group.Name))
                // Test 组为了测"热更只下载变化的 bundle"改成了每个资源一个 bundle（见 docs/modules/assets-and-hot-update.md），打包方式不参与比较。
                && (group.Name == AssetConventions.TestGroup || g.BundleMode == t.BundleMode);
        }

        /// <summary>provider 类型：远程 = VerifiedAssetBundleProvider，本地 = 默认 AssetBundleProvider。</summary>
        internal static Type ExpectedProviderType(bool localGroup) =>
            localGroup ? typeof(AssetBundleProvider) : typeof(VerifiedAssetBundleProvider);

        static bool IsProvider(BundledAssetGroupSchema schema, bool localGroup)
        {
            Type actual = schema.AssetBundleProviderType.Value;
            if (actual != ExpectedProviderType(localGroup)) return false;
            // ForceUniqueProvider 会让 catalog provider id 变成 `<类型>_<组 guid>`，远程/本地统一关闭。
            return !schema.ForceUniqueProvider;
        }

        /// <summary>
        /// 把组的 bundle provider 写成要求的类型：用全新的 SerializedType（P0-3 的 m_CachedType 根因），
        /// 并关闭 ForceUniqueProvider。已符合时返回 false；改了返回 true（调用方负责 SetDirty）。
        /// </summary>
        internal static bool EnsureProvider(BundledAssetGroupSchema schema, bool localGroup, List<string> changes, string what)
        {
            if (schema == null) return false;
            bool changed = false;
            Type expected = ExpectedProviderType(localGroup);
            if (schema.AssetBundleProviderType.Value != expected)
            {
                SetProviderType(schema, expected);
                changed = true;
                changes.Add($"{what} provider = {expected.Name}（{(localGroup ? "本地 pass-through" : "远程 verified")}）");
            }
            if (schema.ForceUniqueProvider)
            {
                schema.ForceUniqueProvider = false;
                changed = true;
                changes.Add($"{what} 关闭 ForceUniqueProvider（provider id 必须是稳定的类型名）");
            }
            return changed;
        }

        /// <summary>AssetBundleProviderType 的 setter 是 internal；用新的 SerializedType 写私有字段（P0-3 已定位 m_CachedType 问题）。</summary>
        static void SetProviderType(BundledAssetGroupSchema schema, Type type)
        {
            FieldInfo field = typeof(BundledAssetGroupSchema).GetField("m_AssetBundleProviderType",
                BindingFlags.Instance | BindingFlags.NonPublic);
            if (field == null)
                throw new InvalidOperationException("BundledAssetGroupSchema.m_AssetBundleProviderType was not found; Addressables version changed.");
            field.SetValue(schema, new SerializedType { Value = type });
            EditorUtility.SetDirty(schema);
        }

        static void EnsureProductionProfile(AddressableAssetSettings settings, List<string> changes)
        {
            var profiles = settings.profileSettings;
            string devId = profiles.GetProfileId(AssetConventions.DevelopmentProfile);
            if (profiles.GetValueByName(devId, AssetConventions.RemoteLoadPath) != AssetConventions.DevelopmentRemoteLoadPath)
            {
                profiles.SetValue(devId, AssetConventions.RemoteLoadPath, AssetConventions.DevelopmentRemoteLoadPath);
                changes.Add($"{AssetConventions.DevelopmentProfile} profile 的 {AssetConventions.RemoteLoadPath} = {AssetConventions.DevelopmentRemoteLoadPath}（重新完整构建后生效）");
            }
            string id = profiles.GetProfileId(AssetConventions.ProductionProfile);
            if (string.IsNullOrEmpty(id))
            {
                id = profiles.AddProfile(AssetConventions.ProductionProfile, profiles.GetProfileId(AssetConventions.DevelopmentProfile));
                // 新 profile 的远程路径先设成占位，CDN 地址以后再填。
                profiles.SetValue(id, AssetConventions.RemoteBuildPath, AssetConventions.ProductionRemoteBuildPath);
                profiles.SetValue(id, AssetConventions.RemoteLoadPath, AssetConventions.ProductionRemoteLoadPath);
                changes.Add($"新建 {AssetConventions.ProductionProfile} profile（{AssetConventions.RemoteLoadPath} = {AssetConventions.ProductionRemoteLoadPath}，CDN 地址待定）");
            }
        }

        static void EnsureHostingService(AddressableAssetSettings settings, List<string> changes)
        {
            var manager = settings.HostingServicesManager;
            if (!manager.IsInitialized) manager.Initialize(settings);
            if (manager.HostingServices.Any(s => s.DescriptiveName == AssetConventions.HostingServiceName)) return;
            manager.AddHostingService(typeof(HttpHostingService), AssetConventions.HostingServiceName);
            changes.Add($"新建 Hosting Service「{AssetConventions.HostingServiceName}」（不自动启动，测远程流程时再开）");
        }

        static AddressableAssetGroupTemplate FindTemplate(AddressableAssetSettings settings, string name)
            => settings.GroupTemplateObjects.OfType<AddressableAssetGroupTemplate>().FirstOrDefault(t => t != null && t.Name == name);

        static string VariableId(AddressableAssetSettings settings, string variableName)
            => settings.profileSettings.GetProfileDataByName(variableName)?.Id;

        static void MarkDirty(AddressableAssetGroup group)
        {
            EditorUtility.SetDirty(group);
            foreach (var schema in group.Schemas) EditorUtility.SetDirty(schema);
        }
    }
}
