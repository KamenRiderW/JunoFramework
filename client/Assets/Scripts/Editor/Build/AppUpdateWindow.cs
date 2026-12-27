using System.Collections.Generic;
using System.Linq;
using JunoFramework.Game;
using UnityEditor;
using UnityEditor.AddressableAssets;
using UnityEngine;

namespace JunoFramework.EditorTools
{
    /// <summary>
    /// 版本要求窗口：按平台改最低版本、最新版本和更新地址，保存后只上传一个文件就能生效。
    /// 菜单"远程内容/版本要求…"，按平台改最低版本、最新版本、更新地址（AppUpdateSettings），
    /// 保存时存进 ProjectSettings/JunoFrameworkAppUpdate.json，并写进已经构建过的远程产物文件夹（之后只上传 app_version.json 就生效）。
    /// </summary>
    public sealed class AppUpdateWindow : EditorWindow
    {
        readonly Dictionary<BuildTarget, AppVersionPolicy> _edits = new Dictionary<BuildTarget, AppVersionPolicy>();
        Vector2 _scroll;

        public static void Open()
        {
            var window = GetWindow<AppUpdateWindow>(true, "版本要求");
            window.minSize = new Vector2(520, 460);
            window.Reload();
            window.Show();
        }

        void OnEnable() => Reload();

        void Reload()
        {
            _edits.Clear();
            foreach (var target in AppUpdateSettings.Platforms)
            {
                var policy = AppUpdateSettings.PolicyFor(target);
                _edits[target] = new AppVersionPolicy { minVersion = policy.minVersion, latestVersion = policy.latestVersion, updateUrl = policy.updateUrl };
            }
        }

        void OnGUI()
        {
            string bundleVersion = PlayerSettings.bundleVersion;
            AppVersion.TryParse(bundleVersion, out var buildVersion);
            EditorGUILayout.LabelField($"Player Settings 的 Version：{bundleVersion}{(buildVersion == null ? "（不是版本号，出包会被拦下）" : "")}", EditorStyles.boldLabel);
            EditorGUILayout.HelpBox(
                "低于最低版本的客户端要更新才能进游戏；低于最新版本的提示一次（能跳过）。空着 = 不要求。WebGL 不用填更新地址（刷新页面就是新版本）。\n" +
                "要强更时：新安装包在各个商店都上架以后，再提高最低版本、保存、只上传 app_version.json。提前上传会把旧版本的玩家逼去还没有新版本的商店。",
                MessageType.Info);

            _scroll = EditorGUILayout.BeginScrollView(_scroll);
            bool anyProblem = false;
            foreach (var target in AppUpdateSettings.Platforms)
            {
                var policy = _edits[target];
                EditorGUILayout.Space(6);
                EditorGUILayout.LabelField(JunoFrameworkTools.PlatformName(target), EditorStyles.boldLabel);
                policy.minVersion = EditorGUILayout.TextField("最低版本", policy.minVersion).Trim();
                policy.latestVersion = EditorGUILayout.TextField("最新版本", policy.latestVersion).Trim();
                using (new EditorGUI.DisabledScope(target == BuildTarget.WebGL && string.IsNullOrEmpty(policy.updateUrl)))
                    policy.updateUrl = EditorGUILayout.TextField("更新地址", policy.updateUrl).Trim();
                string problem = AppUpdateSettings.PolicyProblem(target, policy, buildVersion);
                if (problem != null)
                {
                    anyProblem = true;
                    EditorGUILayout.HelpBox(problem, MessageType.Error);
                }
            }
            EditorGUILayout.EndScrollView();

            EditorGUILayout.Space(8);
            using (new EditorGUILayout.HorizontalScope())
            {
                if (GUILayout.Button("还原（重新读文件）")) Reload();
                using (new EditorGUI.DisabledScope(anyProblem))
                    if (GUILayout.Button("保存并写进远程产物")) SaveWithConfirm();
            }
        }

        void SaveWithConfirm()
        {
            var changed = AppUpdateSettings.Platforms
                .Where(t => AppUpdateSettings.PolicyFor(t).ToString() != _edits[t].ToString())
                .Select(t => $"{JunoFrameworkTools.PlatformName(t)}：{AppUpdateSettings.PolicyFor(t)} → {_edits[t]}")
                .ToList();
            if (changed.Count == 0)
            {
                EditorUtility.DisplayDialog("版本要求", "没有改动。", "好");
                return;
            }
            string message = "要改的：\n" + string.Join("\n", changed) + "\n\n" +
                             $"会改 {AppUpdateSettings.FilePath}（用 git 还原），并写进已经构建过的远程产物文件夹（ServerData/…/app_version.json）。\n\n" +
                             "提高了最低版本的：确认新安装包已经在商店上架了吗？";
            if (!EditorUtility.DisplayDialog("保存版本要求", message, "保存", "取消")) return;
            AppUpdateSettings.Save(_edits);
            var written = AppUpdateSettings.WriteToBuiltFolders(AddressableAssetSettingsDefaultObject.Settings);
            Debug.Log($"[Build] 版本要求已保存（{AppUpdateSettings.FilePath}）：\n- {string.Join("\n- ", changed)}\n" +
                      (written.Count > 0 ? "写进了（上传到 CDN 对应的位置就生效）：\n- " + string.Join("\n- ", written) : "还没有构建过的远程产物，下次构建时写进去。"));
        }
    }
}
