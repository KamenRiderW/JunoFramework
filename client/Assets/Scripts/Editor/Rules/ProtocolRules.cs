using System.Collections.Generic;
using System.IO;
using JunoFramework.Game;
using UnityEditor;
using UnityEngine;

namespace JunoFramework.EditorTools
{
    /// <summary>
    /// 协议规矩：构建前在临时目录重新转一遍协议、查协议规矩，并确认工程里的生成代码是最新的。
    /// docs/modules/network-and-login.md。出包前（AddressablesBuild 的构建前检查）和菜单 JunoFramework/检查/协议规矩：
    /// 在临时目录重新转一遍（ProtocolPipeline），protoc 和协议规矩都要过，转出来的代码要和工程里的一模一样（改了没转换、生成的代码被手改、多出来的文件都算问题）。
    /// 不在构建时自动转换：协议改了会改代码，要重新编译才能接着构建。进 Play 时也查一次（只比源文件的 hash，只提醒）。
    /// 协议随包、任何改动都要发新版本（docs/decisions/protocol-tables-and-server.md）：发版信息（ReleaseInfo）记协议版本和每个 .proto 的 hash，
    /// 热更构建时和发版时不一样就中止（AddressablesBuild），完整构建、出包、正式包内容检查时查"协议变了而 Protocol/VERSION 没加"（VersionBumpProblem）。
    /// 服务器那边的代码是不是最新的这里管不到：服务器启动时握手比协议版本，服务器编译时查 shared/ 和同步记录一致。
    /// </summary>
    public static class ProtocolRules
    {
        internal static void CheckMenu()
        {
            if (Check(out string problem, out string report)) Debug.Log("[Protocol] " + report);
            else Debug.LogError("[Protocol] " + problem);
        }

        public static bool Check(out string problem, out string report)
        {
            var result = ProtocolPipeline.RunForProject();
            var problems = Compare(result, ProtocolPipeline.CodeFolder);
            report = $"协议规矩检查通过（{result.Files.Count} 个协议文件，{result.Messages.Count} 条带编号的消息，协议版本 {result.Version}，protoc {result.Seconds:F1} 秒）";
            if (problems.Count == 0)
            {
                problem = null;
                ProtocolConverter.WriteSourcesRecord();
                return true;
            }
            problem = RuleHelpers.ProblemList("协议规矩", "docs/modules/network-and-login.md", problems);
            return false;
        }

        /// <summary>转换结果和工程里的比（正反例也用它，传自己的目录）。返回问题清单。</summary>
        public static List<string> Compare(ProtocolPipeline.Result result, string codeFolder)
        {
            var problems = new List<string>();
            if (!result.Ok)
            {
                problems.AddRange(result.Errors);
                return problems;
            }
            TableRules.CompareFolder(codeFolder, "*.cs", result.Code, "生成的协议代码", $"点菜单 {JunoFrameworkTools.MenuConvertProtocol}", problems, "协议", "协议文件删了");
            return problems;
        }

        // ---- 发版信息里的协议（协议随包、不走热更，docs/decisions/protocol-tables-and-server.md）----

        /// <summary>Protocol/ 下每个 .proto 的 hash（路径 → MD5；不含 VERSION 和 protoc）：发版信息（ReleaseInfo）记它，热更构建、完整构建时和发版时的比。</summary>
        public static Dictionary<string, string> SourceFileHashes() => new Dictionary<string, string>(ProtocolPipeline.ProtoFileHashes());

        /// <summary>工程里的协议版本（Protocol/VERSION）。读不了返回 0（构建前检查的协议规矩已经保证它是正整数）。</summary>
        public static uint CurrentVersion() => ProtocolPipeline.TryReadVersion(ProtocolPipeline.ProtocolFolder, out uint version) ? version : 0;

        /// <summary>和发版时相比变了、新加、删掉的协议文件。</summary>
        public static List<string> Changes(Dictionary<string, string> atRelease, Dictionary<string, string> now) =>
            ReleaseInfo.Diff(atRelease, now, "（发版后新加的）", "（发版后删掉的）", (_, _) => "（变了）");

        /// <summary>
        /// "协议变了而 Protocol/VERSION 没加"的检查（完整构建、出包、正式包内容检查；热更构建比的是同一个版本的存档、协议变了直接中止，不用它）。
        /// 基准是同平台、同 profile、同分发方式下版本号最高的、比这次低的另一个存档（ContentState/…）。有问题返回原因（中止），否则 null；
        /// note 是给日志的一行：和哪个版本比了、结果如何，或者为什么没比（没有这样的存档、存档没记协议）。
        /// </summary>
        public static string VersionBumpProblem(string target, string profile, AssetConventions.DistributionMode mode, string version, out string note) =>
            VersionBumpProblem(AddressablesBuild.ArchiveFolder(target, profile, mode), version, CurrentVersion(), SourceFileHashes(), out note);

