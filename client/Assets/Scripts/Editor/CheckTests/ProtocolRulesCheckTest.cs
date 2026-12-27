using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using UnityEngine;

namespace JunoFramework.EditorTools
{
    /// <summary>
    /// 正反例：每例写一小套协议文件、真跑一遍 protoc，看协议规矩和转换协议认不认得出对错。
    /// 查的是 ProtocolPipeline、ProtocolRules；菜单 JunoFramework/自检工具/正反例：协议规矩，
    /// 结果看 [ProtocolRulesCheckTest] 日志（最后一行是 PASS / FAIL 数）。每例在 Library/JunoFramework/ProtocolRulesCheck/src 下写一小套 .proto
    /// （options.proto 用工程里的），跑一遍真的 protoc；发版信息里的协议和"协议变了而 VERSION 没加"的检查在 Library/JunoFramework/ProtocolRulesCheck/archives
    /// 下用临时的存档目录测；最后一例检查整个项目。
    /// </summary>
    public static class ProtocolRulesCheckTest
    {
        const string Tag = "[ProtocolRulesCheckTest]";
        const string Root = "Library/JunoFramework/ProtocolRulesCheck";
        const string Source = Root + "/src";
        const string Work = Root + "/work";
        const string ProjectCode = Root + "/project";

        static readonly ISet<string> Reserved = new HashSet<string>(StringComparer.Ordinal) { "Ping", "Color" };

        static int _pass, _fail;

        const string GoodModule = @"syntax = ""proto3"";
package junoframework.demo;
option csharp_namespace = ""JunoFramework.Protocol.Demo"";
option (junoframework.msg_id_base) = 1000;
import ""options.proto"";

message DemoRequest {
  option (junoframework.msg_id) = 1001;
  int32 value = 1;
  message Inner {
    option (junoframework.msg_id) = 1003;
    int32 x = 1;
  }
}

message DemoReply {
  option (junoframework.msg_id) = 1002;
  int32 value = 1;
}

// 只当字段用、不单独传的消息不用编号
message DemoPart {
  int32 x = 1;
}

enum DemoResult {
  DEMO_RESULT_OK = 0;
}
";

        public static void Run()
        {
            _pass = _fail = 0;
            try
            {
                Good();
                VersionFile();
                FileRules();
                Segments();
                Ids();
                Names();
                ProtocErrors();
                Compare();
                Release();
                ConverterTransaction();
            }
            catch (Exception e)
            {
                Check(false, "意外的异常：" + e);
            }

            bool projectOk = ProtocolRules.Check(out string problem, out string report);
            Check(projectOk, projectOk ? "整个项目：" + report : "整个项目：" + problem);

            string summary = $"{Tag} {(_fail == 0 ? "ALL OK" : "HAS FAILURES")}: {_pass} PASS, {_fail} FAIL";
            if (_fail == 0) Debug.Log(summary);
            else Debug.LogError(summary);
        }

        // ---- 各组 ----

        static void Good()
        {
            var result = RunWith(new Dictionary<string, string> { ["demo.proto"] = GoodModule });
            Check(result.Ok, "正例：一套写对的协议没有问题" + Errors(result));
            Check(result.Version == 3, $"正例：协议版本读自 VERSION（{result.Version}）");
            Check(result.Messages.Select(m => m.Id).SequenceEqual(new uint[] { 1001, 1002, 1003 }),
                $"正例：带编号的消息（含嵌套的）按编号排，没编号的不算（{string.Join(", ", result.Messages.Select(m => $"{m.FullName}={m.Id}"))}）");
            Check(result.Code.ContainsKey("Demo.cs") && result.Code.ContainsKey("Options.cs") && result.Code.ContainsKey(ProtocolPipeline.FilesClassFileName),
                $"正例：生成的代码有每个文件的 C# 和 {ProtocolPipeline.FilesClassFileName}（{string.Join(", ", result.Code.Keys)}）");
            string files = result.Code.TryGetValue(ProtocolPipeline.FilesClassFileName, out var bytes) ? Encoding.UTF8.GetString(bytes) : "";
            Check(files.Contains("public const uint Version = 3;") && files.Contains("global::JunoFramework.Protocol.Demo.DemoReflection.Descriptor")
                                                                  && files.Contains("global::JunoFramework.Protocol.OptionsReflection.Descriptor"),
                "正例：ProtocolFiles.Generated.cs 里有版本和每个文件的描述信息");
            Check(result.Code.Values.All(b => !Encoding.UTF8.GetString(b).Contains("\r")), "正例：生成的代码统一是 LF");

            var again = RunWith(new Dictionary<string, string> { ["demo.proto"] = GoodModule });
            Check(again.Ok && again.Code.Keys.SequenceEqual(result.Code.Keys) && again.Code.All(p => p.Value.SequenceEqual(result.Code[p.Key])),
                "正例：同样的输入两次转出来的代码一模一样");
        }

