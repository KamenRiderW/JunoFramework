using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using JunoFramework.Core.Diagnostics;
using UnityEngine;

namespace JunoFramework.Core.Assets
{
    /// <summary>
    /// `cache-state.json` 的派生内容。
    /// 字段是 schema、installBaseline、generations[]、active[]、pending[]。
    /// 它**不是**清理/回滚的权威（权威是 guard + 已验证签名索引）；读写失败只影响诊断/证据，绝不据此删除文件。
    /// </summary>
    [Serializable]
    public sealed class VerifiedCacheState
    {
        public const int CurrentSchema = 1;

        public int schema = CurrentSchema;
        public string installBaseline;
        public List<Generation> generations = new List<Generation>();
        public List<string> active = new List<string>();

        /// <summary>pending 引用（当前正在尝试的内容）；没有 pending 时为空。</summary>
        public List<string> pending = new List<string>();

        public string timeUtc;

        [Serializable]
        public sealed class Generation
        {
            public long sequence;
            public string payloadHash;
            public string catalogHash;
            public List<string> hashes = new List<string>();
        }
    }

    /// <summary>
    /// `persistentDataPath/JunoFrameworkContent/cache-state.json` 的原子写/读（temp + replace + checksum）。
    /// 文件格式：第一行是 payload 的 SHA-256，第二行起是 <see cref="VerifiedCacheState"/> 的 JSON；checksum 不符按损坏处理。
    /// 清理计划不从这份文件读取（cache-state 损坏/丢失不能成为删除依据）；它只给开发者面板/证据和派生 active 快照。
    /// </summary>
    public static class VerifiedContentCacheStateStore
    {
        public const string FileName = "cache-state.json";

        public static string PathFor(string persistentDataPath = null)
        {
            string root = string.IsNullOrEmpty(persistentDataPath) ? Application.persistentDataPath : persistentDataPath;
            return Path.Combine(root, VerifiedContentCache.RootFolderName, FileName);
        }

        /// <summary>原子写：先写临时文件，checksum 行 + JSON 一次换入。失败只打警告，返回 false。</summary>
        public static bool Write(string path, VerifiedCacheState state)
        {
            if (string.IsNullOrEmpty(path) || state == null) return false;
            try
            {
                state.schema = VerifiedCacheState.CurrentSchema;
                state.installBaseline = Application.version;
                state.timeUtc = DateTime.UtcNow.ToString("o");
                string payload = JsonUtility.ToJson(state, true);
                string checksum = VerifiedIndexStoreSha(payload);
                string directory = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
                string temp = path + ".tmp";
                File.WriteAllText(temp, checksum + "\n" + payload, new UTF8Encoding(false));
                if (File.Exists(path))
                {
                    try
                    {
                        // 原子替换：旧文件在换入成功前一直存在（崩溃窗口里不会出现“文件不存在”）。
                        File.Replace(temp, path, null);
                    }
                    catch (PlatformNotSupportedException)
                    {
                        // 个别平台没有 File.Replace（例如虚拟文件系统）；退回先删再换，派生文件允许这个窗口。
                        File.Delete(path);
                        File.Move(temp, path);
                    }
                }
                else
                {
                    File.Move(temp, path);
                }
                return true;
            }
            catch (Exception e)
            {
                GameLog.Warn($"[Content] Could not write the derived cache state: {e.Message}");
                return false;
            }
        }

        /// <summary>读并校验 checksum；文件不存在/损坏/旧 schema 返回 false（调用方只作诊断，不能据此清理）。</summary>
        public static bool TryRead(string path, out VerifiedCacheState state, out string error)
        {
            state = null;
            error = null;
            try
            {
                if (string.IsNullOrEmpty(path) || !File.Exists(path))
                {
                    error = "missing";
                    return false;
                }
                string text = File.ReadAllText(path);
                int newline = text.IndexOf('\n');
                if (newline <= 0)
                {
                    error = "no checksum line";
                    return false;
                }
                string checksum = text.Substring(0, newline).Trim();
                string payload = text.Substring(newline + 1);
                if (!string.Equals(checksum, VerifiedIndexStoreSha(payload), StringComparison.Ordinal))
                {
                    error = "checksum mismatch";
                    return false;
                }
                var parsed = JsonUtility.FromJson<VerifiedCacheState>(payload);
                if (parsed == null || parsed.schema != VerifiedCacheState.CurrentSchema)
                {
                    error = parsed == null ? "empty" : $"schema {parsed.schema}";
                    return false;
                }
                state = parsed;
                return true;
            }
            catch (Exception e)
            {
                error = e.Message;
                return false;
            }
        }

        static string VerifiedIndexStoreSha(string text)
        {
            using (var sha = System.Security.Cryptography.SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(Encoding.UTF8.GetBytes(text ?? ""));
                var builder = new StringBuilder(hash.Length * 2);
                foreach (byte b in hash) builder.Append(b.ToString("x2"));
                return builder.ToString();
            }
        }
    }
}