        /// <summary>同上，基准在 archivesFolder 下按版本号命名的文件夹里找（正反例用临时目录）。</summary>
        public static string VersionBumpProblem(string archivesFolder, string version, uint protocolVersion, Dictionary<string, string> now, out string note)
        {
            string archive = FindBaselineArchive(archivesFolder, version, out string baseline);
            if (archive == null)
            {
                note = $"协议版本 {protocolVersion}；{archivesFolder}/ 下没有比 {version} 低的版本的存档，不查协议版本有没有加";
                return null;
            }
            string releaseInfo = ReleaseInfo.PathFor(archive);
            if (!File.Exists(releaseInfo))
            {
                note = $"协议版本 {protocolVersion}；上一个版本 {baseline} 的存档旁边没有发版信息（旧版完整构建），不查协议版本有没有加";
                return null;
            }
            if (!ReleaseInfo.TryReadProtocol(archive, out uint releasedVersion, out var atRelease))
            {
                note = $"协议版本 {protocolVersion}；上一个版本 {baseline} 的发版信息没有记协议（旧版完整构建），不查协议版本有没有加";
                return null;
            }
            var changes = Changes(atRelease, now);
            string versionFile = $"{ProtocolPipeline.ProtocolFolder}/{ProtocolPipeline.VersionFile}";
            string listed = changes.Count > 0 ? "。变了的：\n- " + string.Join("\n- ", changes) : "";
            if (protocolVersion < releasedVersion)
            {
                // 协议版本只能往上加：比发版时还低多半是合并、还原时改错了；服务器只接受相同的版本，这样的包连不上正式服务器。
                note = null;
                return $"{versionFile} 是 {protocolVersion}，比上一个版本 {baseline} 发版时的 {releasedVersion} 还低（{releaseInfo}）：协议版本只能往上加" +
                       (changes.Count == 0 ? "（协议文件没变，多半是合并、还原时改错了）" : "") + "（docs/decisions/protocol-tables-and-server.md）" + listed;
            }
            if (changes.Count == 0)
            {
                note = $"协议版本 {protocolVersion}；和上一个版本 {baseline} 比协议没变" + (protocolVersion != releasedVersion ? $"（VERSION 从 {releasedVersion} 加到了 {protocolVersion}）" : "");
                return null;
            }
            if (protocolVersion > releasedVersion)
            {
                note = $"协议版本 {protocolVersion}；和上一个版本 {baseline} 比协议变了（{changes.Count} 个文件），VERSION 已从 {releasedVersion} 加到 {protocolVersion}";
                return null;
            }
            note = null;
            return $"协议和上一个版本 {baseline} 不一样（{releaseInfo}），但 {versionFile} 还是 {protocolVersion}：协议的任何改动都要加协议版本、和服务器一起发新版本" +
                   $"（docs/decisions/protocol-tables-and-server.md，docs/modules/network-and-login.md）。加一后点菜单 {JunoFrameworkTools.MenuConvertProtocol} 重新转换" + listed;
        }

        /// <summary>archivesFolder 下按版本号命名、比 version 低的文件夹里版本号最高的那个存档（要有内容状态文件）；baseline 是它的版本号。没有返回 null。</summary>
        public static string FindBaselineArchive(string archivesFolder, string version, out string baseline)
        {
            baseline = null;
            if (!AppVersion.TryParse(version, out var current) || !Directory.Exists(archivesFolder)) return null;
            AppVersion best = null;
            string found = null;
            foreach (string dir in Directory.GetDirectories(archivesFolder))
            {
                string archive = Path.Combine(dir, AssetConventions.ContentStateFileName).Replace('\\', '/');
                if (!AppVersion.TryParse(Path.GetFileName(dir), out var candidate) || !(candidate < current) || !File.Exists(archive)) continue;
                if (ReferenceEquals(best, null) || candidate > best)
                {
                    best = candidate;
                    found = archive;
                }
            }
            baseline = best?.ToString();
            return found;
        }

        // ---- 进 Play 时的提醒（和表格规矩共用 RuleHelpers.InstallPlayModeReminder）----

        [InitializeOnLoadMethod]
        static void InstallPlayModeReminder() =>
            RuleHelpers.InstallPlayModeReminder("[Protocol]", "协议", "代码", JunoFrameworkTools.MenuConvertProtocol,
                ProtocolConverter.ReadSourcesRecord, ProtocolPipeline.SourceHashes, () => Check(out string problem, out _) ? null : problem);
    }
}