        static void VersionFile()
        {
            var noVersion = RunWith(new Dictionary<string, string> { ["demo.proto"] = GoodModule }, version: null);
            Check(Has(noVersion, "缺协议版本文件"), "反例：没有 VERSION" + Errors(noVersion));
            var bad = RunWith(new Dictionary<string, string> { ["demo.proto"] = GoodModule }, version: "1.2");
            Check(Has(bad, "要是一个正整数"), "反例：VERSION 不是正整数" + Errors(bad));
            var zero = RunWith(new Dictionary<string, string> { ["demo.proto"] = GoodModule }, version: "0");
            Check(Has(zero, "要是一个正整数"), "反例：VERSION 是 0" + Errors(zero));
        }

        static void FileRules()
        {
            var proto2 = RunWith(new Dictionary<string, string> { ["demo.proto"] = GoodModule.Replace("syntax = \"proto3\";", "syntax = \"proto2\";").Replace("int32 ", "optional int32 ") });
            Check(Has(proto2, "要用 proto3"), "反例：proto2" + Errors(proto2));
            var package = RunWith(new Dictionary<string, string> { ["demo.proto"] = GoodModule.Replace("package junoframework.demo;", "package game.demo;") });
            Check(Has(package, "package 要是 junoframework"), "反例：package 不以 junoframework 开头" + Errors(package));
            var noNamespace = RunWith(new Dictionary<string, string> { ["demo.proto"] = GoodModule.Replace("option csharp_namespace = \"JunoFramework.Protocol.Demo\";\n", "") });
            Check(Has(noNamespace, "csharp_namespace"), "反例：没写 csharp_namespace" + Errors(noNamespace));
            var wrongNamespace = RunWith(new Dictionary<string, string> { ["demo.proto"] = GoodModule.Replace("JunoFramework.Protocol.Demo", "Game.Demo") });
            Check(Has(wrongNamespace, "csharp_namespace"), "反例：C# 命名空间不以 JunoFramework.Protocol 开头" + Errors(wrongNamespace));
            var subfolder = RunWith(new Dictionary<string, string> { ["demo.proto"] = GoodModule, ["sub/other.proto"] = "syntax = \"proto3\";" });
            Check(Has(subfolder, "不要放子目录"), "反例：.proto 放在子目录里" + Errors(subfolder));
        }

        static void Segments()
        {
            var noBase = RunWith(new Dictionary<string, string> { ["demo.proto"] = GoodModule.Replace("option (junoframework.msg_id_base) = 1000;\n", "") });
            Check(Has(noBase, "要写这个文件的编号段"), "反例：有带编号的消息却没写编号段" + Errors(noBase));
            var notMultiple = RunWith(new Dictionary<string, string> { ["demo.proto"] = GoodModule.Replace("msg_id_base) = 1000", "msg_id_base) = 1500") });
            Check(Has(notMultiple, "要是 1000 的整数倍"), "反例：编号段不是 1000 的整数倍" + Errors(notMultiple));
            string other = GoodModule.Replace("package junoframework.demo;", "package junoframework.other;").Replace("JunoFramework.Protocol.Demo", "JunoFramework.Protocol.Other")
                .Replace("Demo", "Other").Replace("DEMO", "OTHER");
            var sameBase = RunWith(new Dictionary<string, string> { ["demo.proto"] = GoodModule, ["other.proto"] = other });
            Check(Has(sameBase, "编号段 1000 和 demo.proto 重复了"), "反例：两个文件用同一个编号段" + Errors(sameBase));
            var outOfRange = RunWith(new Dictionary<string, string> { ["demo.proto"] = GoodModule.Replace("msg_id) = 1002", "msg_id) = 2002") });
            Check(Has(outOfRange, "不在这个文件的编号段 1000–1999 里"), "反例：编号不在自己的段里" + Errors(outOfRange));
            string zeroSegment = GoodModule.Replace("msg_id_base) = 1000", "msg_id_base) = 0").Replace("= 1001", "= 1").Replace("= 1002", "= 2").Replace("= 1003", "= 3");
            var zeroOk = RunWith(new Dictionary<string, string> { ["demo.proto"] = zeroSegment });
            Check(zeroOk.Ok, "正例：0 段从 1 开始（1、2、3 都行）" + Errors(zeroOk));
            var noIdsNoBase = RunWith(new Dictionary<string, string>
            {
                ["demo.proto"] = GoodModule,
                ["types.proto"] = "syntax = \"proto3\";\npackage junoframework.types;\noption csharp_namespace = \"JunoFramework.Protocol.Types\";\nmessage Vec { int32 x = 1; }\n",
            });
            Check(noIdsNoBase.Ok, "正例：只有不带编号的消息的文件不用写编号段" + Errors(noIdsNoBase));
        }

