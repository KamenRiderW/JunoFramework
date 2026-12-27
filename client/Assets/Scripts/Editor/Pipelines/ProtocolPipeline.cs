using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Google.Protobuf;
using Google.Protobuf.Reflection;
using Debug = UnityEngine.Debug;

namespace JunoFramework.EditorTools
{
    /// <summary>
    /// 协议转换的流水线：调 protoc 把协议转成 C# 代码并查协议规矩，结果先放在临时目录。
    /// docs/modules/network-and-login.md。调固定版本的 protoc（Tools/protoc）把 Protocol/ 下的 .proto 转成 C#，
    /// 输出到临时目录；按 protoc 给的描述信息查协议规矩；生成 ProtocolFiles.Generated.cs（协议版本 Protocol/VERSION、所有协议文件的列表）。
    /// 不碰工程里的文件：转换菜单（ProtocolConverter）把结果同步进工程，协议规矩（ProtocolRules）拿结果和工程里的比。
    /// 规矩：proto3；package 是 junoframework 或 junoframework.xxx；C# 命名空间以 JunoFramework.Protocol 开头；有带编号的消息的文件要写编号段
    /// (junoframework.msg_id_base)，1000 的整数倍、各文件不重复；编号在段里（0 段从 1 开始）、全局不重复；顶层的消息、枚举名不和 UnityEngine 里的类同名
    /// （嵌套的生成在外层的 Types 里，不会冲突）。
    /// 生成后用 GeneratedCodeMarkerCheck 查输出代码的 &lt;auto-generated&gt; 标记，缺了加 Errors（只报错，不改生成文件）。
    /// </summary>
    public static class ProtocolPipeline
    {
        public const string ProtocolFolder = "Protocol";
        public const string VersionFile = "VERSION";
        public const string ProtocPath = "Tools/protoc/bin/protoc.exe";
        public const string ProtocIncludeFolder = "Tools/protoc/include";
        public const string CodeFolder = "Assets/Scripts/Shared/Protocol/Generated";
        public const string WorkFolder = "Library/JunoFramework/Protocol";
        public const string FilesClassFileName = "ProtocolFiles.Generated.cs";

        /// <summary>options.proto 里两个自定义选项的字段号（检查时自己按字段号读，不依赖工程里已经编译的旧代码）。</summary>
        public const int MsgIdField = 50001;
        public const int MsgIdBaseField = 50002;

        public const uint SegmentSize = 1000;

        static readonly Extension<MessageOptions, uint> MsgIdOption =
            new Extension<MessageOptions, uint>(MsgIdField, FieldCodec.ForUInt32(WireFormat.MakeTag(MsgIdField, WireFormat.WireType.Varint)));

        static readonly Extension<Google.Protobuf.Reflection.FileOptions, uint> MsgIdBaseOption =
            new Extension<Google.Protobuf.Reflection.FileOptions, uint>(MsgIdBaseField, FieldCodec.ForUInt32(WireFormat.MakeTag(MsgIdBaseField, WireFormat.WireType.Varint)));

        public sealed class MessageInfo
        {
            public string FullName;
            public string File;
            public uint Id;
        }

        public sealed class Result
        {
            public bool Ok => Errors.Count == 0;
            public readonly List<string> Errors = new List<string>();

            /// <summary>生成的代码：相对 CodeFolder 的路径（/ 分隔）→ 内容（统一 LF）。含 ProtocolFiles.Generated.cs。</summary>
            public readonly SortedDictionary<string, byte[]> Code = new SortedDictionary<string, byte[]>(StringComparer.Ordinal);

            /// <summary>带编号的消息，按编号排。</summary>
            public readonly List<MessageInfo> Messages = new List<MessageInfo>();

            public readonly List<string> Files = new List<string>();
            public uint Version;
            public double Seconds;
        }

        public static Result RunForProject() => Run(ProtocolFolder, WorkFolder, UnityTypeNames());

        /// <param name="protocolFolder">放 .proto 和 VERSION 的目录（工程是 Protocol/，正反例用 Library 下的临时目录）。</param>
        /// <param name="workFolder">临时输出目录（会被清空）。</param>
        /// <param name="reservedNames">顶层的消息、枚举名不能用的名字（UnityEngine 命名空间里的类名）。</param>
        public static Result Run(string protocolFolder, string workFolder, ISet<string> reservedNames)
        {
            var result = new Result();
            var watch = Stopwatch.StartNew();
            try
            {
                RunProtoc(protocolFolder, workFolder, result);
                if (result.Ok)
                    GeneratedCodeMarkerCheck.AddProblems(Path.Combine(BuildPaths.Resolve(workFolder), "cs"), "协议代码", result.Errors);
                if (result.Ok) Collect(protocolFolder, workFolder, reservedNames, result);
            }
            catch (Exception e)
            {
                result.Errors.Add($"转换出错：{e.Message}");
            }
            result.Seconds = watch.Elapsed.TotalSeconds;
            return result;
        }

