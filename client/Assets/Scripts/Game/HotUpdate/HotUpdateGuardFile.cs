using System;
using System.IO;
using JunoFramework.Core.Diagnostics;
using UnityEngine;

namespace JunoFramework.Game.HotUpdate
{
    /// <summary>
    /// 热更新状态文件：Application.persistentDataPath 下的一个小 JSON。
    /// 热更新流程见 `docs/modules/assets-and-hot-update.md`；不用 PlayerPrefs。
    /// 先写临时文件再换掉原文件；WebGL 的模板已打开 autoSyncPersistentDataPath，崩溃/关页面前会落盘。
    /// 文件损坏、读失败时按"没有 guard"处理并打日志，不能把玩家永久隔离在安装包基线之外。
    /// </summary>
    public sealed class HotUpdateGuardFile : IHotUpdateGuardStore
    {
        /// <summary>状态文件夹（和备份放在一起；不是 PlayerPrefs）。</summary>
        public const string FolderName = "JunoFrameworkHotUpdate";
        public const string FileName = "guard.json";

        readonly string _path;

        /// <param name="path">null = persistentDataPath/JunoFrameworkHotUpdate/guard.json（测试可以指定临时路径）。</param>
        public HotUpdateGuardFile(string path = null)
        {
            _path = string.IsNullOrEmpty(path) ? DefaultPath : path;
        }

        public bool LastLoadWasCorrupt { get; private set; }

        public static string DefaultPath =>
            Path.Combine(Application.persistentDataPath, FolderName, FileName);

        public HotUpdateGuard Load()
        {
            LastLoadWasCorrupt = false;
            try
            {
                if (!File.Exists(_path)) return null;
                string json = File.ReadAllText(_path);
                if (string.IsNullOrWhiteSpace(json)) return Corrupt("it is empty");
                var guard = JsonUtility.FromJson<HotUpdateGuard>(json);
                if (guard == null) return Corrupt("it is not a JSON object");
                if (guard.schema != HotUpdateGuard.CurrentSchema)
                    return Corrupt($"schema {guard.schema} is not {HotUpdateGuard.CurrentSchema}");
                // JsonUtility 把为 null 的嵌套对象写成 `{}`，读回来就变成“有这一项、字段全空”的对象。
                // 不还原成 null 的话，一次成功之后下次启动会以为有一个 attempts=0 的 pending 和一个空备份，
                // 每次启动都去恢复一个不存在的备份、最后删掉运行时目录缓存。空的 verified 同理。
                if (guard.pending != null && string.IsNullOrEmpty(guard.pending.manifestHash)) guard.pending = null;
                if (guard.backup != null && string.IsNullOrEmpty(guard.backup.kind)) guard.backup = null;
                if (guard.verified != null && string.IsNullOrEmpty(guard.verified.manifestHash)) guard.verified = null;
                // 旧 schema 2 guard 没有 trustedKeyIds：补齐成空数组，由 EnsureSigningKey 初始化。
                if (guard.trustedKeyIds == null) guard.trustedKeyIds = Array.Empty<string>();
                return guard;
            }
            catch (Exception e)
            {
                return Corrupt(e.Message);
            }
        }

        public bool Save(HotUpdateGuard guard)
        {
            if (guard == null) throw new ArgumentNullException(nameof(guard));
            string temp = _path + ".tmp";
            try
            {
                string dir = Path.GetDirectoryName(_path);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) Directory.CreateDirectory(dir);
                File.WriteAllText(temp, JsonUtility.ToJson(guard, true));
                Replace(temp, _path);
                return true;
            }
            catch (Exception e)
            {
                GameLog.Error($"[HotUpdate] Could not write the guard file '{_path}': {e}");
                TryDelete(temp);
                return false;
            }
        }

        public void Delete()
        {
            TryDelete(_path);
            TryDelete(_path + ".tmp");
        }

        HotUpdateGuard Corrupt(string reason)
        {
            LastLoadWasCorrupt = true;
            GameLog.Warn($"[HotUpdate] The guard file '{_path}' is not usable ({reason}); treating it as no guard and using the built-in content.");
            return null;
        }

        static void Replace(string temp, string path)
        {
            if (!File.Exists(path))
            {
                File.Move(temp, path);
                return;
            }
            try
            {
                File.Replace(temp, path, null);
            }
            catch (Exception)
            {
                // 有的平台（WebGL 的文件系统、部分移动端）不支持 File.Replace：删掉再换。最坏情况下崩在两步之间，
                // 下一次启动把文件当损坏处理（按无 guard、安装包基线），不会永久隔离。
                File.Delete(path);
                File.Move(temp, path);
            }
        }

        static void TryDelete(string path)
        {
            try
            {
                if (File.Exists(path)) File.Delete(path);
            }
            catch (Exception e)
            {
                GameLog.Warn($"[HotUpdate] Could not delete '{path}': {e.Message}");
            }
        }
    }
}