        static void Ids()
        {
            var zero = RunWith(new Dictionary<string, string> { ["demo.proto"] = GoodModule.Replace("msg_id) = 1002", "msg_id) = 0") });
            Check(Has(zero, "编号是 0"), "反例：编号是 0" + Errors(zero));
            var duplicate = RunWith(new Dictionary<string, string> { ["demo.proto"] = GoodModule.Replace("msg_id) = 1003", "msg_id) = 1001") });
            Check(Has(duplicate, "消息编号 1001 重复"), "反例：编号重复（嵌套的消息和外层的）" + Errors(duplicate));
        }

        static void Names()
        {
            var ping = RunWith(new Dictionary<string, string> { ["demo.proto"] = GoodModule.Replace("DemoReply", "Ping") });
            Check(Has(ping, "和 UnityEngine.Ping 同名"), "反例：消息和 UnityEngine 的类同名" + Errors(ping));
            var color = RunWith(new Dictionary<string, string> { ["demo.proto"] = GoodModule.Replace("enum DemoResult", "enum Color").Replace("DEMO_RESULT_OK", "COLOR_OK") });
            Check(Has(color, "和 UnityEngine.Color 同名"), "反例：枚举和 UnityEngine 的类同名" + Errors(color));
            var nested = RunWith(new Dictionary<string, string>
            {
                ["demo.proto"] = GoodModule.Replace("  message Inner {", "  enum Color { COLOR_NONE = 0; }\n  message Transform { int32 t = 1; }\n  message Inner {"),
            });
            Check(nested.Ok, "正例：嵌套的消息、枚举和 UnityEngine 的类同名不算（生成在外层的 Types 里，不会冲突）" + Errors(nested));
            var real = ProtocolPipeline.UnityTypeNames();
            Check(real.Contains("Ping") && real.Contains("Color") && real.Contains("GameObject") && !real.Contains("Heartbeat"),
                $"工程里取到的 UnityEngine 类名有 Ping、Color、GameObject，没有 Heartbeat（一共 {real.Count} 个）");
        }

        static void ProtocErrors()
        {
            var syntax = RunWith(new Dictionary<string, string> { ["demo.proto"] = GoodModule.Replace("int32 value = 1;\n  message Inner", "int32 value = 1\n  message Inner") });
            Check(Has(syntax, "protoc：demo.proto:"), "反例：语法错误由 protoc 报出，带文件和行号" + Errors(syntax));
            var unknownType = RunWith(new Dictionary<string, string> { ["demo.proto"] = GoodModule.Replace("int32 x = 1;\n}\n\nenum", "Missing x = 1;\n}\n\nenum") });
            Check(Has(unknownType, "Missing"), "反例：引用了不存在的类型" + Errors(unknownType));
            var noFiles = ProtocolPipeline.Run(Path.Combine(Root, "empty"), Work, Reserved);
            Check(Has(noFiles, "没有 .proto 文件") || Has(noFiles, "找不到协议目录"), "反例：协议目录里没有 .proto" + Errors(noFiles));
        }