        // ---- 调 protoc ----

        static void RunProtoc(string protocolFolder, string workFolder, Result result)
        {
            string protocolDir = BuildPaths.Resolve(protocolFolder);
            if (!Directory.Exists(protocolDir))
            {
                result.Errors.Add($"找不到协议目录 {protocolFolder}");
                return;
            }
            string protoc = BuildPaths.Resolve(ProtocPath);
            if (!File.Exists(protoc))
            {
                result.Errors.Add($"找不到 protoc（{ProtocPath}），见 Tools/protoc/README.md");
                return;
            }
            var files = Directory.GetFiles(protocolDir, "*.proto", SearchOption.TopDirectoryOnly)
                .Select(Path.GetFileName).OrderBy(f => f, StringComparer.Ordinal).ToList();
            if (Directory.GetFiles(protocolDir, "*.proto", SearchOption.AllDirectories).Length != files.Count)
                result.Errors.Add($".proto 文件都直接放在 {protocolFolder}/ 下，不要放子目录");
            if (files.Count == 0)
            {
                result.Errors.Add($"{protocolFolder}/ 下没有 .proto 文件");
                return;
            }
            result.Files.AddRange(files);

            string work = BuildPaths.Resolve(workFolder);
            if (Directory.Exists(work)) Directory.Delete(work, true);
            Directory.CreateDirectory(Path.Combine(work, "cs"));

            var args = new StringBuilder();
            args.Append("-I .");  // 工作目录就是协议目录；输入的文件名按它映射（给绝对路径的 -I 时，相对路径的输入文件对不上）
            args.Append(" -I ").Append(Quote(BuildPaths.Resolve(ProtocIncludeFolder)));
            args.Append(" --csharp_out=").Append(Quote(Path.Combine(work, "cs")));
            args.Append(" --descriptor_set_out=").Append(Quote(Path.Combine(work, "descriptors.pb")));
            args.Append(" --include_imports");
            foreach (string file in files) args.Append(' ').Append(Quote(file));

            var start = new ProcessStartInfo(protoc, args.ToString())
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
                WorkingDirectory = protocolDir,
            };
            using (var process = Process.Start(start))
            {
                if (process == null)
                {
                    result.Errors.Add("protoc 没能启动");
                    return;
                }
                var stdout = process.StandardOutput.ReadToEndAsync();
                var stderr = process.StandardError.ReadToEndAsync();
                if (!process.WaitForExit(60000))
                {
                    try { process.Kill(); } catch (Exception) { }
                    result.Errors.Add("protoc 一分钟还没跑完，已结束它");
                    return;
                }
                process.WaitForExit();
                if (process.ExitCode == 0) return;
                string text = (stdout.Result + "\n" + stderr.Result).Trim();
                foreach (string line in text.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0))
                    result.Errors.Add("protoc：" + line.Replace(protocolDir.Replace('\\', '/') + "/", "").Replace(protocolDir + "\\", ""));
                if (result.Errors.Count == 0) result.Errors.Add($"protoc 失败（退出码 {process.ExitCode}，没有输出）");
            }
        }

        // ---- 查规矩、收集结果 ----

        static void Collect(string protocolFolder, string workFolder, ISet<string> reservedNames, Result result)
        {
            string work = BuildPaths.Resolve(workFolder);
            result.Version = ReadVersion(protocolFolder, result);

            var registry = new ExtensionRegistry { MsgIdOption, MsgIdBaseOption };
            var set = FileDescriptorSet.Parser.WithExtensionRegistry(registry).ParseFrom(File.ReadAllBytes(Path.Combine(work, "descriptors.pb")));
            var ours = set.File.Where(f => result.Files.Contains(f.Name)).ToList();
            var byId = new Dictionary<uint, MessageInfo>();
            var bases = new Dictionary<uint, string>();

            foreach (var file in ours)
            {
                if (file.Syntax != "proto3") result.Errors.Add($"{file.Name}：要用 proto3（文件开头写 syntax = \"proto3\";），现在是 {(string.IsNullOrEmpty(file.Syntax) ? "proto2" : file.Syntax)}");
                if (file.Package != "junoframework" && !file.Package.StartsWith("junoframework.", StringComparison.Ordinal))
                    result.Errors.Add($"{file.Name}：package 要是 junoframework 或 junoframework.<模块>（现在是 {(string.IsNullOrEmpty(file.Package) ? "空的" : file.Package)}）");
                string ns = file.Options?.CsharpNamespace ?? "";
                if (ns != "JunoFramework.Protocol" && !ns.StartsWith("JunoFramework.Protocol.", StringComparison.Ordinal))
                    result.Errors.Add($"{file.Name}：要写 option csharp_namespace = \"JunoFramework.Protocol.<模块>\";（现在是 {(ns.Length == 0 ? "没写" : ns)}）");

                var messages = new List<(string name, uint id)>();
                foreach (var message in file.MessageType) CollectMessages(file, message, "", messages, reservedNames, result);
                foreach (var e in file.EnumType) CheckName(file, e.Name, e.Name, "枚举", reservedNames, result);
                if (messages.Count == 0) continue;

                bool hasBase = file.Options != null && file.Options.HasExtension(MsgIdBaseOption);
                if (!hasBase)
                {
                    result.Errors.Add($"{file.Name}：有带编号的消息，要写这个文件的编号段 option (junoframework.msg_id_base) = <1000 的整数倍>;");
                    continue;
                }
                uint idBase = file.Options.GetExtension(MsgIdBaseOption);
                if (idBase % SegmentSize != 0)
                {
                    result.Errors.Add($"{file.Name}：编号段 {idBase} 要是 {SegmentSize} 的整数倍");
                    continue;
                }
                if (bases.TryGetValue(idBase, out string other))
                    result.Errors.Add($"{file.Name}：编号段 {idBase} 和 {other} 重复了");
                else bases[idBase] = file.Name;

                uint low = Math.Max(idBase, 1), high = idBase + SegmentSize - 1;
                foreach (var (name, id) in messages)
                {
                    if (id < low || id > high) result.Errors.Add($"{file.Name}：{name} 的编号 {id} 不在这个文件的编号段 {low}–{high} 里");
                    if (byId.TryGetValue(id, out var existing))
                        result.Errors.Add($"消息编号 {id} 重复：{existing.FullName}（{existing.File}）和 {name}（{file.Name}）");
                    else byId[id] = new MessageInfo { FullName = name, File = file.Name, Id = id };
                }
            }
            result.Messages.AddRange(byId.Values.OrderBy(m => m.Id));
            if (!result.Ok) return;

            // 生成的代码（统一 LF）和 ProtocolFiles.Generated.cs。
            string csFolder = Path.Combine(work, "cs");
            var reflectionClasses = new List<string>();
            foreach (string path in Directory.GetFiles(csFolder, "*.cs", SearchOption.AllDirectories).OrderBy(p => p, StringComparer.Ordinal))
            {
                string relative = path.Substring(csFolder.Length + 1).Replace('\\', '/');
                string text = File.ReadAllText(path, Encoding.UTF8).Replace("\r\n", "\n");
                if (relative == FilesClassFileName)
                {
                    result.Errors.Add($"有一个 .proto 生成了 {FilesClassFileName}，和转换工具生成的文件重名：给那个文件换个名字");
                    continue;
                }
                result.Code[relative] = Encoding.UTF8.GetBytes(text);
                var ns = Regex.Match(text, @"^namespace ([\w.]+) \{", RegexOptions.Multiline);
                var cls = Regex.Match(text, @"public static partial class (\w+Reflection) \{");
                if (ns.Success && cls.Success) reflectionClasses.Add($"global::{ns.Groups[1].Value}.{cls.Groups[1].Value}.Descriptor");
            }
            result.Code[FilesClassFileName] = Encoding.UTF8.GetBytes(FilesClassSource(result.Version, reflectionClasses));
        }

        static void CollectMessages(FileDescriptorProto file, DescriptorProto message, string outer, List<(string name, uint id)> messages,
            ISet<string> reservedNames, Result result)
        {
            string name = outer.Length == 0 ? message.Name : outer + "." + message.Name;
            string fullName = string.IsNullOrEmpty(file.Package) ? name : file.Package + "." + name;
            // 只查顶层的名字：嵌套的消息、枚举生成在外层的 Types 里（Outer.Types.Name），不会和 UnityEngine 的类冲突
            if (outer.Length == 0) CheckName(file, message.Name, name, "消息", reservedNames, result);
            if (message.Options != null && message.Options.HasExtension(MsgIdOption))
            {
                uint id = message.Options.GetExtension(MsgIdOption);
                if (id == 0) result.Errors.Add($"{file.Name}：{name} 的编号是 0，编号从 1 开始");
                else messages.Add((fullName, id));
            }
            foreach (var nested in message.NestedType) CollectMessages(file, nested, name, messages, reservedNames, result);
        }

        static void CheckName(FileDescriptorProto file, string simpleName, string name, string what, ISet<string> reservedNames, Result result)
        {
            if (reservedNames != null && reservedNames.Contains(simpleName))
                result.Errors.Add($"{file.Name}：{what} {name} 和 UnityEngine.{simpleName} 同名（同时 using 两个命名空间时编译会报\"不明确的引用\"），换个名字");
        }

        static uint ReadVersion(string protocolFolder, Result result)
        {
            string path = BuildPaths.Resolve(Path.Combine(protocolFolder, VersionFile));
            if (!File.Exists(path))
            {
                result.Errors.Add($"缺协议版本文件 {protocolFolder}/{VersionFile}（一行，正整数；协议的任何改动都加一）");
                return 0;
            }
            if (TryReadVersion(protocolFolder, out uint version)) return version;
            result.Errors.Add($"{protocolFolder}/{VersionFile} 要是一个正整数（现在是 \"{File.ReadAllText(path).Trim()}\"）");
            return 0;
        }

        /// <summary>读协议版本文件（一行正整数）。文件不存在、不是正整数时返回 false。</summary>
        public static bool TryReadVersion(string protocolFolder, out uint version)
        {
            version = 0;
            string path = BuildPaths.Resolve(Path.Combine(protocolFolder, VersionFile));
            return File.Exists(path) && uint.TryParse(File.ReadAllText(path).Trim(), out version) && version > 0;
        }

        static string FilesClassSource(uint version, List<string> reflectionClasses)
        {
            var sb = new StringBuilder();
            sb.Append("// <auto-generated>\n");
            sb.Append("//     由 JunoFramework/服务器/转换协议 生成（ProtocolPipeline），不要手改。\n");
            sb.Append("// </auto-generated>\n");
            sb.Append("namespace JunoFramework.Protocol\n{\n");
            sb.Append("    public static partial class ProtocolFiles\n    {\n");
            sb.Append("        /// <summary>协议版本（Protocol/VERSION）：握手时客户端报给服务器，服务器只接受和自己相同的版本（客户端旧要装新版本，新则服务器维护中）。</summary>\n");
            sb.Append($"        public const uint Version = {version};\n\n");
            sb.Append("        /// <summary>所有协议文件。</summary>\n");
            sb.Append("        public static readonly global::Google.Protobuf.Reflection.FileDescriptor[] All =\n        {\n");
            foreach (string cls in reflectionClasses) sb.Append($"            {cls},\n");
            sb.Append("        };\n    }\n}\n");
            return sb.ToString();
        }

        /// <summary>UnityEngine 命名空间里公开的类型名（顶层的消息、枚举名不能和它们重名）。</summary>
        public static ISet<string> UnityTypeNames()
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                string assemblyName = assembly.GetName().Name;
                if (!assemblyName.StartsWith("UnityEngine", StringComparison.Ordinal)) continue;
                Type[] types;
                try
                {
                    types = assembly.GetExportedTypes();
                }
                catch (Exception)
                {
                    continue;
                }
                foreach (var type in types)
                    if (type.Namespace == "UnityEngine" && !type.IsNested) names.Add(type.Name.Split('`')[0]);
            }
            return names;
        }

        static string Quote(string s) => "\"" + s.Replace('\\', '/') + "\"";

        internal static void LogErrors(string what, Result result)
        {
            Debug.LogError($"[Protocol] {what}：协议有 {result.Errors.Count} 个问题（见 docs/modules/network-and-login.md）：\n- " +
                           string.Join("\n- ", result.Errors.Take(80)) + (result.Errors.Count > 80 ? $"\n…（一共 {result.Errors.Count} 个）" : ""));
        }

        /// <summary>Protocol/ 下的文件和 protoc 本体：路径 → MD5（进 Play 时提醒"协议改了没转换"用）。</summary>
        public static SortedDictionary<string, string> SourceHashes()
        {
            var files = new List<string>();
            string folder = BuildPaths.Resolve(ProtocolFolder);
            string protoc = BuildPaths.Resolve(ProtocPath);
            if (Directory.Exists(folder)) files.AddRange(Directory.GetFiles(folder, "*", SearchOption.AllDirectories));
            if (File.Exists(protoc)) files.Add(protoc);
            return HashFiles(files);
        }

        /// <summary>只有 Protocol/ 下的 .proto：路径 → MD5。发版信息记它、构建时和发版时的比（ProtocolRules）；不算 VERSION 和 14 MB 的 protoc 本体。</summary>
        public static SortedDictionary<string, string> ProtoFileHashes()
        {
            string folder = BuildPaths.Resolve(ProtocolFolder);
            return HashFiles(Directory.Exists(folder) ? Directory.GetFiles(folder, "*.proto", SearchOption.AllDirectories) : new string[0]);
        }

        static SortedDictionary<string, string> HashFiles(IEnumerable<string> files)
        {
            var result = new SortedDictionary<string, string>(StringComparer.Ordinal);
            using var md5 = System.Security.Cryptography.MD5.Create();
            foreach (string file in files)
            {
                string path = BuildPaths.Relative(file);
                try
                {
                    using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    result[path] = BitConverter.ToString(md5.ComputeHash(stream)).Replace("-", "");
                }
                catch (IOException)
                {
                    result[path] = "unreadable";
                }
            }
            return result;
        }
    }
}
