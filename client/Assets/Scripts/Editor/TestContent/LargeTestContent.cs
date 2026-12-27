using System.IO;
using UnityEditor;
using UnityEditor.AddressableAssets;
using UnityEngine;

namespace JunoFramework.EditorTools
{
    /// <summary>
    /// 生成、删除一个 60 MB 的测试资源，用来测大量下载的进度显示和用手机流量下载前的询问。
    /// 资源是 60 MB 随机字节（压缩不掉），key Test/TestLargeData，放在 Test 组、label Preload_TestLarge。
    /// 用来测大下载量的进度显示和用手机流量下载前的询问（阈值 50 MB）。文件太大，不进 git（.gitignore），用完用菜单删除；
    /// 删除时连同 Addressables 条目一起删，label 保留（空 label 下载时直接跳过）。生成或删除之后要重新做完整构建。
    /// 运行时用开发者面板的 Download Large Test Content 下载（SmokeTestRunner）。
    /// </summary>
    public static class LargeTestContent
    {
        public const string AssetPath = "Assets/Data/Test/TestLargeData.bytes";
        public const string Key = "Test/TestLargeData";
        public const string Label = "Preload_TestLarge";
        public const int SizeBytes = 60 * 1024 * 1024;

        public static void Create()
        {
            var settings = AddressableAssetSettingsDefaultObject.Settings;
            if (settings == null)
            {
                Debug.LogError("[Test] 没有生成：没有 Addressables 设置。");
                return;
            }
            var group = settings.FindGroup(AssetConventions.TestGroup);
            if (group == null)
            {
                Debug.LogError($"[Test] 没有生成：找不到 Addressables 的 {AssetConventions.TestGroup} 分组（docs/modules/assets-and-hot-update.md）。");
                return;
            }
            string fullPath = BuildPaths.Resolve(AssetPath);
            Directory.CreateDirectory(Path.GetDirectoryName(fullPath));
            if (!File.Exists(fullPath) || new FileInfo(fullPath).Length != SizeBytes)
            {
                var data = new byte[SizeBytes];
                new System.Random(20260924).NextBytes(data); // 固定种子：重新生成时内容一样，bundle hash 不变
                File.WriteAllBytes(fullPath, data);
                AssetDatabase.ImportAsset(AssetPath);
            }

            string guid = AssetDatabase.AssetPathToGUID(AssetPath);
            var entry = settings.CreateOrMoveEntry(guid, group);
            if (entry == null)
            {
                Debug.LogError($"[Test] 没有生成完：建不出 {AssetPath} 的 Addressables 条目，文件已经生成但没登记。");
                return;
            }
            entry.address = Key;
            settings.AddLabel(Label);
            if (!entry.SetLabel(Label, true))
            {
                Debug.LogError($"[Test] {AssetPath} 已经生成、条目也建了，但 label {Label} 没加上（挑内容时按它选）。");
                return;
            }
            AssetDatabase.SaveAssets();
            Debug.Log($"[Test] 已生成 {AssetPath}（{SizeBytes / (1024 * 1024)} MB，key {Key}，label {Label}）。记得重新做完整构建；用完用 JunoFramework/自检工具/删除大下载测试资源 删除。");
        }

        public static void Remove()
        {
            var settings = AddressableAssetSettingsDefaultObject.Settings;
            if (settings == null)
            {
                Debug.LogError("[Test] 删除中止：没有 Addressables 设置，先确认条目能去掉再删文件。");
                return;
            }
            string guid = AssetDatabase.AssetPathToGUID(AssetPath);
            bool hadEntry = false;
            if (!string.IsNullOrEmpty(guid))
            {
                var entry = settings.FindAssetEntry(guid);
                hadEntry = entry != null;
                if (hadEntry && !settings.RemoveAssetEntry(guid))
                {
                    // 条目去不掉就不删文件：留着下次还能再删，不会留下指向空文件的条目。
                    Debug.LogError($"[Test] 删除中止：{AssetPath} 的 Addressables 条目去不掉，文件没删。再试一次，或者先在 Addressables Groups 里手动去掉。");
                    return;
                }
                if (hadEntry) AssetDatabase.SaveAssets();
            }
            string fullPath = BuildPaths.Resolve(AssetPath);
            string metaPath = BuildPaths.Resolve(AssetPath + ".meta");
            bool hadFile = File.Exists(fullPath);
            try
            {
                if (hadFile) File.Delete(fullPath);
                if (File.Exists(metaPath)) File.Delete(metaPath);
            }
            catch (System.Exception e)
            {
                Debug.LogError($"[Test] 删除 {AssetPath} 失败：{e.Message}。条目{(hadEntry ? "已经去掉" : "不在了")}，文件还在。");
                return;
            }
            AssetDatabase.Refresh();
            Debug.Log(hadFile || hadEntry
                ? $"[Test] 已删除 {AssetPath} 和它的 Addressables 条目（label {Label} 保留）。记得重新做完整构建。"
                : $"[Test] 没有找到 {AssetPath} 和它的 Addressables 条目，不用删（label {Label} 保留）。");
        }

        public static bool Exists => File.Exists(BuildPaths.Resolve(AssetPath));
    }
}