        static void Compare()
        {
            var result = RunWith(new Dictionary<string, string> { ["demo.proto"] = GoodModule });
            if (!result.Ok)
            {
                Check(false, "比较：正例没转成功，跳过" + Errors(result));
                return;
            }
            if (Directory.Exists(ProjectCode)) Directory.Delete(ProjectCode, true);
            Directory.CreateDirectory(ProjectCode);
            foreach (var pair in result.Code) File.WriteAllBytes(Path.Combine(ProjectCode, pair.Key), pair.Value);
            Check(ProtocolRules.Compare(result, ProjectCode).Count == 0, "比较：工程里的和转出来的一样时没有问题");

            File.AppendAllText(Path.Combine(ProjectCode, "Demo.cs"), "// hand edit\n");
            var edited = ProtocolRules.Compare(result, ProjectCode);
            Check(edited.Any(p => p.Contains("Demo.cs") && p.Contains("不一样")), "比较：生成的代码被手改" + List(edited));

            File.WriteAllBytes(Path.Combine(ProjectCode, "Demo.cs"), result.Code["Demo.cs"]);
            File.Delete(Path.Combine(ProjectCode, ProtocolPipeline.FilesClassFileName));
            var missing = ProtocolRules.Compare(result, ProjectCode);
            Check(missing.Any(p => p.Contains("缺") && p.Contains(ProtocolPipeline.FilesClassFileName)), "比较：缺生成的文件（协议改了没转换）" + List(missing));

            File.WriteAllBytes(Path.Combine(ProjectCode, ProtocolPipeline.FilesClassFileName), result.Code[ProtocolPipeline.FilesClassFileName]);
            File.WriteAllText(Path.Combine(ProjectCode, "Old.cs"), "// removed proto\n");
            var extra = ProtocolRules.Compare(result, ProjectCode);
            Check(extra.Any(p => p.Contains("多出来的") && p.Contains("Old.cs")), "比较：多出来的生成文件（.proto 删了没转换）" + List(extra));
        }

