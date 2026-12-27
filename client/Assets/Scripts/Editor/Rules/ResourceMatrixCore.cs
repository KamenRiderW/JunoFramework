using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace JunoFramework.EditorTools
{
    /// <summary>资源完备矩阵的主状态（每个主条目恰好一个；7 类，按固定优先级分类）。</summary>
    public enum MatrixPrimaryState
    {
        Excluded,
        Orphan,
        Ungrouped,
        PresentUnreferenced,
        Ok,
        KnownMissing,
        UnknownMissing,
    }

    /// <summary>资源完备矩阵的正交发现（可与主状态并存；5 类）。</summary>
    public enum MatrixFindingKind
    {
        DefaultMaterial,
        ImportError,
        ExpectedDrift,
        BudgetWarning,
        DuplicateCandidate,
    }

    /// <summary>主条目所属的数据域：Addressables、内容根、未解析 GUID。</summary>
    public enum MatrixDomain
    {
        Addressables,
        ContentRoot,
        UnresolvedReference,
    }

    /// <summary>主条目的种类：Addressables 条目、空分组占位、内容根文件、未解析 GUID。</summary>
    public enum MatrixItemKind
    {
        AddressableEntry,
        EmptyGroup,
        ContentFile,
        UnresolvedGuid,
    }

    /// <summary>一个 Addressables 分组的输入事实。</summary>
    public sealed class MatrixGroupInput
    {
        public string Name;
        public int EntryCount;
        public bool IsBuiltIn;
        public bool IsTest;
        public bool HasBundledSchema;
        public bool HasContentUpdateSchema;
    }

    /// <summary>一个 Addressables 条目的输入事实；Resolves 为 false 表示 GUID/path 解析不到（孤儿）。</summary>
    public sealed class MatrixEntryInput
    {
        public string Group;
        public string Guid;
        public string Address;
        public string AssetPath;
        public bool Resolves;
        public bool IsPseudo;
        public List<string> Labels = new List<string>();
    }

    /// <summary>内容根里的一个非 meta 文件，以及它是否登记、是否可达、被谁直接引用。</summary>
    public sealed class MatrixContentFileInput
    {
        public string Root;
        public string Path;
        public string RelativePath;
        public bool InImportList;
        public bool ImportExcluded;
        public string GeneratedKind;
        public bool Reachable;
        public bool ExplicitEntry;
        public List<string> Sources = new List<string>();
    }

    /// <summary>一个内容根：是否存在、根内文件、导入清单/生成清单的缺失登记路径和读取问题。</summary>
    public sealed class MatrixContentRootInput
    {
        public string Root;
        public bool Present;
        public List<MatrixContentFileInput> Files = new List<MatrixContentFileInput>();
        public List<string> MissingRegistered = new List<string>();
        public List<string> Problems = new List<string>();
    }

    /// <summary>一个在内容根里被引用、但 AssetDatabase 解析不到的 GUID。</summary>
    public sealed class MatrixUnresolvedInput
    {
        public string Guid;
        public bool ScriptContext;
        public bool AssetContext;
        public List<string> ReferencedBy = new List<string>();
    }

    /// <summary>known-missing.json 的一条登记。</summary>
    public sealed class MatrixRegistryEntry
    {
        public string Guid;
        public string Kind;
        public string Bucket;
        public string Owner;
        public string Trigger;
        public string Reason;
        public string LedgerFile;
        public int LedgerRow;
        public bool ScriptContext;
        public bool AssetContext;
    }

    /// <summary>known-missing.json 的输入：是否提供、条目、读取/校验问题。</summary>
    public sealed class MatrixRegistryInput
    {
        public bool Present;
        public List<MatrixRegistryEntry> Entries = new List<MatrixRegistryEntry>();
        public List<string> Problems = new List<string>();
    }

    /// <summary>addressables-expected.json 的一组期望。</summary>
    public sealed class MatrixExpectedGroup
    {
        public string Name;
        public int Entries;
    }

    /// <summary>expected 四维漂移的一条通道：expected/AssetKeys/AssetLabels/JunoFrameworkResourcePaths 及对应的 EXPD-* 前缀。</summary>
    public sealed class MatrixExpectedChannel
    {
        public string Name;
        public string Code;
        public string Status;
    }

    /// <summary>addressables-expected.json 的输入：期望组/条目、live 各组条目数、读取问题和四维通道。</summary>
    public sealed class MatrixExpectedInput
    {
        public bool Present;
        public int GroupCount;
        public int TotalEntries;
        public List<MatrixExpectedGroup> Groups = new List<MatrixExpectedGroup>();
        public Dictionary<string, int> LiveEntries = new Dictionary<string, int>(StringComparer.Ordinal);
        public List<string> Problems = new List<string>();
        public List<MatrixExpectedChannel> Channels = new List<MatrixExpectedChannel>();
    }

    /// <summary>扫描器已经算好的正交发现（默认材质/导入错误/预算/重复候选）；期望漂移由核心自己算。</summary>
    public sealed class MatrixFindingInput
    {
        public MatrixFindingKind Kind;
        public bool Red;
        public string Status;
        public string Summary;
        public List<string> Items = new List<string>();
    }

    /// <summary>一个只读校验器在本次矩阵里的结果（pass/fail/not-run/error）。</summary>
    public sealed class MatrixValidatorIssue
    {
        public string Name;
        public string Status;
        public string Detail;
    }

    /// <summary>扫描器声明的覆盖分母；null 表示本次不校验这一项。</summary>
    public sealed class MatrixCoverageInput
    {
        public int? Groups;
        public int? RawEntries;
        public int? AssetEntries;
        public int? PseudoEntries;
        public int? EmptyGroups;
        public int? TestEntries;
        public int? ContentFiles;
        public int? ContentInclude;
        public int? ContentGenerated;
        public int? UnresolvedGuids;
        public int? ExpectedGroups;
        public int? ExpectedEntries;
    }

    /// <summary>矩阵扫描的阶段统计（只进报告，不参与判定）。</summary>
    public sealed class MatrixScanMeta
    {
        public int TextFiles;
        public int ReferencedGuids;
        public int DependencyRoots;
        public int NonExplicitReachableContent;
        public int SceneCount;
        public int LabelCount;
    }

    /// <summary>纯核心输入：不引用 Unity 类型，测试可直接用合成数据构造。</summary>
    public sealed class MatrixInput
    {
        public List<MatrixGroupInput> Groups = new List<MatrixGroupInput>();
        public List<MatrixEntryInput> Entries = new List<MatrixEntryInput>();
        public List<MatrixContentRootInput> ContentRoots = new List<MatrixContentRootInput>();
        public List<MatrixUnresolvedInput> Unresolved = new List<MatrixUnresolvedInput>();
        public MatrixRegistryInput Registry = new MatrixRegistryInput();
        public MatrixExpectedInput Expected = new MatrixExpectedInput();
        public List<MatrixFindingInput> Findings = new List<MatrixFindingInput>();
        public List<MatrixValidatorIssue> Validators = new List<MatrixValidatorIssue>();
        public List<string> Problems = new List<string>();
        public MatrixCoverageInput Coverage = new MatrixCoverageInput();
        public MatrixScanMeta Meta = new MatrixScanMeta();
        public List<string> Labels = new List<string>();
    }

    /// <summary>矩阵里的一个主条目；Red 只由主状态决定（发现另算）。</summary>
    public sealed class MatrixItem
    {
        public MatrixDomain Domain;
        public MatrixItemKind Kind;
        public MatrixPrimaryState State;
        public string Key;
        public string Group;
        public string Guid;
        public string Path;
        public string RelativePath;
        public string Root;
        public string Address;
        public string Reason;
        public string Bucket;
        public string Owner;
        public string Trigger;
        public List<string> Labels = new List<string>();
        public List<string> ReferencedBy = new List<string>();
        public List<string> Sources = new List<string>();

        public bool Red =>
            State == MatrixPrimaryState.Orphan ||
            State == MatrixPrimaryState.Ungrouped ||
            State == MatrixPrimaryState.UnknownMissing;
    }

    /// <summary>矩阵的一条正交发现；Red 表示它让检查失败，Status 是 pass/report/not-run/fail。</summary>
    public sealed class MatrixFinding
    {
        public MatrixFindingKind Kind;
        public bool Red;
        public string Status;
        public string Summary;
        public List<string> Items = new List<string>();
        public List<string> Channels = new List<string>();
    }

    /// <summary>覆盖分母的一项：声明值、实际值、是否一致。</summary>
    public sealed class MatrixCoverageCheck
    {
        public string Name;
        public int? Declared;
        public int Observed;
        public bool Ok;
    }

    /// <summary>一个内容根的汇总：文件/登记/生成计数、7 主状态分布、excluded 细分和资产类别。</summary>
    public sealed class MatrixContentRootSummary
    {
        public string Root;
        public bool Present;
        public int Files;
        public int Include;
        public int Generated;
        public int Excluded;
        public int Ungrouped;
        public int PresentUnreferenced;
        public int Ok;
        public Dictionary<string, int> States = new Dictionary<string, int>(StringComparer.Ordinal);
        public Dictionary<string, int> ExcludedReasons = new Dictionary<string, int>(StringComparer.Ordinal);
        public Dictionary<string, int> Categories = new Dictionary<string, int>(StringComparer.Ordinal);
    }

    /// <summary>一个 Addressables 分组的汇总：条目数、7 主状态分布和资产类别（不是只有条目计数）。</summary>
    public sealed class MatrixGroupSummary
    {
        public string Name;
        public int EntryCount;
        public bool IsBuiltIn;
        public bool IsTest;
        public bool HasBundledSchema;
        public bool HasContentUpdateSchema;
        public Dictionary<string, int> States = new Dictionary<string, int>(StringComparer.Ordinal);
        public Dictionary<string, int> Categories = new Dictionary<string, int>(StringComparer.Ordinal);
    }

    /// <summary>一个资产类别的汇总：总数、7 主状态分布，以及按内容根/分组拆分的计数。</summary>
    public sealed class MatrixCategorySummary
    {
        public string Category;
        public int Total;
        public Dictionary<string, int> States = new Dictionary<string, int>(StringComparer.Ordinal);
        public Dictionary<string, int> Roots = new Dictionary<string, int>(StringComparer.Ordinal);
        public Dictionary<string, int> Groups = new Dictionary<string, int>(StringComparer.Ordinal);
    }

    /// <summary>known-missing 注册表的汇总（bucket/kind/ledger/known-gap/覆盖数）。</summary>
    public sealed class MatrixRegistrySummary
    {
        public int Entries;
        public Dictionary<string, int> Buckets = new Dictionary<string, int>(StringComparer.Ordinal);
        public Dictionary<string, int> Kinds = new Dictionary<string, int>(StringComparer.Ordinal);
        public Dictionary<string, int> Ledger = new Dictionary<string, int>(StringComparer.Ordinal);
        public int ExcludedReference;
        public int KnownGapAsset;
        public int KnownGapScript;
        public int UnresolvedCovered;
    }

    /// <summary>Addressables 的汇总（组/原始条目/资产条目/伪条目/空组/Test 条目/label/schema）。</summary>
    public sealed class MatrixAddressablesSummary
    {
        public int Groups;
        public int RawEntries;
        public int AssetEntries;
        public int PseudoEntries;
        public int EmptyGroups;
        public int TestEntries;
        public int Labels;
        public int GroupsWithBundledSchema;
        public int GroupsWithContentUpdateSchema;
    }

    /// <summary>expected 的汇总（期望组/条目、live 组/条目、是否一致）。</summary>
    public sealed class MatrixExpectedSummary
    {
        public bool Present;
        public int Groups;
        public int Entries;
        public int LiveGroups;
        public int LiveEntries;
        public bool Matched;
    }

    /// <summary>未解析 GUID 的汇总（总数、known/excluded/unknown、上下文拆分）。</summary>
    public sealed class MatrixUnresolvedSummary
    {
        public int Total;
        public int KnownMissing;
        public int Excluded;
        public int UnknownMissing;
        public int ScriptContext;
        public int AssetContext;
        public int BothContext;
    }

    /// <summary>资源完备矩阵的确定性报告：纯数据 + Markdown/JSON 文本，无时间戳。</summary>
    public sealed class MatrixReport
    {
        public List<MatrixItem> Items = new List<MatrixItem>();
        public List<MatrixFinding> Findings = new List<MatrixFinding>();
        public List<MatrixValidatorIssue> Validators = new List<MatrixValidatorIssue>();
        public List<string> Problems = new List<string>();
        public List<MatrixCoverageCheck> Coverage = new List<MatrixCoverageCheck>();
        public List<MatrixContentRootSummary> ContentRoots = new List<MatrixContentRootSummary>();
        public List<MatrixGroupSummary> GroupSummaries = new List<MatrixGroupSummary>();
        public List<MatrixCategorySummary> Categories = new List<MatrixCategorySummary>();
        public MatrixRegistrySummary Registry = new MatrixRegistrySummary();
        public MatrixAddressablesSummary Addressables = new MatrixAddressablesSummary();
        public MatrixExpectedSummary Expected = new MatrixExpectedSummary();
        public MatrixUnresolvedSummary Unresolved = new MatrixUnresolvedSummary();
        public MatrixScanMeta Meta = new MatrixScanMeta();
        public List<string> Labels = new List<string>();
        public List<MatrixGroupInput> Groups = new List<MatrixGroupInput>();
        public List<MatrixRegistryEntry> RegistryEntries = new List<MatrixRegistryEntry>();
        public bool Pass;

        public int Count(MatrixPrimaryState state) => Items.Count(item => item.State == state);
        public int Count(MatrixFindingKind kind) => Findings.Where(f => f.Kind == kind).Sum(f => f.Items.Count);
        public int RedItemCount => Items.Count(item => item.Red);
        public int RedFindingCount => Findings.Count(f => f.Red);
        public bool HasRed => RedItemCount > 0 || RedFindingCount > 0;

        /// <summary>主状态的固定顺序，用于 Markdown/JSON 的稳定输出。</summary>
        public static readonly MatrixPrimaryState[] StateOrder =
        {
            MatrixPrimaryState.Excluded,
            MatrixPrimaryState.Orphan,
            MatrixPrimaryState.Ungrouped,
            MatrixPrimaryState.PresentUnreferenced,
            MatrixPrimaryState.Ok,
            MatrixPrimaryState.KnownMissing,
            MatrixPrimaryState.UnknownMissing,
        };

        /// <summary>正交发现的固定顺序。</summary>
        public static readonly MatrixFindingKind[] FindingOrder =
        {
            MatrixFindingKind.DefaultMaterial,
            MatrixFindingKind.ImportError,
            MatrixFindingKind.ExpectedDrift,
            MatrixFindingKind.BudgetWarning,
            MatrixFindingKind.DuplicateCandidate,
        };

        /// <summary>资产类别的固定顺序；按扩展名可判定，判不出的归 other。</summary>
        public static readonly string[] CategoryOrder =
        {
            "scene", "prefab", "material", "shader", "texture", "audio",
            "animation", "timeline", "font", "script", "other",
        };

        /// <summary>按扩展名把资产路径归到一个类别；空路径返回 null（不属于资产类别维度）。</summary>
        public static string CategoryOf(string path)
        {
            if (string.IsNullOrEmpty(path)) return null;
            string extension = System.IO.Path.GetExtension(path).ToLowerInvariant();
            return extension switch
            {
                ".unity" => "scene",
                ".prefab" => "prefab",
                ".mat" => "material",
                ".shader" or ".compute" or ".hlsl" or ".cginc" => "shader",
                ".png" or ".jpg" or ".jpeg" or ".tga" or ".tif" or ".tiff" or ".psd" or ".exr" or
                    ".hdr" or ".bmp" or ".gif" => "texture",
                ".wav" or ".mp3" or ".ogg" or ".aif" or ".aiff" or ".flac" => "audio",
                ".anim" or ".controller" or ".overridecontroller" or ".mixer" => "animation",
                ".playable" => "timeline",
                ".ttf" or ".otf" => "font",
                ".cs" or ".js" or ".dll" or ".asmdef" or ".asmref" => "script",
                _ => "other",
            };
        }

        public string ToJson()
        {
            var root = new JObject
            {
                ["schemaVersion"] = 1,
                ["pass"] = Pass,
                ["addressables"] = new JObject
                {
                    ["groups"] = Addressables.Groups,
                    ["rawEntries"] = Addressables.RawEntries,
                    ["assetEntries"] = Addressables.AssetEntries,
                    ["pseudoEntries"] = Addressables.PseudoEntries,
                    ["emptyGroups"] = Addressables.EmptyGroups,
                    ["testEntries"] = Addressables.TestEntries,
                    ["labels"] = Addressables.Labels,
                    ["groupsWithBundledSchema"] = Addressables.GroupsWithBundledSchema,
                    ["groupsWithContentUpdateSchema"] = Addressables.GroupsWithContentUpdateSchema,
                },
                ["labels"] = new JArray(Labels.OrderBy(value => value, StringComparer.Ordinal)),
                ["groups"] = new JArray(GroupSummaries
                    .OrderBy(group => group.Name, StringComparer.Ordinal)
                    .Select(group => new JObject
                    {
                        ["name"] = group.Name,
                        ["entries"] = group.EntryCount,
                        ["builtIn"] = group.IsBuiltIn,
                        ["test"] = group.IsTest,
                        ["empty"] = group.EntryCount == 0,
                        ["bundledSchema"] = group.HasBundledSchema,
                        ["contentUpdateSchema"] = group.HasContentUpdateSchema,
                        ["states"] = OrderedCounts(group.States, StateOrder.Select(StateName)),
                        ["categories"] = OrderedCounts(group.Categories, CategoryOrder),
                    })),
                ["contentRoots"] = new JArray(ContentRoots
                    .OrderBy(summary => summary.Root, StringComparer.Ordinal)
                    .Select(summary => new JObject
                    {
                        ["root"] = summary.Root,
                        ["present"] = summary.Present,
                        ["files"] = summary.Files,
                        ["include"] = summary.Include,
                        ["generated"] = summary.Generated,
                        ["excluded"] = summary.Excluded,
                        ["ungrouped"] = summary.Ungrouped,
                        ["presentUnreferenced"] = summary.PresentUnreferenced,
                        ["ok"] = summary.Ok,
                        ["states"] = OrderedCounts(summary.States, StateOrder.Select(StateName)),
                        ["excludedReasons"] = OrderedCounts(summary.ExcludedReasons, null),
                        ["categories"] = OrderedCounts(summary.Categories, CategoryOrder),
                    })),
                ["categories"] = new JArray(Categories
                    .OrderBy(summary => Array.IndexOf(CategoryOrder, summary.Category))
                    .ThenBy(summary => summary.Category, StringComparer.Ordinal)
                    .Select(summary => new JObject
                    {
                        ["category"] = summary.Category,
                        ["total"] = summary.Total,
                        ["states"] = OrderedCounts(summary.States, StateOrder.Select(StateName)),
                        ["roots"] = OrderedCounts(summary.Roots, null),
                        ["groups"] = OrderedCounts(summary.Groups, null),
                    })),
                ["expected"] = new JObject
                {
                    ["present"] = Expected.Present,
                    ["groups"] = Expected.Groups,
                    ["entries"] = Expected.Entries,
                    ["liveGroups"] = Expected.LiveGroups,
                    ["liveEntries"] = Expected.LiveEntries,
                    ["matched"] = Expected.Matched,
                },
                ["unresolved"] = new JObject
                {
                    ["total"] = Unresolved.Total,
                    ["knownMissing"] = Unresolved.KnownMissing,
                    ["excluded"] = Unresolved.Excluded,
                    ["unknownMissing"] = Unresolved.UnknownMissing,
                    ["scriptContext"] = Unresolved.ScriptContext,
                    ["assetContext"] = Unresolved.AssetContext,
                    ["bothContext"] = Unresolved.BothContext,
                },
                ["registry"] = new JObject
                {
                    ["entries"] = Registry.Entries,
                    ["buckets"] = SortedObject(Registry.Buckets),
                    ["kinds"] = SortedObject(Registry.Kinds),
                    ["ledger"] = SortedObject(Registry.Ledger),
                    ["excludedReference"] = Registry.ExcludedReference,
                    ["knownGapAsset"] = Registry.KnownGapAsset,
                    ["knownGapScript"] = Registry.KnownGapScript,
                    ["unresolvedCovered"] = Registry.UnresolvedCovered,
                },
                ["registryEntries"] = new JArray(RegistryEntries
                    .OrderBy(entry => entry.Guid, StringComparer.Ordinal)
                    .ThenBy(entry => entry.Bucket, StringComparer.Ordinal)
                    .ThenBy(entry => entry.Kind, StringComparer.Ordinal)
                    .Select(entry => new JObject
                    {
                        ["guid"] = entry.Guid,
                        ["kind"] = entry.Kind,
                        ["bucket"] = entry.Bucket,
                        ["owner"] = entry.Owner,
                        ["trigger"] = entry.Trigger,
                        ["reason"] = entry.Reason,
                        ["ledgerFile"] = entry.LedgerFile,
                        ["ledgerRow"] = entry.LedgerRow,
                        ["scriptContext"] = entry.ScriptContext,
                        ["assetContext"] = entry.AssetContext,
                    })),
                ["meta"] = new JObject
                {
                    ["textFiles"] = Meta.TextFiles,
                    ["referencedGuids"] = Meta.ReferencedGuids,
                    ["dependencyRoots"] = Meta.DependencyRoots,
                    ["nonExplicitReachableContent"] = Meta.NonExplicitReachableContent,
                    ["sceneCount"] = Meta.SceneCount,
                    ["labelCount"] = Meta.LabelCount,
                },
                ["states"] = new JArray(StateOrder.Select(state => new JObject
                {
                    ["state"] = StateName(state),
                    ["count"] = Count(state),
                    ["red"] = state == MatrixPrimaryState.Orphan ||
                              state == MatrixPrimaryState.Ungrouped ||
                              state == MatrixPrimaryState.UnknownMissing,
                })),
                ["findings"] = new JArray(Findings
                    .OrderBy(finding => FindingOrderIndex(finding.Kind))
                    .ThenByDescending(finding => finding.Red)
                    .ThenBy(finding => finding.Summary, StringComparer.Ordinal)
                    .Select(finding => new JObject
                    {
                        ["kind"] = FindingName(finding.Kind),
                        ["red"] = finding.Red,
                        ["status"] = finding.Status,
                        ["summary"] = finding.Summary,
                        ["channels"] = new JArray(finding.Channels.OrderBy(value => value, StringComparer.Ordinal)),
                        ["items"] = new JArray(finding.Items.OrderBy(value => value, StringComparer.Ordinal)),
                    })),
                ["validators"] = new JArray(Validators
                    .OrderBy(validator => validator.Name, StringComparer.Ordinal)
                    .Select(validator => new JObject
                    {
                        ["name"] = validator.Name,
                        ["status"] = validator.Status,
                        ["detail"] = validator.Detail,
                    })),
                ["coverage"] = new JArray(Coverage.Select(check => new JObject
                {
                    ["name"] = check.Name,
                    ["declared"] = check.Declared.HasValue ? new JValue(check.Declared.Value) : JValue.CreateNull(),
                    ["observed"] = check.Observed,
                    ["ok"] = check.Ok,
                })),
                ["problems"] = new JArray(Problems.OrderBy(value => value, StringComparer.Ordinal)),
                ["items"] = new JArray(Items.Select(ItemJson)),
            };
            return NormalizeNewlines(root.ToString(Formatting.Indented));
        }

        static JObject ItemJson(MatrixItem item)
        {
            var json = new JObject
            {
                ["domain"] = DomainName(item.Domain),
                ["kind"] = ItemKindName(item.Kind),
                ["state"] = StateName(item.State),
                ["red"] = item.Red,
                ["key"] = item.Key,
            };
            AddIf(json, "group", item.Group);
            AddIf(json, "guid", item.Guid);
            AddIf(json, "path", item.Path);
            AddIf(json, "relativePath", item.RelativePath);
            AddIf(json, "root", item.Root);
            AddIf(json, "address", item.Address);
            AddIf(json, "reason", item.Reason);
            AddIf(json, "bucket", item.Bucket);
            AddIf(json, "owner", item.Owner);
            AddIf(json, "trigger", item.Trigger);
            if (item.Labels.Count > 0)
                json["labels"] = new JArray(item.Labels.OrderBy(value => value, StringComparer.Ordinal));
            if (item.ReferencedBy.Count > 0)
                json["referencedBy"] = new JArray(item.ReferencedBy.OrderBy(value => value, StringComparer.Ordinal));
            if (item.Sources.Count > 0)
                json["sources"] = new JArray(item.Sources.OrderBy(value => value, StringComparer.Ordinal));
            return json;
        }

        static void AddIf(JObject json, string name, string value)
        {
            if (!string.IsNullOrEmpty(value)) json[name] = value;
        }

        static JObject SortedObject(Dictionary<string, int> values)
        {
            var json = new JObject();
            foreach (var pair in values.OrderBy(pair => pair.Key, StringComparer.Ordinal))
                json[pair.Key] = pair.Value;
            return json;
        }

        /// <summary>按给定顺序输出计数对象；null 表示按序数排序，未在顺序表里的键排在最后。</summary>
        static JObject OrderedCounts(Dictionary<string, int> values, IEnumerable<string> order)
        {
            var json = new JObject();
            var remaining = new SortedDictionary<string, int>(StringComparer.Ordinal);
            foreach (var pair in values ?? new Dictionary<string, int>())
                remaining[pair.Key] = pair.Value;
            if (order != null)
            {
                foreach (string key in order)
                {
                    if (!remaining.TryGetValue(key, out int count)) continue;
                    json[key] = count;
                    remaining.Remove(key);
                }
            }
            foreach (var pair in remaining) json[pair.Key] = pair.Value;
            return json;
        }

        static string NormalizeNewlines(string text) => text.Replace("\r\n", "\n").Replace("\r", "\n");

        public static int FindingOrderIndex(MatrixFindingKind kind) => Array.IndexOf(FindingOrder, kind);

        public static string StateName(MatrixPrimaryState state) => state switch
        {
            MatrixPrimaryState.Excluded => "excluded",
            MatrixPrimaryState.Orphan => "orphan",
            MatrixPrimaryState.Ungrouped => "ungrouped",
            MatrixPrimaryState.PresentUnreferenced => "present-unreferenced",
            MatrixPrimaryState.Ok => "ok",
            MatrixPrimaryState.KnownMissing => "known-missing",
            MatrixPrimaryState.UnknownMissing => "unknown-missing",
            _ => state.ToString(),
        };

        public static string FindingName(MatrixFindingKind kind) => kind switch
        {
            MatrixFindingKind.DefaultMaterial => "default-material",
            MatrixFindingKind.ImportError => "import-error",
            MatrixFindingKind.ExpectedDrift => "expected-drift",
            MatrixFindingKind.BudgetWarning => "budget-warning",
            MatrixFindingKind.DuplicateCandidate => "duplicate-candidate",
            _ => kind.ToString(),
        };

        static string DomainName(MatrixDomain domain) => domain switch
        {
            MatrixDomain.Addressables => "addressables",
            MatrixDomain.ContentRoot => "content-root",
            MatrixDomain.UnresolvedReference => "unresolved-reference",
            _ => domain.ToString(),
        };

        static string ItemKindName(MatrixItemKind kind) => kind switch
        {
            MatrixItemKind.AddressableEntry => "addressable-entry",
            MatrixItemKind.EmptyGroup => "empty-group",
            MatrixItemKind.ContentFile => "content-file",
            MatrixItemKind.UnresolvedGuid => "unresolved-guid",
            _ => kind.ToString(),
        };

        public string ToMarkdown()
        {
            var text = new StringBuilder();
            text.Append("# 资源完备矩阵\n\n");
            text.Append(Pass
                ? "判定：**PASS**（没有红主状态/红发现/问题；报告状态不算失败）。\n\n"
                : $"判定：**FAIL**（红主状态 {RedItemCount}、红发现 {RedFindingCount}、问题 {Problems.Count}）。\n\n");
            text.Append("本报告由 `JunoFramework/检查/资源完备矩阵` 生成；JSON 里有逐条目明细，Markdown 列摘要和例外。\n\n");

            text.Append("## 摘要\n\n");
            text.Append("| 项 | 数量 |\n|---|---:|\n");
            text.Append($"| Addressables 分组 | {Addressables.Groups} |\n");
            text.Append($"| Addressables 原始条目 | {Addressables.RawEntries} |\n");
            text.Append($"| Addressables 资产条目 | {Addressables.AssetEntries} |\n");
            text.Append($"| Addressables 伪条目（Built In Data） | {Addressables.PseudoEntries} |\n");
            text.Append($"| 空分组 | {Addressables.EmptyGroups} |\n");
            text.Append($"| Test 组条目 | {Addressables.TestEntries} |\n");
            text.Append($"| label | {Addressables.Labels} |\n");
            foreach (var root in ContentRoots.OrderBy(summary => summary.Root, StringComparer.Ordinal))
            {
                text.Append($"| 内容根 {root.Root}（文件/登记/生成） | {(root.Present ? $"{root.Files} / {root.Include} / {root.Generated}" : "N/A")} |\n");
            }
            text.Append($"| 未解析 GUID | {Unresolved.Total} |\n");
            text.Append($"| expected（组/条） | {(Expected.Present ? $"{Expected.Groups} / {Expected.Entries}" : "N/A")} |\n");
            text.Append('\n');

            text.Append("## 主状态（7）\n\n");
            text.Append("| 状态 | 数量 | 红/报告 |\n|---|---:|---|\n");
            foreach (var state in StateOrder)
            {
                bool red = state == MatrixPrimaryState.Orphan ||
                           state == MatrixPrimaryState.Ungrouped ||
                           state == MatrixPrimaryState.UnknownMissing;
                text.Append($"| `{StateName(state)}` | {Count(state)} | {(red ? "**红**" : "报告")} |\n");
            }
            text.Append('\n');

            text.Append("## 正交发现（5）\n\n");
            text.Append("| 发现 | 状态 | 条数 | 摘要 |\n|---|---|---:|---|\n");
            foreach (var kind in FindingOrder)
            {
                var group = Findings.Where(finding => finding.Kind == kind).ToList();
                int count = group.Sum(finding => finding.Items.Count);
                string status = group.Any(finding => finding.Red) ? "**红**" :
                    group.Any(finding => finding.Status == "not-run") ? "not-run" :
                    group.Any(finding => finding.Status == "warning" || finding.Status == "report") ? "报告" : "pass";
                string summary = string.Join("；", group.Select(finding => finding.Summary).Where(value => !string.IsNullOrEmpty(value)));
                text.Append($"| `{FindingName(kind)}` | {status} | {count} | {Escape(summary)} |\n");
            }
            text.Append('\n');

            var expectedChannels = Findings
                .Where(finding => finding.Kind == MatrixFindingKind.ExpectedDrift)
                .SelectMany(finding => finding.Channels)
                .Distinct(StringComparer.Ordinal)
                .OrderBy(value => value, StringComparer.Ordinal)
                .ToList();
            if (expectedChannels.Count > 0)
            {
                text.Append("expected-drift 四维通道：");
                text.Append(string.Join("；", expectedChannels));
                text.Append("\n\n");
            }

            text.Append("## 内容根状态\n\n");
            text.Append("| 内容根 | 文件 | excluded | orphan | ungrouped | present-unreferenced | ok | known-missing | unknown-missing | excluded 细分 | 类别 |\n");
            text.Append("|---|---:|---:|---:|---:|---:|---:|---:|---:|---|---|\n");
            foreach (var root in ContentRoots.OrderBy(summary => summary.Root, StringComparer.Ordinal))
            {
                text.Append($"| {Escape(root.Root)} | {root.Files} | {StateText(root.States, MatrixPrimaryState.Excluded)} | " +
                            $"{StateText(root.States, MatrixPrimaryState.Orphan)} | {StateText(root.States, MatrixPrimaryState.Ungrouped)} | " +
                            $"{StateText(root.States, MatrixPrimaryState.PresentUnreferenced)} | {StateText(root.States, MatrixPrimaryState.Ok)} | " +
                            $"{StateText(root.States, MatrixPrimaryState.KnownMissing)} | {StateText(root.States, MatrixPrimaryState.UnknownMissing)} | " +
                            $"{DescribeCounts(root.ExcludedReasons)} | {DescribeCounts(root.Categories)} |\n");
            }
            text.Append('\n');

            text.Append($"## 资产类别（{Categories.Count}）\n\n");
            if (Categories.Count == 0) text.Append("无（没有带资产路径的条目）。\n\n");
            else
            {
                text.Append("| 类别 | 合计 | 主状态（7） | 内容根 | 分组 |\n|---|---:|---|---|---|\n");
                foreach (var category in Categories.OrderBy(summary => Array.IndexOf(CategoryOrder, summary.Category)))
                {
                    text.Append($"| {Escape(category.Category)} | {category.Total} | {DescribeStates(category.States)} | " +
                                $"{DescribeCounts(category.Roots)} | {DescribeCounts(category.Groups)} |\n");
                }
                text.Append('\n');
            }

            text.Append("## 覆盖分母\n\n");
            text.Append("| 检查 | 声明 | 实际 | 结果 |\n|---|---:|---:|---|\n");
            foreach (var check in Coverage)
            {
                text.Append($"| {check.Name} | {(check.Declared.HasValue ? check.Declared.Value.ToString() : "—")} | {check.Observed} | {(check.Ok ? "一致" : "**不一致**")} |\n");
            }
            text.Append('\n');

            if (Problems.Count > 0)
            {
                text.Append("## 问题\n\n");
                foreach (string problem in Problems.OrderBy(value => value, StringComparer.Ordinal))
                    text.Append($"- {problem}\n");
                text.Append('\n');
            }

            text.Append("## 校验器\n\n");
            text.Append("| 校验器 | 状态 | 说明 |\n|---|---|---|\n");
            foreach (var validator in Validators.OrderBy(value => value.Name, StringComparer.Ordinal))
                text.Append($"| `{validator.Name}` | {validator.Status} | {Escape(validator.Detail)} |\n");
            text.Append('\n');

            text.Append("## 注册表（known-missing）\n\n");
            text.Append($"- 条目：{Registry.Entries}\n");
            text.Append($"- bucket：{DescribeCounts(Registry.Buckets)}\n");
            text.Append($"- ledger：{DescribeCounts(Registry.Ledger)}\n");
            text.Append($"- excluded-reference：{Registry.ExcludedReference}；known-gap：资产 {Registry.KnownGapAsset} + 脚本 {Registry.KnownGapScript}\n");
            text.Append($"- 覆盖未解析 GUID：{Registry.UnresolvedCovered}\n\n");

            text.Append($"## 注册表明细（{RegistryEntries.Count}）\n\n");
            if (RegistryEntries.Count == 0) text.Append("无。\n\n");
            else
            {
                text.Append("| GUID | kind | bucket | owner | trigger | ledger |\n|---|---|---|---|---|---|\n");
                foreach (var entry in RegistryEntries
                             .OrderBy(value => value.Guid, StringComparer.Ordinal)
                             .ThenBy(value => value.Bucket, StringComparer.Ordinal)
                             .ThenBy(value => value.Kind, StringComparer.Ordinal))
                {
                    string ledger = string.IsNullOrEmpty(entry.LedgerFile)
                        ? "—"
                        : $"{entry.LedgerFile}#{entry.LedgerRow}";
                    text.Append($"| `{entry.Guid}` | {Escape(entry.Kind)} | {Escape(entry.Bucket)} | {Escape(entry.Owner)} | {Escape(entry.Trigger)} | {Escape(ledger)} |\n");
                }
                text.Append('\n');
            }

            text.Append("## Addressables 分组\n\n");
            text.Append("| 分组 | 条目 | 主状态（7） | 类别 | 说明 |\n|---|---:|---|---|---|\n");
            foreach (var group in GroupSummaries.OrderBy(value => value.Name, StringComparer.Ordinal))
            {
                var notes = new List<string>();
                if (group.IsBuiltIn) notes.Add("Built In Data");
                if (group.IsTest) notes.Add("Test");
                if (group.EntryCount == 0) notes.Add("空组");
                if (!group.HasBundledSchema) notes.Add("无 BundledAssetGroupSchema");
                if (!group.HasContentUpdateSchema) notes.Add("无 ContentUpdateGroupSchema");
                text.Append($"| {Escape(group.Name)} | {group.EntryCount} | {DescribeStates(group.States)} | " +
                            $"{DescribeCounts(group.Categories)} | {string.Join("、", notes)} |\n");
            }
            text.Append('\n');

            var redItems = Items.Where(item => item.Red).ToList();
            text.Append($"## 红色主条目（{redItems.Count}）\n\n");
            if (redItems.Count == 0) text.Append("无。\n\n");
            else
            {
                text.Append("| 状态 | 条目 | 原因 |\n|---|---|---|\n");
                foreach (var item in redItems)
                    text.Append($"| `{StateName(item.State)}` | {Escape(ItemLabel(item))} | {Escape(item.Reason)} |\n");
                text.Append('\n');
            }

            var known = Items.Where(item => item.State == MatrixPrimaryState.KnownMissing).ToList();
            text.Append($"## known-missing 未解析引用（{known.Count}）\n\n");
            if (known.Count == 0) text.Append("无。\n\n");
            else
            {
                text.Append("| GUID | bucket | owner | trigger | 引用来源 |\n|---|---|---|---|---|\n");
                foreach (var item in known)
                    text.Append($"| `{item.Guid}` | {Escape(item.Bucket)} | {Escape(item.Owner)} | {Escape(item.Trigger)} | {Escape(string.Join("、", item.ReferencedBy))} |\n");
                text.Append('\n');
            }

            var excluded = Items.Where(item => item.State == MatrixPrimaryState.Excluded).ToList();
            text.Append($"## excluded（{excluded.Count}）\n\n");
            if (excluded.Count == 0) text.Append("无。\n\n");
            else
            {
                text.Append("| 条目 | 原因 |\n|---|---|\n");
                foreach (var item in excluded)
                    text.Append($"| {Escape(ItemLabel(item))} | {Escape(item.Reason)} |\n");
                text.Append('\n');
            }

            var unreferenced = Items.Where(item => item.State == MatrixPrimaryState.PresentUnreferenced).ToList();
            text.Append($"## present-unreferenced（{unreferenced.Count}）\n\n");
            if (unreferenced.Count == 0) text.Append("无。\n\n");
            else
            {
                text.Append("| 文件 | 说明 |\n|---|---|\n");
                foreach (var item in unreferenced)
                    text.Append($"| {Escape(ItemLabel(item))} | 已登记但不在 Addressables/场景/预制体引用闭包里 |\n");
                text.Append('\n');
            }

            var sceneSources = Items
                .Where(item => item.State == MatrixPrimaryState.Ok &&
                               item.Domain == MatrixDomain.ContentRoot &&
                               item.Sources.Any(source => source.EndsWith(".unity", StringComparison.OrdinalIgnoreCase)))
                .ToList();
            text.Append($"## 场景引用例外（ok 内容资产，{sceneSources.Count}）\n\n");
            if (sceneSources.Count == 0) text.Append("无。\n\n");
            else
            {
                text.Append("| 文件 | 场景来源 |\n|---|---|\n");
                foreach (var item in sceneSources)
                    text.Append($"| {Escape(item.Path)} | {Escape(string.Join("、", item.Sources.Where(source => source.EndsWith(".unity", StringComparison.OrdinalIgnoreCase))))} |\n");
                text.Append('\n');
            }

            var duplicateCandidates = Findings
                .Where(finding => finding.Kind == MatrixFindingKind.DuplicateCandidate)
                .SelectMany(finding => finding.Items)
                .Distinct(StringComparer.Ordinal)
                .OrderBy(value => value, StringComparer.Ordinal)
                .ToList();
            text.Append($"## 重复候选（{duplicateCandidates.Count}）\n\n");
            if (duplicateCandidates.Count == 0) text.Append("无。\n\n");
            else
            {
                text.Append("| 逐路径候选（只报告） |\n|---|\n");
                foreach (string item in duplicateCandidates)
                    text.Append($"| {Escape(item)} |\n");
                text.Append('\n');
            }

            foreach (var finding in Findings
                         .Where(value => value.Kind == MatrixFindingKind.DefaultMaterial)
                         .OrderByDescending(value => value.Red)
                         .ThenBy(value => value.Summary, StringComparer.Ordinal))
            {
                text.Append($"## {Escape(finding.Summary)}\n\n");
                if (finding.Items.Count == 0) text.Append("无。\n\n");
                else
                {
                    foreach (string line in finding.Items.OrderBy(value => value, StringComparer.Ordinal))
                        text.Append($"- {Escape(line)}\n");
                    text.Append('\n');
                }
            }

            return text.ToString();
        }

        internal static string ItemLabel(MatrixItem item) // 扫描器 BuildLog 复用同一套标签规则
        {
            if (!string.IsNullOrEmpty(item.Path)) return item.Path;
            if (!string.IsNullOrEmpty(item.Guid)) return item.Guid;
            if (!string.IsNullOrEmpty(item.Key)) return item.Key;
            return item.Address ?? "";
        }

        static string DescribeCounts(Dictionary<string, int> counts) =>
            counts == null || counts.Count == 0 ? "无" : string.Join("、", counts.OrderBy(pair => pair.Key, StringComparer.Ordinal)
                .Select(pair => $"{pair.Key} {pair.Value}"));

        /// <summary>7 主状态的紧凑文本（含 0），用于内容根/分组/类别表。</summary>
        static string DescribeStates(Dictionary<string, int> counts) =>
            string.Join(" / ", StateOrder.Select(state => StateName(state) + " " + StateText(counts, state)));

        static int StateText(Dictionary<string, int> counts, MatrixPrimaryState state) =>
            counts != null && counts.TryGetValue(StateName(state), out int count) ? count : 0;

        static string Escape(string value) =>
            string.IsNullOrEmpty(value) ? "" : value.Replace("|", "\\|").Replace("\n", " ");
    }

    /// <summary>
    /// 资源完备矩阵的纯核心：按固定优先级把输入事实分成 7 个主状态，生成 5 类正交发现，
    /// 校验覆盖分母，并输出排序固定、无时间戳的 Markdown/JSON。
    /// </summary>
    public static class ResourceMatrixCore
    {
        static readonly string[] AllowedBuckets =
        {
            "missing-asset", "missing-script", "built-in", "unreferenced", "excluded-reference", "known-gap",
        };

        public static MatrixReport Build(MatrixInput input)
        {
            if (input == null) throw new ArgumentNullException(nameof(input));
            var report = new MatrixReport();
            report.Problems.AddRange(input.Problems);
            report.Problems.AddRange(input.ContentRoots.SelectMany(root => root.Problems));
            foreach (var root in input.ContentRoots)
            {
                foreach (string path in root.MissingRegistered)
                    report.Problems.Add($"REGISTRY-FILE-MISSING: {path}");
            }

            bool anyRoot = input.ContentRoots.Any(root => root.Present);
            var registryByGuid = BuildRegistry(input, anyRoot, report);
            var items = new List<MatrixItem>();

            // Addressables：空分组占位 + 每个原始条目恰好一个主状态。
            foreach (var group in input.Groups.OrderBy(value => value.Name, StringComparer.Ordinal))
            {
                if (group.EntryCount != 0) continue;
                items.Add(new MatrixItem
                {
                    Domain = MatrixDomain.Addressables,
                    Kind = MatrixItemKind.EmptyGroup,
                    State = MatrixPrimaryState.Excluded,
                    Key = "group:" + group.Name,
                    Group = group.Name,
                    Reason = "empty",
                });
            }

            foreach (var entry in input.Entries
                         .OrderBy(value => value.Group, StringComparer.Ordinal)
                         .ThenBy(value => value.Address, StringComparer.Ordinal)
                         .ThenBy(value => value.Guid, StringComparer.Ordinal))
            {
                var item = new MatrixItem
                {
                    Domain = MatrixDomain.Addressables,
                    Kind = MatrixItemKind.AddressableEntry,
                    Key = entry.Group + "/" + (string.IsNullOrEmpty(entry.Address) ? entry.Guid : entry.Address),
                    Group = entry.Group,
                    Guid = entry.Guid,
                    Address = entry.Address,
                    Path = entry.AssetPath,
                    Labels = Sorted(entry.Labels),
                };
                if (entry.IsPseudo || IsBuiltInGroup(input, entry.Group))
                {
                    item.State = MatrixPrimaryState.Excluded;
                    item.Reason = "built-in";
                }
                else if (IsTestGroup(input, entry.Group))
                {
                    item.State = MatrixPrimaryState.Excluded;
                    item.Reason = "test-only";
                }
                else
                {
                    string generatedKind = GeneratedKindOf(input.ContentRoots, entry.AssetPath);
                    if (generatedKind != null)
                    {
                        item.State = MatrixPrimaryState.Excluded;
                        item.Reason = generatedKind;
                    }
                    else if (!entry.Resolves || string.IsNullOrEmpty(entry.AssetPath))
                    {
                        item.State = MatrixPrimaryState.Orphan;
                        item.Reason = "addressables-entry-path-missing";
                    }
                    else
                    {
                        item.State = MatrixPrimaryState.Ok;
                    }
                }
                items.Add(item);
            }

            // 内容根：生成登记或 import-list include=no -> excluded；登记但未引用 -> present-unreferenced；未登记 -> ungrouped。
            foreach (var root in input.ContentRoots.OrderBy(value => value.Root, StringComparer.Ordinal))
            {
                if (!root.Present) continue;
                foreach (var file in root.Files
                             .OrderBy(value => value.RelativePath, StringComparer.Ordinal))
                {
                    var item = new MatrixItem
                    {
                        Domain = MatrixDomain.ContentRoot,
                        Kind = MatrixItemKind.ContentFile,
                        Key = "file:" + file.Root + "/" + file.RelativePath,
                        Root = file.Root,
                        Path = file.Path,
                        RelativePath = file.RelativePath,
                        Sources = Sorted(file.Sources),
                    };
                    if (!string.IsNullOrEmpty(file.GeneratedKind))
                    {
                        item.State = MatrixPrimaryState.Excluded;
                        item.Reason = file.GeneratedKind;
                    }
                    else if (file.ImportExcluded)
                    {
                        item.State = MatrixPrimaryState.Excluded;
                        item.Reason = "import-excluded";
                    }
                    else if (!file.InImportList)
                    {
                        item.State = MatrixPrimaryState.Ungrouped;
                        item.Reason = "not-in-import-list-or-generated-registry";
                    }
                    else if (file.Reachable || file.ExplicitEntry)
                    {
                        item.State = MatrixPrimaryState.Ok;
                    }
                    else
                    {
                        item.State = MatrixPrimaryState.PresentUnreferenced;
                        item.Reason = "registered-but-not-reachable";
                    }
                    items.Add(item);
                }
            }

            // 未解析 GUID：注册表里的 known/excluded，或红 unknown。
            foreach (var unresolved in input.Unresolved
                         .OrderBy(value => value.Guid, StringComparer.Ordinal))
            {
                var item = new MatrixItem
                {
                    Domain = MatrixDomain.UnresolvedReference,
                    Kind = MatrixItemKind.UnresolvedGuid,
                    Key = "guid:" + unresolved.Guid,
                    Guid = unresolved.Guid,
                    ReferencedBy = Sorted(unresolved.ReferencedBy),
                };
                if (!registryByGuid.TryGetValue(unresolved.Guid.ToLowerInvariant(), out var registered))
                {
                    item.State = MatrixPrimaryState.UnknownMissing;
                    item.Reason = "unregistered-unresolved-guid";
                }
                else if (registered.Bucket == "built-in")
                {
                    item.State = MatrixPrimaryState.Excluded;
                    item.Reason = "built-in";
                    item.Bucket = registered.Bucket;
                    item.Owner = registered.Owner;
                    item.Trigger = registered.Trigger;
                }
                else if (registered.Bucket == "excluded-reference")
                {
                    item.State = MatrixPrimaryState.Excluded;
                    item.Reason = "excluded-source";
                    item.Bucket = registered.Bucket;
                    item.Owner = registered.Owner;
                    item.Trigger = registered.Trigger;
                }
                else
                {
                    item.State = MatrixPrimaryState.KnownMissing;
                    item.Reason = registered.Reason;
                    item.Bucket = registered.Bucket;
                    item.Owner = registered.Owner;
                    item.Trigger = registered.Trigger;
                }
                items.Add(item);
            }

            report.Items = items
                .OrderBy(item => item.Domain)
                .ThenBy(item => ItemKindOrder(item.Kind))
                .ThenBy(item => item.Key, StringComparer.Ordinal)
                .ToList();
            if (report.Items.Count == 0 &&
                input.Groups.Count == 0 &&
                input.Entries.Count == 0 &&
                input.ContentRoots.Count == 0 &&
                input.Unresolved.Count == 0)
            {
                report.Problems.Add("EMPTY-INPUT: 没有任何可分类条目，矩阵不能当作通过");
            }

            // Findings：核心算 expected-drift，其余由扫描器给。
            report.Findings.AddRange(input.Findings.Select(NormalizeFinding));
            report.Findings.Add(BuildExpectedFinding(input.Expected));
            report.Findings = report.Findings
                .OrderBy(finding => MatrixReport.FindingOrderIndex(finding.Kind))
                .ThenByDescending(finding => finding.Red)
                .ThenBy(finding => finding.Summary, StringComparer.Ordinal)
                .ToList();

            report.Validators = input.Validators
                .OrderBy(validator => validator.Name, StringComparer.Ordinal)
                .ToList();

            FillSummaries(report, input, registryByGuid);
            BuildCoverage(report, input);
            report.Problems = report.Problems
                .Where(problem => !string.IsNullOrEmpty(problem))
                .Distinct(StringComparer.Ordinal)
                .OrderBy(problem => problem, StringComparer.Ordinal)
                .ToList();

            report.Pass = report.Problems.Count == 0 &&
                          report.Items.All(item => !item.Red) &&
                          report.Findings.All(finding => !finding.Red) &&
                          report.Validators.All(validator =>
                              validator.Status != "fail" && validator.Status != "error");
            return report;
        }

        static Dictionary<string, MatrixRegistryEntry> BuildRegistry(MatrixInput input, bool anyRoot, MatrixReport report)
        {
            var byGuid = new Dictionary<string, MatrixRegistryEntry>(StringComparer.Ordinal);
            if (!anyRoot)
            {
                // 无内容根 = content-root 段 N/A，先于 registry 缺失/坏。
                return byGuid;
            }
            if (!input.Registry.Present)
            {
                report.Problems.Add("REGISTRY-MISSING: 内容根存在但没有 known-missing.json");
                return byGuid;
            }
            report.Problems.AddRange(input.Registry.Problems);
            var ledgerRows = new HashSet<string>(StringComparer.Ordinal);
            foreach (var entry in input.Registry.Entries
                         .OrderBy(value => value.Guid, StringComparer.Ordinal)
                         .ThenBy(value => value.Bucket, StringComparer.Ordinal))
            {
                string guid = (entry.Guid ?? "").ToLowerInvariant();
                if (guid.Length != 32 || !guid.All(IsHex))
                    report.Problems.Add($"REGISTRY-GUID: 非法 GUID '{entry.Guid}'");
                if (!AllowedBuckets.Contains(entry.Bucket))
                    report.Problems.Add($"REGISTRY-BUCKET: {entry.Guid} 的 bucket '{entry.Bucket}' 不认识");
                if (string.IsNullOrEmpty(entry.Owner))
                    report.Problems.Add($"REGISTRY-OWNER: {entry.Guid} 没有 owner");
                if (string.IsNullOrEmpty(entry.Trigger))
                    report.Problems.Add($"REGISTRY-TRIGGER: {entry.Guid} 没有 trigger");
                if (!string.IsNullOrEmpty(entry.LedgerFile))
                {
                    string row = entry.LedgerFile + "#" + entry.LedgerRow;
                    if (!ledgerRows.Add(row))
                        report.Problems.Add($"REGISTRY-LEDGER-DUPLICATE: {row}");
                }
                if (guid.Length == 32 && !byGuid.ContainsKey(guid)) byGuid[guid] = entry;
                else if (guid.Length == 32)
                    report.Problems.Add($"REGISTRY-DUPLICATE-GUID: {entry.Guid}");
            }
            return byGuid;
        }

        static readonly string[] ExpectedChannelOrder =
        {
            "expected", "AssetKeys", "AssetLabels", "JunoFrameworkResourcePaths",
        };

        static MatrixFinding BuildExpectedFinding(MatrixExpectedInput expected)
        {
            var finding = new MatrixFinding { Kind = MatrixFindingKind.ExpectedDrift, Items = new List<string>() };
            if (!expected.Present)
            {
                finding.Status = "not-run";
                finding.Summary = "expected 声明不存在（N/A）";
                AttachExpectedChannels(finding, expected);
                return finding;
            }
            if (expected.Problems.Count > 0)
            {
                finding.Red = true;
                finding.Status = "fail";
                finding.Summary = "expected 读取/解析失败";
                finding.Items.AddRange(expected.Problems.OrderBy(value => value, StringComparer.Ordinal));
                AttachExpectedChannels(finding, expected);
                return finding;
            }
            if (expected.GroupCount != expected.Groups.Count)
            {
                finding.Items.Add($"expected 声明 {expected.GroupCount} 组，解析出 {expected.Groups.Count} 组");
            }
            int declaredEntries = expected.Groups.Sum(group => group.Entries);
            if (declaredEntries != expected.TotalEntries)
            {
                finding.Items.Add($"expected totals {expected.TotalEntries}，各组之和 {declaredEntries}");
            }
            foreach (var group in expected.Groups.OrderBy(value => value.Name, StringComparer.Ordinal))
            {
                if (!expected.LiveEntries.TryGetValue(group.Name, out int live))
                {
                    finding.Items.Add($"组 {group.Name}：expected {group.Entries} 条，live 缺组");
                    continue;
                }
                if (live != group.Entries)
                    finding.Items.Add($"组 {group.Name}：expected {group.Entries} 条，live {live} 条");
            }
            finding.Red = finding.Items.Count > 0;
            finding.Status = finding.Red ? "fail" : "pass";
            finding.Summary = finding.Red
                ? "expected 与 live 不一致"
                : $"expected {expected.Groups.Count} 组 / {expected.TotalEntries} 条与 live 一致";
            AttachExpectedChannels(finding, expected);
            return finding;
        }

        /// <summary>
        /// 把 expected-drift 的四维通道写进 finding：expected 由矩阵自己跑，AssetKeys/AssetLabels/
        /// JunoFrameworkResourcePaths 由稳定资源路径清单检查按 EXPD-KEYS/EXPD-LABELS/EXPD-MANIFEST 校验。
        /// 这样只读矩阵报告不会只暗示 expected 一维，和合成检查的语义保持一致。
        /// </summary>
        static void AttachExpectedChannels(MatrixFinding finding, MatrixExpectedInput expected)
        {
            List<MatrixExpectedChannel> channels = expected.Channels != null && expected.Channels.Count > 0
                ? expected.Channels
                : new List<MatrixExpectedChannel>
                {
                    new MatrixExpectedChannel { Name = "expected", Code = ResourcePathManifestCore.CodeExpected, Status = "matrix" },
                    new MatrixExpectedChannel { Name = "AssetKeys", Code = ResourcePathManifestCore.CodeKeys, Status = "not-run" },
                    new MatrixExpectedChannel { Name = "AssetLabels", Code = ResourcePathManifestCore.CodeLabels, Status = "not-run" },
                    new MatrixExpectedChannel
                    {
                        Name = "JunoFrameworkResourcePaths", Code = ResourcePathManifestCore.CodeManifest, Status = "not-run",
                    },
                };
            var byName = channels.Where(channel => channel != null)
                .GroupBy(channel => channel.Name, StringComparer.Ordinal)
                .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);
            var lines = new List<string>();
            foreach (string name in ExpectedChannelOrder)
            {
                if (!byName.TryGetValue(name, out MatrixExpectedChannel channel)) continue;
                string status = name == "expected"
                    ? finding.Status == "not-run" ? "n/a" : finding.Status
                    : channel.Status;
                lines.Add($"{name}={status}（{channel.Code}）");
            }
            finding.Channels = lines;
            string channelsText = lines.Count == 0 ? "" : "；四维：" + string.Join("，", lines);
            finding.Summary += channelsText;
        }

        static MatrixFinding NormalizeFinding(MatrixFindingInput input) => new MatrixFinding
        {
            Kind = input.Kind,
            Red = input.Red,
            Status = input.Status ?? (input.Red ? "fail" : "report"),
            Summary = input.Summary ?? "",
            Items = Sorted(input.Items),
        };

        static void FillSummaries(MatrixReport report, MatrixInput input,
            Dictionary<string, MatrixRegistryEntry> registryByGuid)
        {
            report.Meta = input.Meta ?? new MatrixScanMeta();
            report.Labels = Sorted(input.Labels);
            // labelCount 从实际 labels 派生，避免扫描器漏填时 JSON meta.labelCount 恒为 0。
            report.Meta.LabelCount = report.Labels.Count;
            report.Groups = input.Groups
                .OrderBy(group => group.Name, StringComparer.Ordinal)
                .Select(group => new MatrixGroupInput
                {
                    Name = group.Name,
                    EntryCount = group.EntryCount,
                    IsBuiltIn = group.IsBuiltIn,
                    IsTest = group.IsTest,
                    HasBundledSchema = group.HasBundledSchema,
                    HasContentUpdateSchema = group.HasContentUpdateSchema,
                })
                .ToList();
            report.GroupSummaries = input.Groups
                .OrderBy(group => group.Name, StringComparer.Ordinal)
                .Select(group =>
                {
                    var items = report.Items.Where(item =>
                        item.Domain == MatrixDomain.Addressables &&
                        string.Equals(item.Group, group.Name, StringComparison.Ordinal)).ToList();
                    return new MatrixGroupSummary
                    {
                        Name = group.Name,
                        EntryCount = group.EntryCount,
                        IsBuiltIn = group.IsBuiltIn,
                        IsTest = group.IsTest,
                        HasBundledSchema = group.HasBundledSchema,
                        HasContentUpdateSchema = group.HasContentUpdateSchema,
                        States = StateCounts(items),
                        Categories = CategoryCounts(items),
                    };
                })
                .ToList();

            report.Addressables = new MatrixAddressablesSummary
            {
                Groups = input.Groups.Count,
                RawEntries = input.Entries.Count,
                AssetEntries = input.Entries.Count(entry => !entry.IsPseudo),
                PseudoEntries = input.Entries.Count(entry => entry.IsPseudo),
                EmptyGroups = input.Groups.Count(group => group.EntryCount == 0),
                TestEntries = input.Entries.Count(entry => IsTestGroup(input, entry.Group)),
                Labels = input.Labels.Count,
                GroupsWithBundledSchema = input.Groups.Count(group => group.HasBundledSchema),
                GroupsWithContentUpdateSchema = input.Groups.Count(group => group.HasContentUpdateSchema),
            };

            report.Expected = new MatrixExpectedSummary
            {
                Present = input.Expected.Present,
                Groups = input.Expected.Groups.Count,
                Entries = input.Expected.Groups.Sum(group => group.Entries),
                LiveGroups = input.Expected.Groups.Count(group => input.Expected.LiveEntries.ContainsKey(group.Name)),
                LiveEntries = input.Expected.Groups
                    .Where(group => input.Expected.LiveEntries.ContainsKey(group.Name))
                    .Sum(group => input.Expected.LiveEntries[group.Name]),
                Matched = input.Expected.Present && input.Expected.Problems.Count == 0 &&
                          input.Expected.Groups.All(group =>
                              input.Expected.LiveEntries.TryGetValue(group.Name, out int live) &&
                              live == group.Entries) &&
                          input.Expected.GroupCount == input.Expected.Groups.Count &&
                          input.Expected.TotalEntries == input.Expected.Groups.Sum(group => group.Entries),
            };

            var unresolvedItems = report.Items
                .Where(item => item.Domain == MatrixDomain.UnresolvedReference)
                .ToList();
            report.Unresolved = new MatrixUnresolvedSummary
            {
                Total = unresolvedItems.Count,
                KnownMissing = unresolvedItems.Count(item => item.State == MatrixPrimaryState.KnownMissing),
                Excluded = unresolvedItems.Count(item => item.State == MatrixPrimaryState.Excluded),
                UnknownMissing = unresolvedItems.Count(item => item.State == MatrixPrimaryState.UnknownMissing),
                ScriptContext = input.Unresolved.Count(item => item.ScriptContext),
                AssetContext = input.Unresolved.Count(item => item.AssetContext),
                BothContext = input.Unresolved.Count(item => item.ScriptContext && item.AssetContext),
            };

            var registry = new MatrixRegistrySummary { Entries = input.Registry.Entries.Count };
            foreach (var entry in input.Registry.Entries)
            {
                Increment(registry.Buckets, entry.Bucket ?? "");
                Increment(registry.Kinds, entry.Kind ?? "");
                if (!string.IsNullOrEmpty(entry.LedgerFile)) Increment(registry.Ledger, entry.LedgerFile);
                if (entry.Bucket == "excluded-reference") registry.ExcludedReference++;
                if (entry.Bucket == "known-gap" && entry.Kind == "asset") registry.KnownGapAsset++;
                if (entry.Bucket == "known-gap" && entry.Kind == "script") registry.KnownGapScript++;
            }
            registry.UnresolvedCovered = unresolvedItems.Count(item =>
                !string.IsNullOrEmpty(item.Guid) &&
                registryByGuid.ContainsKey(item.Guid.ToLowerInvariant()));
            report.Registry = registry;
            report.RegistryEntries = input.Registry.Entries
                .OrderBy(entry => entry.Guid, StringComparer.Ordinal)
                .ThenBy(entry => entry.Bucket, StringComparer.Ordinal)
                .ThenBy(entry => entry.Kind, StringComparer.Ordinal)
                .Select(entry => new MatrixRegistryEntry
                {
                    Guid = entry.Guid,
                    Kind = entry.Kind,
                    Bucket = entry.Bucket,
                    Owner = entry.Owner,
                    Trigger = entry.Trigger,
                    Reason = entry.Reason,
                    LedgerFile = entry.LedgerFile,
                    LedgerRow = entry.LedgerRow,
                    ScriptContext = entry.ScriptContext,
                    AssetContext = entry.AssetContext,
                })
                .ToList();

            foreach (var root in input.ContentRoots.OrderBy(value => value.Root, StringComparer.Ordinal))
            {
                var rootItems = report.Items.Where(item =>
                    item.Domain == MatrixDomain.ContentRoot &&
                    string.Equals(item.Root, root.Root, StringComparison.Ordinal)).ToList();
                var excludedReasons = new Dictionary<string, int>(StringComparer.Ordinal);
                foreach (var item in rootItems.Where(item => item.State == MatrixPrimaryState.Excluded))
                    Increment(excludedReasons, string.IsNullOrEmpty(item.Reason) ? "unknown" : item.Reason);
                report.ContentRoots.Add(new MatrixContentRootSummary
                {
                    Root = root.Root,
                    Present = root.Present,
                    Files = root.Files.Count,
                    Include = root.Files.Count(file => file.InImportList),
                    Generated = root.Files.Count(file => !string.IsNullOrEmpty(file.GeneratedKind)),
                    Excluded = rootItems.Count(item => item.State == MatrixPrimaryState.Excluded),
                    Ungrouped = rootItems.Count(item => item.State == MatrixPrimaryState.Ungrouped),
                    PresentUnreferenced = rootItems.Count(item => item.State == MatrixPrimaryState.PresentUnreferenced),
                    Ok = rootItems.Count(item => item.State == MatrixPrimaryState.Ok),
                    States = StateCounts(rootItems),
                    ExcludedReasons = excludedReasons,
                    Categories = CategoryCounts(rootItems),
                });
            }

            // 资产类别维度：只统计有资产路径的条目（空分组/未解析 GUID 没有类别），按内容和分组拆分。
            var pathItems = report.Items.Where(item => !string.IsNullOrEmpty(item.Path)).ToList();
            foreach (string category in MatrixReport.CategoryOrder)
            {
                var items = pathItems
                    .Where(item => string.Equals(MatrixReport.CategoryOf(item.Path), category, StringComparison.Ordinal))
                    .ToList();
                if (items.Count == 0) continue;
                var roots = new Dictionary<string, int>(StringComparer.Ordinal);
                var groups = new Dictionary<string, int>(StringComparer.Ordinal);
                foreach (var item in items)
                {
                    if (item.Domain == MatrixDomain.ContentRoot) Increment(roots, item.Root);
                    else if (item.Domain == MatrixDomain.Addressables) Increment(groups, item.Group);
                }
                report.Categories.Add(new MatrixCategorySummary
                {
                    Category = category,
                    Total = items.Count,
                    States = StateCounts(items),
                    Roots = roots,
                    Groups = groups,
                });
            }
        }

        /// <summary>7 主状态的完整计数（没有条目的状态也写 0，保证每个维度都是 7 项分布）。</summary>
        static Dictionary<string, int> StateCounts(IEnumerable<MatrixItem> items)
        {
            var counts = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var state in MatrixReport.StateOrder)
                counts[MatrixReport.StateName(state)] = 0;
            foreach (var item in items ?? Enumerable.Empty<MatrixItem>())
            {
                string name = MatrixReport.StateName(item.State);
                counts.TryGetValue(name, out int count);
                counts[name] = count + 1;
            }
            return counts;
        }

        /// <summary>按资产类别统计条目；没有路径的条目不进类别维度。</summary>
        static Dictionary<string, int> CategoryCounts(IEnumerable<MatrixItem> items)
        {
            var counts = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var item in items ?? Enumerable.Empty<MatrixItem>())
            {
                string category = MatrixReport.CategoryOf(item.Path);
                if (category != null) Increment(counts, category);
            }
            return counts;
        }

        static void BuildCoverage(MatrixReport report, MatrixInput input)
        {
            var coverage = input.Coverage ?? new MatrixCoverageInput();
            Add(report, "groups", coverage.Groups, input.Groups.Count);
            Add(report, "raw-entries", coverage.RawEntries, input.Entries.Count);
            Add(report, "asset-entries", coverage.AssetEntries, input.Entries.Count(entry => !entry.IsPseudo));
            Add(report, "pseudo-entries", coverage.PseudoEntries, input.Entries.Count(entry => entry.IsPseudo));
            Add(report, "empty-groups", coverage.EmptyGroups, input.Groups.Count(group => group.EntryCount == 0));
            Add(report, "test-entries", coverage.TestEntries, input.Entries.Count(entry => IsTestGroup(input, entry.Group)));
            var presentRoots = input.ContentRoots.Where(root => root.Present).ToList();
            Add(report, "content-files", coverage.ContentFiles, presentRoots.Sum(root => root.Files.Count));
            Add(report, "content-include", coverage.ContentInclude, presentRoots.Sum(root => root.Files.Count(file => file.InImportList)));
            Add(report, "content-generated", coverage.ContentGenerated, presentRoots.Sum(root => root.Files.Count(file => !string.IsNullOrEmpty(file.GeneratedKind))));
            Add(report, "unresolved-guids", coverage.UnresolvedGuids, input.Unresolved.Count);
            Add(report, "expected-groups", coverage.ExpectedGroups, input.Expected.Present ? input.Expected.Groups.Count : 0);
            Add(report, "expected-entries", coverage.ExpectedEntries, input.Expected.Present ? input.Expected.Groups.Sum(group => group.Entries) : 0);

            // 分类后逐类条目数必须和输入一致：防止过滤/异常导致丢行。
            Add(report, "items-addressable-entries", input.Entries.Count,
                report.Items.Count(item => item.Kind == MatrixItemKind.AddressableEntry));
            Add(report, "items-empty-groups", input.Groups.Count(group => group.EntryCount == 0),
                report.Items.Count(item => item.Kind == MatrixItemKind.EmptyGroup));
            Add(report, "items-content-files", presentRoots.Sum(root => root.Files.Count),
                report.Items.Count(item => item.Kind == MatrixItemKind.ContentFile));
            Add(report, "items-unresolved-guids", input.Unresolved.Count,
                report.Items.Count(item => item.Kind == MatrixItemKind.UnresolvedGuid));

            foreach (var check in report.Coverage.Where(value => !value.Ok))
                report.Problems.Add($"COVERAGE-{check.Name}: 声明 {check.Declared}，实际 {check.Observed}");
        }

        static void Add(MatrixReport report, string name, int? declared, int observed)
        {
            if (!declared.HasValue) return;
            report.Coverage.Add(new MatrixCoverageCheck
            {
                Name = name,
                Declared = declared,
                Observed = observed,
                Ok = declared.Value == observed,
            });
        }

        static void Increment(Dictionary<string, int> counts, string key)
        {
            if (string.IsNullOrEmpty(key)) return;
            counts.TryGetValue(key, out int count);
            counts[key] = count + 1;
        }

        static bool IsBuiltInGroup(MatrixInput input, string group) =>
            input.Groups.Any(value => value.Name == group && value.IsBuiltIn) ||
            group == AssetConventions.BuiltInGroup;

        static bool IsTestGroup(MatrixInput input, string group) =>
            input.Groups.Any(value => value.Name == group && value.IsTest) ||
            group == AssetConventions.TestGroup;

        static string GeneratedKindOf(IEnumerable<MatrixContentRootInput> roots, string assetPath)
        {
            if (string.IsNullOrEmpty(assetPath)) return null;
            foreach (var root in roots)
            {
                if (!root.Present) continue;
                string prefix = root.Root + "/";
                if (!assetPath.StartsWith(prefix, StringComparison.Ordinal)) continue;
                string relative = assetPath.Substring(prefix.Length);
                foreach (var file in root.Files)
                {
                    if (string.Equals(file.RelativePath, relative, StringComparison.Ordinal) &&
                        !string.IsNullOrEmpty(file.GeneratedKind))
                        return file.GeneratedKind;
                }
            }
            return null;
        }

        static int ItemKindOrder(MatrixItemKind kind) => kind switch
        {
            MatrixItemKind.EmptyGroup => 0,
            MatrixItemKind.AddressableEntry => 1,
            MatrixItemKind.ContentFile => 2,
            MatrixItemKind.UnresolvedGuid => 3,
            _ => 4,
        };

        static List<string> Sorted(IEnumerable<string> values) =>
            values == null
                ? new List<string>()
                : values.Where(value => !string.IsNullOrEmpty(value))
                    .Distinct(StringComparer.Ordinal)
                    .OrderBy(value => value, StringComparer.Ordinal)
                    .ToList();

        static bool IsHex(char value) =>
            (value >= '0' && value <= '9') ||
            (value >= 'a' && value <= 'f') ||
            (value >= 'A' && value <= 'F');
    }
}
