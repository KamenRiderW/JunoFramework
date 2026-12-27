using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using JunoFramework.Core.Assets;
using UnityEditor;
using UnityEditor.AddressableAssets.Settings;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace JunoFramework.EditorTools
{
    /// <summary>
    /// 场景/预制体组件和项目配置 SO 上 [AddressableKey] 字段的构建前校验（AssetKeyValidator 第 11 条的新增部分）。
    /// 范围：Addressables 非 Built In Data / Test / Patch_* 组里 Assets/ 下的 .unity/.prefab 条目，以及这些根的递归依赖里的
    /// JunoFramework ScriptableObject（含不在 Addressables 的 LevelDefinition、EnemyArchetype）；另外扫 Built In Data/Test 以外
    /// Addressables 条目里的 JunoFramework keyed SO 的 Required 空值（非空缺失仍由规则 11 报）。
    /// 先按依赖图预筛（带 keyed 字段的脚本路径 / JunoFramework keyed SO 类型），不命中的根不打开；场景叠加打开、本来没开才关，
    /// prefab 用 LoadPrefabContents/UnloadPrefabContents（finally）。读依赖失败时按 fail-open 扫这个根。
    /// 规则：Required 的 null/空串/空列表/列表里的空元素报 Error；非空值不在 Addressables key 集合报 Error。
    /// Addressables 条目里的 SO 的非空缺失由第 11 条报，这里只补 Required 空值，避免重复；按资产路径去重。
    /// 只读：不保存资产；测试通过 AssetKeyValidator.ContentScanOverride 注入假扫描器，生产默认永远走这里。
    /// </summary>
    internal static class KeyedContentValidator
    {
        /// <summary>一次扫描的计数/路径，供 CheckTest 和计时证据看预筛命中了哪些根（不改检查结论）。</summary>
        internal sealed class ScanSummary
        {
            public int Roots;
            public int HitRoots;
            public int ScenesOpened;
            public int PrefabsLoaded;
            public int ConfigsScanned;
            public int EntryConfigsScanned;
            /// <summary>实际 walk 到的 keyed 组件数（防“扫描器不再遍历组件”时测试仍绿）。</summary>
            public int KeyedComponents;
            /// <summary>实际 walk 到的 keyed 字段/元素次数（防“扫描器不再读字段”时测试仍绿）。</summary>
            public int KeyedFields;
            /// <summary>配置 SO 里实际 walk 到的 keyed 字段次数（防 ScanConfig 不再调 ScanObject）。</summary>
            public int KeyedConfigFields;
            public readonly List<string> HitRootPaths = new List<string>();
            public readonly List<string> OpenedScenePaths = new List<string>();
            public readonly List<string> PrefabPaths = new List<string>();
            public readonly List<string> ConfigPaths = new List<string>();
        }

        static HashSet<string> _keyedScripts;
        static Dictionary<Type, string> _scriptPaths;
        static Dictionary<Type, bool> _keyedTypes;

        /// <summary>扫 Addressables 非 Test/BuiltIn/Patch 组的场景/prefab 条目、依赖里的 JunoFramework keyed SO，以及 BuiltIn/Test 以外条目 SO 的 Required 空值；规则见类说明。</summary>
        internal static List<AssetIssue> Validate(AddressableAssetSettings settings) => Validate(settings, out _);

        internal static List<AssetIssue> Validate(AddressableAssetSettings settings, out ScanSummary summary)
        {
            summary = new ScanSummary();
            var issues = new List<AssetIssue>();
            if (settings == null) return issues;

            var keys = CollectKeys(settings);
            var entryAssets = CollectEntryAssets(settings);
            var keyedScripts = KeyedScriptPaths();
            var roots = CollectRoots(settings);
            summary.Roots = roots.Count;
            var visitedConfigs = new HashSet<string>(StringComparer.Ordinal);
            foreach (string path in roots)
            {
                List<string> dependencies = null;
                bool hit;
                try
                {
                    dependencies = AssetDatabase.GetDependencies(path, true) is string[] deps
                        ? new List<string>(deps)
                        : new List<string>();
                    hit = DependenciesHit(dependencies, keyedScripts);
                }
                catch (Exception e)
                {
                    // fail-open：读不出依赖时不能按不命中处理（会漏查），直接扫这个根。
                    Debug.LogWarning($"[AssetKeys] Key 内容扫描读不出 {path} 的依赖（{e.GetType().Name}: {e.Message}），改为直接扫这个根。");
                    hit = true;
                }
                if (!hit) continue;
                summary.HitRoots++;
                summary.HitRootPaths.Add(path);

                if (AssetConventions.IsSceneFile(path)) ScanScene(path, keys, issues, summary);
                else ScanPrefab(path, keys, issues, summary);

                if (dependencies == null) continue;
                foreach (string dependency in dependencies)
                {
                    if (!IsKeyedJunoFrameworkConfig(dependency)) continue;
                    ScanConfig(dependency, keys, entryAssets, visitedConfigs, issues, summary);
                }
            }

            // Addressables 条目里的 JunoFramework keyed SO 即使不是任何命中根的依赖，也要补扫 Required 空值
            //（非空缺失留给规则 11；条目集合 → checkMissingKeys=false）。组过滤与规则 11 一致：Built In Data/Test 以外。
            foreach (string path in CollectEntryConfigRoots(settings))
                ScanConfig(path, keys, entryAssets, visitedConfigs, issues, summary);
            return issues;
        }

        /// <summary>非 Built In Data/Test/Patch_* 组的场景/prefab 条目（Assets/ 下），按资产路径去重。</summary>
        internal static List<string> CollectRoots(AddressableAssetSettings settings)
        {
            var roots = new List<string>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            if (settings == null) return roots;
            foreach (var group in settings.groups)
            {
                if (group == null || group.Name == AssetConventions.BuiltInGroup || group.Name == AssetConventions.TestGroup ||
                    group.Name.StartsWith(AssetConventions.PatchGroupPrefix, StringComparison.Ordinal)) continue;
                foreach (var entry in group.entries)
                {
                    string path = entry.AssetPath;
                    if (string.IsNullOrEmpty(path) || !path.StartsWith("Assets/", StringComparison.Ordinal)) continue;
                    if (!AssetConventions.IsSceneFile(path) && !path.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase)) continue;
                    if (seen.Add(path)) roots.Add(path);
                }
            }
            return roots;
        }

        /// <summary>key 集合与第 11 条同口径：非 Built In Data 组的条目（含 Test/Patch_*）。</summary>
        static HashSet<string> CollectKeys(AddressableAssetSettings settings)
        {
            var keys = new HashSet<string>(StringComparer.Ordinal);
            foreach (var group in settings.groups)
            {
                if (group == null || group.Name == AssetConventions.BuiltInGroup) continue;
                foreach (var entry in group.entries)
                    if (!string.IsNullOrEmpty(entry.address)) keys.Add(entry.address);
            }
            return keys;
        }

        /// <summary>
        /// Addressables 条目资产（非 Built In Data 组，含 Test 组）：非空 key 缺失由第 11 条报，这里跳过避免重复。
        /// 注意：规则 11 的 ConfigKeyRefs 只扫 Built In Data/Test 以外；Test 组条目的非空缺失不在本项。
        /// </summary>
        static HashSet<string> CollectEntryAssets(AddressableAssetSettings settings)
        {
            var paths = new HashSet<string>(StringComparer.Ordinal);
            foreach (var group in settings.groups)
            {
                if (group == null || group.Name == AssetConventions.BuiltInGroup) continue;
                foreach (var entry in group.entries)
                    if (!string.IsNullOrEmpty(entry.AssetPath)) paths.Add(entry.AssetPath);
            }
            return paths;
        }

        /// <summary>Built In Data/Test 以外、Addressables 条目里的 JunoFramework keyed SO（补 Required 空值；按路径去重）。</summary>
        static List<string> CollectEntryConfigRoots(AddressableAssetSettings settings)
        {
            var paths = new List<string>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var group in settings.groups)
            {
                if (group == null || group.Name == AssetConventions.BuiltInGroup || group.Name == AssetConventions.TestGroup) continue;
                foreach (var entry in group.entries)
                {
                    string path = entry.AssetPath;
                    if (string.IsNullOrEmpty(path) || !IsKeyedJunoFrameworkConfig(path)) continue;
                    if (seen.Add(path)) paths.Add(path);
                }
            }
            return paths;
        }

        /// <summary>
        /// 内容根的递归依赖里有没有带 keyed 字段的脚本（.cs）或 JunoFramework keyed 配置（.asset）。
        /// keyed 脚本路径按 TypeCache + 反射算一次（含继承字段和可序列化类里的字段）。
        /// </summary>
        static bool DependenciesHit(List<string> dependencies, HashSet<string> keyedScripts)
        {
            foreach (string dependency in dependencies)
            {
                if (dependency.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
                {
                    if (keyedScripts.Contains(dependency)) return true;
                }
                else if (IsKeyedJunoFrameworkConfig(dependency))
                {
                    return true;
                }
            }
            return false;
        }

        static bool IsKeyedJunoFrameworkConfig(string path)
        {
            if (string.IsNullOrEmpty(path) || !path.StartsWith("Assets/", StringComparison.Ordinal) ||
                !path.EndsWith(".asset", StringComparison.OrdinalIgnoreCase)) return false;
            Type type = AssetDatabase.GetMainAssetTypeAtPath(path);
            if (type == null || !typeof(ScriptableObject).IsAssignableFrom(type)) return false;
            if (type.Namespace == null || !type.Namespace.StartsWith("JunoFramework", StringComparison.Ordinal)) return false;
            return TypeHasKeyedField(type);
        }

        /// <summary>带 [AddressableKey] 字段的 JunoFramework 组件/SO 的脚本路径（本次域内缓存）。派生类型和继承字段一起算。</summary>
        internal static HashSet<string> KeyedScriptPaths()
        {
            if (_keyedScripts != null) return _keyedScripts;
            _keyedScripts = new HashSet<string>(StringComparer.Ordinal);
            foreach (Type type in TypeCache.GetTypesDerivedFrom<UnityEngine.Object>())
            {
                if (type.Namespace == null || !type.Namespace.StartsWith("JunoFramework", StringComparison.Ordinal)) continue;
                if (!TypeHasKeyedField(type)) continue;
                string path = ScriptPathOf(type);
                if (!string.IsNullOrEmpty(path)) _keyedScripts.Add(path);
            }
            return _keyedScripts;
        }

        static string ScriptPathOf(Type type)
        {
            if (_scriptPaths == null) _scriptPaths = new Dictionary<Type, string>();
            if (_scriptPaths.TryGetValue(type, out string cached)) return cached;
            Type root = type;
            while (root.DeclaringType != null) root = root.DeclaringType;
            string found = null;
            string[] guids = AssetDatabase.FindAssets($"{root.Name} t:MonoScript");
            foreach (string guid in guids)
            {
                string path = AssetDatabase.GUIDToAssetPath(guid);
                var script = AssetDatabase.LoadAssetAtPath<MonoScript>(path);
                if (script != null && script.GetClass() == root)
                {
                    found = path;
                    break;
                }
            }
            if (found == null)
            {
                // GetClass 在个别导入状态下为空；文件名一致时仍按脚本处理（预筛宁可多扫，不漏根）。
                foreach (string guid in guids)
                {
                    string path = AssetDatabase.GUIDToAssetPath(guid);
                    if (string.Equals(System.IO.Path.GetFileNameWithoutExtension(path), root.Name, StringComparison.Ordinal))
                    {
                        found = path;
                        break;
                    }
                }
            }
            _scriptPaths[type] = found;
            return found;
        }

        /// <summary>类型（含基类字段、可序列化类/列表/数组的嵌套字段）里有没有 [AddressableKey]。</summary>
        internal static bool TypeHasKeyedField(Type type)
        {
            if (type == null) return false;
            if (_keyedTypes == null) _keyedTypes = new Dictionary<Type, bool>();
            if (_keyedTypes.TryGetValue(type, out bool cached)) return cached;
            bool result = WalkFields(type, 0);
            _keyedTypes[type] = result;
            return result;
        }

        static bool WalkFields(Type type, int depth)
        {
            if (type == null || depth > 8) return false;
            if (type.IsArray) return WalkFields(type.GetElementType(), depth + 1);
            if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(List<>))
                return WalkFields(type.GetGenericArguments()[0], depth + 1);
            if (type == typeof(string) || !type.IsClass) return false;
            bool isObject = typeof(UnityEngine.Object).IsAssignableFrom(type);
            if (!isObject && !type.IsDefined(typeof(SerializableAttribute), false)) return false;
            for (var current = type;
                 current != null && current != typeof(object) && current != typeof(ScriptableObject) && current != typeof(MonoBehaviour);
                 current = current.BaseType)
            foreach (var field in current.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
            {
                if (field.IsNotSerialized || !field.IsPublic && field.GetCustomAttribute<SerializeField>() == null) continue;
                if (field.GetCustomAttribute<AddressableKeyAttribute>() != null) return true;
                if (WalkFields(field.FieldType, depth + 1)) return true;
            }
            return false;
        }

        static void ScanScene(string path, HashSet<string> keys, List<AssetIssue> issues, ScanSummary summary)
        {
            Scene scene;
            bool opened;
            try
            {
                scene = UiLayoutRules.OpenSceneIfNeeded(path, out opened);
            }
            catch (Exception e)
            {
                issues.Add(Error($"Key 内容扫描打不开场景 {path}：{e.GetType().Name}: {e.Message}。" +
                                 "修复：确认场景文件存在、没有被锁住，然后重跑检查。"));
                return;
            }
            if (opened)
            {
                summary.ScenesOpened++;
                summary.OpenedScenePaths.Add(path);
            }
            try
            {
                foreach (GameObject root in scene.GetRootGameObjects())
                    ScanGameObject(root, path, keys, issues, summary);
            }
            finally
            {
                if (opened) EditorSceneManager.CloseScene(scene, true);
            }
        }

        static void ScanPrefab(string path, HashSet<string> keys, List<AssetIssue> issues, ScanSummary summary)
        {
            GameObject contents;
            try
            {
                contents = PrefabUtility.LoadPrefabContents(path);
            }
            catch (Exception e)
            {
                issues.Add(Error($"Key 内容扫描打不开预制体 {path}：{e.GetType().Name}: {e.Message}。" +
                                 "修复：确认资产存在、没有被锁住，然后重跑检查。"));
                return;
            }
            if (contents == null)
            {
                issues.Add(Error($"Key 内容扫描打不开预制体 {path}（LoadPrefabContents 返回空）。" +
                                 "修复：确认资产是有效的预制体，然后重跑检查。"));
                return;
            }
            summary.PrefabsLoaded++;
            summary.PrefabPaths.Add(path);
            try
            {
                ScanGameObject(contents, path, keys, issues, summary);
            }
            finally
            {
                PrefabUtility.UnloadPrefabContents(contents);
            }
        }

        static void ScanGameObject(GameObject root, string assetPath, HashSet<string> keys, List<AssetIssue> issues,
            ScanSummary summary)
        {
            foreach (var behaviour in root.GetComponentsInChildren<MonoBehaviour>(true))
            {
                if (behaviour == null) continue;
                Type type = behaviour.GetType();
                if (type.Namespace == null || !type.Namespace.StartsWith("JunoFramework", StringComparison.Ordinal)) continue;
                if (!TypeHasKeyedField(type)) continue;
                summary.KeyedComponents++;
                string where = $"{assetPath}：{behaviour.gameObject.name}（{type.Name}）";
                issues.AddRange(ScanObject(behaviour, assetPath, where, keys, checkMissingKeys: true,
                    onKeyedField: (field, at) => summary.KeyedFields++));
            }
        }

        static void ScanConfig(string path, HashSet<string> keys, HashSet<string> entryAssets, HashSet<string> visited,
            List<AssetIssue> issues, ScanSummary summary)
        {
            if (!visited.Add(path)) return;
            var asset = AssetDatabase.LoadMainAssetAtPath(path);
            if (!(asset is ScriptableObject scriptableObject)) return;
            Type type = scriptableObject.GetType();
            if (type.Namespace == null || !type.Namespace.StartsWith("JunoFramework", StringComparison.Ordinal)) return;
            if (!TypeHasKeyedField(type)) return;
            bool isEntry = entryAssets.Contains(path);
            summary.ConfigsScanned++;
            if (isEntry) summary.EntryConfigsScanned++;
            summary.ConfigPaths.Add(path);
            string where = $"{path}：{type.Name}";
            // Addressables 条目 SO 的非空 key 缺失由第 11 条报；这里只补 Required 空值，避免同一处报两次。
            issues.AddRange(ScanObject(scriptableObject, path, where, keys, checkMissingKeys: !isEntry,
                onKeyedField: (field, at) => summary.KeyedConfigFields++));
        }

        /// <summary>
        /// 纯字段判定（CheckTest 直接用它，不打开场景/预制体）：走目标的序列化字段（含列表、嵌套可序列化类），
        /// Required 的空值和非空缺失都报 Error；checkMissingKeys=false 时只查 Required 空值。
        /// owner 是消息里的资产/组件定位（如 "Assets/X.prefab：Ellen（PlayerAnimator）"）。
        /// onKeyedField 可选：每遇到一个 [AddressableKey] 字段/元素调一次（扫描计数用，不影响判定）。
        /// </summary>
        internal static List<AssetIssue> ScanObject(object target, string assetPath, string owner,
            ICollection<string> keys, bool checkMissingKeys, Action<FieldInfo, string> onKeyedField = null)
        {
            var issues = new List<AssetIssue>();
            if (target == null) return issues;
            string where = string.IsNullOrEmpty(owner) ? assetPath : owner;
            SerializedFields.Walk(target, where,
                (FieldInfo field, object value, string at) =>
                {
                    var attribute = field.GetCustomAttribute<AddressableKeyAttribute>();
                    if (attribute == null) return;
                    onKeyedField?.Invoke(field, at);
                    bool isListField = typeof(IList).IsAssignableFrom(field.FieldType);
                    bool isElement = at.EndsWith("]", StringComparison.Ordinal) && at.Contains("[");
                    if (value == null)
                    {
                        if (attribute.Required)
                        {
                            if (isElement) AddRequiredEmpty(issues, at, "是列表里的空元素（null）");
                            else if (isListField) AddRequiredEmpty(issues, at, "是空列表（null）");
                            else AddRequiredEmpty(issues, at, "为空（null）");
                        }
                        return;
                    }
                    if (value is string text)
                    {
                        if (text.Length == 0)
                        {
                            if (attribute.Required)
                                AddRequiredEmpty(issues, at, isElement ? "是空字符串（列表里的空元素）" : "是空字符串");
                            return;
                        }
                        if (checkMissingKeys && !keys.Contains(text)) AddMissing(issues, at, text);
                        return;
                    }
                    // [AddressableKey] 只支持 string 和 string 列表；其它类型不在本项范围。
                },
                (FieldInfo field, IList list, string at) =>
                {
                    var attribute = field.GetCustomAttribute<AddressableKeyAttribute>();
                    if (attribute == null) return;
                    onKeyedField?.Invoke(field, at);
                    if (!attribute.Required) return;
                    if (list.Count == 0) AddRequiredEmpty(issues, at, "是空列表");
                });
            return issues;
        }

        static void AddRequiredEmpty(List<AssetIssue> issues, string at, string current)
        {
            issues.Add(Error($"{at} 标了 [AddressableKey(Required = true)]，当前值{current}。" +
                             "修复：在 Inspector 里填上 Addressables 的 key（规则见 docs/modules/assets-and-hot-update.md 第 11 条）；确实可选时去掉 Required。"));
        }

        static void AddMissing(List<AssetIssue> issues, string at, string value)
        {
            issues.Add(Error($"{at} 的值为 '{value}'，不是 Addressables 里的 key（写错了？资源删了？）。" +
                             "修复：改成存在的 key，或先在 Addressables 里登记这个资源（规则见 docs/modules/assets-and-hot-update.md 第 11 条）。"));
        }

        static AssetIssue Error(string message) => new AssetIssue(IssueSeverity.Error, message);
    }
}