        /// <summary>发版信息里的协议（协议随包、不走热更，DECISIONS 第 9 节）：和发版时比的变化清单、基准存档的选法、"协议变了而 VERSION 没加"的判定。</summary>
        static void Release()
        {
            var released = new Dictionary<string, string> { ["Protocol/a.proto"] = "1", ["Protocol/b.proto"] = "2" };
            Check(ProtocolRules.Changes(released, new Dictionary<string, string>(released)).Count == 0, "发版信息：协议没变时没有变化");
            var edited = new Dictionary<string, string>(released) { ["Protocol/b.proto"] = "x" };
            Check(ProtocolRules.Changes(released, edited).SequenceEqual(new[] { "Protocol/b.proto（变了）" }), "发版信息：改了的文件被报出来");
            var added = new Dictionary<string, string>(released) { ["Protocol/c.proto"] = "3" };
            var removed = new Dictionary<string, string> { ["Protocol/a.proto"] = "1" };
            Check(ProtocolRules.Changes(released, added).SequenceEqual(new[] { "Protocol/c.proto（发版后新加的）" })
                  && ProtocolRules.Changes(released, removed).SequenceEqual(new[] { "Protocol/b.proto（发版后删掉的）" }), "发版信息：新加、删掉的文件被报出来");

            // 基准存档：按版本号命名的文件夹里，比这次低的、版本号最高的那个（要有内容状态文件）。
            string archives = Root + "/archives";
            if (Directory.Exists(archives)) Directory.Delete(archives, true);
            foreach (string name in new[] { "0.1.0", "0.2.0", "1.0.0", "abc" })
            {
                Directory.CreateDirectory(Path.Combine(archives, name));
                if (name != "abc") File.WriteAllText(Path.Combine(archives, name, AssetConventions.ContentStateFileName), "");
            }
            Directory.CreateDirectory(Path.Combine(archives, "0.2.5")); // 没有内容状态文件的不算
            string baseline = ProtocolRules.FindBaselineArchive(archives, "0.3.0", out string baselineVersion);
            Check(baseline != null && baseline.Contains("/0.2.0/") && baselineVersion == "0.2.0", $"基准存档：比 0.3.0 低的版本里最高的、有内容状态文件的是 0.2.0（{baseline}）");
            Check(ProtocolRules.FindBaselineArchive(archives, "0.1.0", out _) == null, "基准存档：没有更低的版本时没有基准");
            Check(ProtocolRules.FindBaselineArchive(archives, "1.0.0", out baselineVersion) != null && baselineVersion == "0.2.0", "基准存档：和这次同版本的不算（1.0.0 的基准是 0.2.0）");

            // 判定：基准存档的发版信息里记的协议和现在比。
            string archive = Path.Combine(archives, "0.2.0", AssetConventions.ContentStateFileName);
            var now = ProtocolRules.SourceFileHashes();
            uint version = ProtocolRules.CurrentVersion();
            if (version == 0 || now.Count == 0)
            {
                Check(false, $"工程的 {ProtocolPipeline.ProtocolFolder}/{ProtocolPipeline.VersionFile} 读不了或没有 .proto（版本 {version}、{now.Count} 个文件），后面的判定不跑");
                Directory.Delete(archives, true);
                return;
            }
            Check(ProtocolRules.VersionBumpProblem(archives, "0.3.0", version, now, out string note) == null && note != null && note.Contains("没有发版信息"),
                $"版本检查：基准存档旁边没有发版信息时跳过、说明原因（{note}）");
            File.WriteAllText(ReleaseInfo.PathFor(archive), "{\"packagedBytes\":1,\"bootScene\":[],\"tablesRecorded\":true,\"tables\":[]}\n");
            Check(ProtocolRules.VersionBumpProblem(archives, "0.3.0", version, now, out note) == null && note != null && note.Contains("没有记协议"),
                $"版本检查：基准存档的发版信息没记协议时跳过、说明原因（{note}）");
            ReleaseInfo.Write(archive, 1); // 记下工程现在的协议
            Check(ProtocolRules.VersionBumpProblem(archives, "0.3.0", version, now, out note) == null && note != null && note.Contains("协议没变"),
                $"版本检查：协议没变时通过（{note}）");
            var changed = new Dictionary<string, string>(now);
            string anyProto = changed.Keys.First();
            changed[anyProto] = "changed";
            string problem = ProtocolRules.VersionBumpProblem(archives, "0.3.0", version, changed, out note);
            Check(problem != null && problem.Contains(anyProto) && problem.Contains(ProtocolPipeline.VersionFile), $"版本检查：协议变了、VERSION 没加就中止（{Head(problem)}）");
            Check(ProtocolRules.VersionBumpProblem(archives, "0.3.0", version + 1, changed, out note) == null && note != null && note.Contains("已从"),
                $"版本检查：协议变了、VERSION 加了就通过（{note}）");
            Check(ProtocolRules.VersionBumpProblem(archives, "0.3.0", version - 1, changed, out _) != null, "版本检查：协议变了、VERSION 反而低了也中止");
            string lowered = ProtocolRules.VersionBumpProblem(archives, "0.3.0", version - 1, now, out _);
            Check(lowered != null && lowered.Contains("协议文件没变"), $"版本检查：协议没变、VERSION 反而低了也中止（合并、还原时改错的）（{Head(lowered)}）");
            Check(ProtocolRules.VersionBumpProblem(archives, "0.1.0", version, changed, out note) == null && note != null && note.Contains("没有比"),
                $"版本检查：没有更低版本的存档时跳过、说明原因（{note}）");
            Directory.Delete(archives, true);
        }

        // ---- 同步生成物的事务 ----

        /// <summary>
        /// 协议生成物的同步也是事务：成功时只留下新文件；第二个输出写失败、写记录失败时，
        /// 目标目录、.meta、SourcesRecord 都原样保留；原始异常不被回滚异常覆盖。
        /// 全部在 Library/JunoFramework/ProtocolRulesCheck/converter 下做，不碰真实生成物和记录。
        /// </summary>
        static void ConverterTransaction()
        {
            var targets = ConverterTargets();
            try
            {
                SyncSucceeds(targets);
                StageWriteFails(targets);
                RefreshFails(targets);
                RecordWriteFails(targets);
            }
            finally
            {
                TableConverter.BeforeStageWriteForTest = null;
                TableConverter.BeforeEnsureEntriesForTest = null;
                TableConverter.AfterEntriesSavedForTest = null;
                TableConverter.BeforeRefreshForTest = null;
                TableConverter.BeforeRestoreForTest = null;
            }
        }

        static void SyncSucceeds(ProtocolConverter.SyncTargets targets)
        {
            SeedConverterTargets(targets);
            bool ok = ProtocolConverter.SyncResult(ConverterResult(), targets, out string report);
            Check(ok && report.Contains("转换完成"), $"同步成功：返回成功并报告完成（{Head(report)}）");
            Check(ReadText(targets.CodeFolder + "/A.cs") == "new-protocol-a" && ReadText(targets.CodeFolder + "/Sub/B.cs") == "new-protocol-b"
                  && !File.Exists(targets.CodeFolder + "/Old.cs") && !File.Exists(targets.CodeFolder + "/Old.cs.meta")
                  && !Directory.Exists(targets.CodeFolder + "/OldDir") && !File.Exists(targets.CodeFolder + "/OldDir.meta"),
                "同步成功：代码换成新的，多出来的旧代码、空目录和它们的 .meta 都删了");
            Check(ReadText(targets.SourcesRecordPath) != "OLD-RECORD" && ReadText(targets.SourcesRecordPath).Contains("\"files\"")
                  && !File.Exists(targets.SourcesRecordPath + ".tmp"),
                "同步成功：记录最后原子写，没有留下 .tmp");
            Check(EmptyOrMissing(targets.StagingFolder) && EmptyOrMissing(targets.BackupFolder), "同步成功：没有留下临时目录和备份目录");
        }

        static void StageWriteFails(ProtocolConverter.SyncTargets targets)
        {
            SeedConverterTargets(targets);
            string before = ConverterTree(targets);
            int staged = 0;
            TableConverter.BeforeStageWriteForTest = path =>
            {
                if (++staged == 2) throw new IOException("模拟第二个输出写失败");
            };
            Exception caught = Capture(() => ProtocolConverter.SyncResult(ConverterResult(), targets, out _));
            TableConverter.BeforeStageWriteForTest = null;

            Check(caught is IOException && caught.Message == "模拟第二个输出写失败",
                $"第二个输出写失败：抛出的还是原始异常（{caught?.GetType().Name}: {caught?.Message}）");
            Check(ConverterTree(targets) == before, "第二个输出写失败：目标目录、.meta、记录都原样保留");
            Check(EmptyOrMissing(targets.StagingFolder) && EmptyOrMissing(targets.BackupFolder), "第二个输出写失败：没有留下临时目录和备份目录");
        }

        static void RefreshFails(ProtocolConverter.SyncTargets targets)
        {
            SeedConverterTargets(targets);
            string before = ConverterTree(targets);
            TableConverter.BeforeRefreshForTest = () => throw new IOException("模拟刷新资源失败");
            Exception caught = Capture(() => ProtocolConverter.SyncResult(ConverterResult(), targets, out _));
            TableConverter.BeforeRefreshForTest = null;

            Check(caught is IOException && caught.Message == "模拟刷新资源失败",
                $"刷新资源失败：抛出的还是原始异常（{caught?.GetType().Name}: {caught?.Message}）");
            Check(ConverterTree(targets) == before, "刷新资源失败：目标目录、.meta、记录都原样保留");
            Check(EmptyOrMissing(targets.StagingFolder) && EmptyOrMissing(targets.BackupFolder), "刷新资源失败：没有留下临时目录和备份目录");
        }

        static void RecordWriteFails(ProtocolConverter.SyncTargets targets)
        {
            SeedConverterTargets(targets);
            string before = ConverterTree(targets);
            string recordBefore = ReadText(targets.SourcesRecordPath);
            Exception caught;
            using (new FileStream(targets.SourcesRecordPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                caught = Capture(() => ProtocolConverter.SyncResult(ConverterResult(), targets, out _));
            }

            Check(caught is IOException, $"写记录失败：抛出文件系统异常（{caught?.GetType().Name}: {caught?.Message}）");
            Check(ConverterTree(targets) == before && ReadText(targets.SourcesRecordPath) == recordBefore,
                "写记录失败：旧记录和目标文件都原样保留");
            Check(!File.Exists(targets.SourcesRecordPath + ".tmp"), "写记录失败：没有留下 .tmp");
            Check(EmptyOrMissing(targets.StagingFolder) && EmptyOrMissing(targets.BackupFolder), "写记录失败：没有留下临时目录和备份目录");
        }

        static ProtocolConverter.SyncTargets ConverterTargets()
        {
            string root = Root + "/converter";
            return new ProtocolConverter.SyncTargets
            {
                CodeFolder = root + "/project/code",
                SourcesRecordPath = root + "/project/ProtocolSources.json",
                StagingFolder = root + "/staging",
                BackupFolder = root + "/backup",
            };
        }

        static void SeedConverterTargets(ProtocolConverter.SyncTargets targets)
        {
            if (Directory.Exists(Root + "/converter")) Directory.Delete(Root + "/converter", true);
            WriteText(targets.CodeFolder + "/A.cs", "old-a");
            WriteText(targets.CodeFolder + "/A.cs.meta", "meta-a");
            WriteText(targets.CodeFolder + "/Old.cs", "old-code");
            WriteText(targets.CodeFolder + "/Old.cs.meta", "meta-old-code");
            WriteText(targets.CodeFolder + "/OldDir/Old.cs", "old-dir-code");
            WriteText(targets.CodeFolder + "/OldDir.meta", "meta-old-dir");
            WriteText(targets.SourcesRecordPath, "OLD-RECORD");
        }

        static ProtocolPipeline.Result ConverterResult()
        {
            var result = new ProtocolPipeline.Result();
            result.Code["A.cs"] = Encoding.UTF8.GetBytes("new-protocol-a");
            result.Code["Sub/B.cs"] = Encoding.UTF8.GetBytes("new-protocol-b");
            result.Files.Add("demo.proto");
            result.Version = 3;
            return result;
        }

        static string ConverterTree(ProtocolConverter.SyncTargets targets)
        {
            return FolderTree(targets.CodeFolder) + FileState(targets.SourcesRecordPath);
        }

        static string FolderTree(string folder)
        {
            var sb = new StringBuilder();
            sb.Append("ROOT ").Append(folder).Append(Directory.Exists(folder) ? " exists" : " missing").Append('\n');
            if (!Directory.Exists(folder)) return sb.ToString();
            foreach (string dir in Directory.GetDirectories(folder, "*", SearchOption.AllDirectories).OrderBy(d => d, StringComparer.Ordinal))
                sb.Append("D ").Append(dir.Substring(folder.Length).Replace('\\', '/')).Append('\n');
            foreach (string file in Directory.GetFiles(folder, "*", SearchOption.AllDirectories).OrderBy(f => f, StringComparer.Ordinal))
                sb.Append("F ").Append(file.Substring(folder.Length).Replace('\\', '/')).Append('=')
                    .Append(Convert.ToBase64String(File.ReadAllBytes(file))).Append('\n');
            return sb.ToString();
        }

        static string FileState(string path) => path + "=" + (File.Exists(path) ? Convert.ToBase64String(File.ReadAllBytes(path)) : "<missing>") + "\n";

        static string ReadText(string path) => File.Exists(path) ? File.ReadAllText(path) : null;

        static void WriteText(string path, string text)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            File.WriteAllText(path, text);
        }

        static bool EmptyOrMissing(string folder) => !Directory.Exists(folder) || !Directory.EnumerateFileSystemEntries(folder).Any();

        static Exception Capture(Action action)
        {
            try
            {
                action();
                return null;
            }
            catch (Exception e)
            {
                return e;
            }
        }

        // ---- 工具 ----

        /// <summary>在 Source 下写一套协议（options.proto 用工程里的）再转换。version 为 null 时不写 VERSION。</summary>
        static ProtocolPipeline.Result RunWith(Dictionary<string, string> files, string version = "3")
        {
            if (Directory.Exists(Source)) Directory.Delete(Source, true);
            Directory.CreateDirectory(Source);
            File.Copy(Path.Combine(ProtocolPipeline.ProtocolFolder, "options.proto"), Path.Combine(Source, "options.proto"));
            if (version != null) File.WriteAllText(Path.Combine(Source, ProtocolPipeline.VersionFile), version + "\n");
            foreach (var pair in files)
            {
                string path = Path.Combine(Source, pair.Key);
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                File.WriteAllText(path, pair.Value.Replace("\r\n", "\n"));
            }
            return ProtocolPipeline.Run(Source, Work, Reserved);
        }

        static bool Has(ProtocolPipeline.Result result, string text) => result.Errors.Any(e => e.Contains(text));

        static string Errors(ProtocolPipeline.Result result) => result.Ok ? "" : List(result.Errors);

        static string List(List<string> lines) => lines.Count == 0 ? "（没有问题）" : "：\n    " + string.Join("\n    ", lines.Take(6));

        static string Head(string text) => text.Split('\n')[0];

        static void Check(bool ok, string what)
        {
            if (ok)
            {
                _pass++;
                Debug.Log($"{Tag} PASS {what}");
            }
            else
            {
                _fail++;
                Debug.LogError($"{Tag} FAIL {what}");
            }
        }
    }
}
