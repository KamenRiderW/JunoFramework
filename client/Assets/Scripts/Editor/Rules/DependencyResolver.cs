using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace JunoFramework.EditorTools
{
    /// <summary>一个生产条目（Addressable 根）：BFS 只从它出发，主机只记它（plan §4.2）。</summary>
    public sealed class DependencyRoot
    {
        public string AssetPath;
        public string Group;
        public string EntryAddress;
    }

    /// <summary>
    /// 记录级输入（plan §4.1）：路径 → 直接依赖、生产根、Addressable 边界、分组打包方式与分层。
    /// 夹具直接构造它，不碰 AssetDatabase；真实数据由 GroupDependencyDataSource 收集。
    /// </summary>
    public sealed class DependencyScanInput
    {
        public IReadOnlyDictionary<string, string[]> Dependencies = new Dictionary<string, string[]>();
        public IReadOnlyList<DependencyRoot> Roots = Array.Empty<DependencyRoot>();

        /// <summary>
        /// 只用于组边/环、不算主机的节点入口（Shared_*/Common 等，plan §4.2）。它们仍参与依赖遍历，
        /// 这样 Shared↔Shared、Shared→生产、生产→Shared 的边都查得到，但不会出现在散落 finding 的主机里。
        /// </summary>
        public IReadOnlyList<DependencyRoot> NodeRoots = Array.Empty<DependencyRoot>();

        /// <summary>
        /// “穿透边”：父资产 → 子依赖。子依赖本身不记 host/不算散落候选，但仍继续沿它展开内容。
        /// 用于场景/预制体里以 PrefabInstance 实例化的 prefab：内容烘进父 bundle，prefab 资产本身不是 bundle 资产。
        /// 键是父资产路径，值是子依赖路径集合。缺失脚本引用不是穿透边，而是直接丢弃（构建会剥掉该组件）。
        /// </summary>
        public IReadOnlyDictionary<string, HashSet<string>> PassThroughDependencies =
            new Dictionary<string, HashSet<string>>();

        /// <summary>所有可解析 Addressable 条目：路径 → 分组。BFS 遇到它停下，不算作“非 Addressable 散落候选”。</summary>
        public IReadOnlyDictionary<string, string> Boundary = new Dictionary<string, string>();

        public IReadOnlyDictionary<string, GroupBundleMode> GroupModes = new Dictionary<string, GroupBundleMode>();

        /// <summary>分组属于哪层；默认读 AssetConventions（产品构建期间自动读 BuildPlan）。夹具可替换。</summary>
        public Func<string, AssetConventions.ContentLayer> LayerOf = AssetConventions.LayerOf;

        /// <summary>--all 调试：跳过默认过滤规则，让被过滤的依赖也出现在 findings 里。</summary>
        public bool IncludeAll;
    }

    /// <summary>一条默认过滤规则挡下的候选及原因（证据里的排除清单；也供 --all 排查）。</summary>
    public sealed class DependencyExclusion
    {
        public string AssetPath;
        public string Reason;
        public DependencyHost[] Hosts = Array.Empty<DependencyHost>();
    }

    public sealed class DependencyResolution
    {
        public DependencyFinding[] Findings = Array.Empty<DependencyFinding>();
        public IReadOnlyDictionary<string, DependencyHost[]> AllHosts = new Dictionary<string, DependencyHost[]>();
        public (string From, string To)[] GroupEdges = Array.Empty<(string, string)>();
        public string[] CycleGroups = Array.Empty<string>();
        public IReadOnlyList<DependencyExclusion> Exclusions = Array.Empty<DependencyExclusion>();
    }

    public interface IDependencyResolver
    {
        DependencyResolution Resolve(DependencyScanInput input);
    }

    /// <summary>
    /// 组级近似解析器：从生产根出发做 BFS，遇到 Addressable 边界停下（plan §4.2/§4.4）。
    /// hosts 只记生产根并按 (Group, EntryAddress) 去重；同一非 Addressable 依赖被两个以上生产组引用才算潜在散落。
    /// 环检测把分组当图节点（Shared_* 也是节点，只不作为根/主机）。纯输入/输出，不读工程数据。
    /// 输入可标“穿透边”：场景实例 prefab 的资产本身不记 host，但内容依赖仍参与 BFS，贴近构建真实边界。
    /// </summary>
    public sealed class DependencyResolver : IDependencyResolver
    {
        const string Source = "组级近似（构建前）";
        const string UnknownSuggestion = "无法判断";

        // plan §4.4 的映射表本应放 AssetConventions；文件所有权只允许 Rules，先留在这里，
        // 后续票需要时再上移（不改冻结的 spec/plan）。UI 与 Shared 前缀、Common 组名都读 AssetConventions。
        static readonly string UiGroup = AssetConventions.FixedGroups.First(name => name == "UI");
        static readonly string UiPrefix = UiGroup + "_";
        static readonly string UiCommonGroup = UiPrefix + AssetConventions.CommonGroup;
        static readonly string SharedPrefix = AssetConventions.GroupPrefixes.First(name => name == "Shared");
        const string SharedShaderGroup = "Shared_Shaders";

        static readonly string[] TextureExtensions =
            { ".png", ".jpg", ".jpeg", ".tga", ".psd", ".tif", ".tiff", ".exr", ".hdr", ".bmp" };
        static readonly string[] ModelExtensions = { ".fbx", ".obj", ".blend", ".max", ".ma", ".mb", ".dae" };
        static readonly string[] AnimationExtensions = { ".anim", ".controller", ".overridecontroller", ".playable" };
        static readonly string[] AudioExtensions = { ".wav", ".ogg", ".mp3", ".aif", ".aiff", ".flac" };
        static readonly string[] ScriptExtensions = { ".cs", ".dll", ".asmdef" };

        public DependencyResolution Resolve(DependencyScanInput input)
        {
            if (input == null) return new DependencyResolution();

            IReadOnlyDictionary<string, string[]> dependencies =
                input.Dependencies ?? new Dictionary<string, string[]>();
            IReadOnlyDictionary<string, string> boundary = input.Boundary ?? new Dictionary<string, string>();
            IReadOnlyDictionary<string, GroupBundleMode> groupModes =
                input.GroupModes ?? new Dictionary<string, GroupBundleMode>();
            Func<string, AssetConventions.ContentLayer> layerOf = input.LayerOf ?? AssetConventions.LayerOf;

            // 1. 每个生产根各自 BFS：非 Addressable 依赖记 host，Addressable 条目只用来停 BFS 和记组边。
            var hostsOf = new Dictionary<string, Dictionary<string, DependencyHost>>(StringComparer.Ordinal);
            var edgeEvidence = new Dictionary<(string From, string To), (string Address, string AssetPath)>();
            List<DependencyRoot> roots = (input.Roots ?? Array.Empty<DependencyRoot>())
                .Where(root => root != null && !string.IsNullOrEmpty(root.AssetPath))
                .OrderBy(root => root.Group, StringComparer.Ordinal)
                .ThenBy(root => root.EntryAddress, StringComparer.Ordinal)
                .ThenBy(root => root.AssetPath, StringComparer.Ordinal)
                .ToList();
            var hostGroups = new HashSet<string>(roots.Select(root => root.Group), StringComparer.Ordinal);

            foreach (DependencyRoot root in roots)
            {
                var host = new DependencyHost(root.Group, root.EntryAddress);
                var visited = new HashSet<string>(StringComparer.Ordinal) { root.AssetPath };
                var pending = new Queue<string>();
                pending.Enqueue(root.AssetPath);
                while (pending.Count > 0)
                {
                    string current = pending.Dequeue();
                    if (!dependencies.TryGetValue(current, out string[] direct) || direct == null) continue;
                    HashSet<string> passThrough = null;
                    if (input.PassThroughDependencies != null &&
                        input.PassThroughDependencies.TryGetValue(current, out HashSet<string> passThroughForCurrent))
                        passThrough = passThroughForCurrent;
                    foreach (string dependency in direct)
                    {
                        if (string.IsNullOrEmpty(dependency) || dependency == current) continue;
                        if (boundary.TryGetValue(dependency, out string targetGroup))
                        {
                            // 遇到 Addressable 边界：不展开、不算散落；跨组的记一条组边（运行时加载依赖）。
                            if (!string.Equals(targetGroup, root.Group, StringComparison.Ordinal))
                                AddEdge(root, dependency, targetGroup, edgeEvidence);
                            continue;
                        }

                        // 场景实例 prefab 的资产本身不是 bundle 资产：不记 host，但仍展开它的内容依赖。
                        bool passThroughDependency = passThrough != null && passThrough.Contains(dependency);
                        if (!passThroughDependency)
                        {
                            if (!hostsOf.TryGetValue(dependency, out Dictionary<string, DependencyHost> hosts))
                                hostsOf.Add(dependency, hosts = new Dictionary<string, DependencyHost>(StringComparer.Ordinal));
                            string hostKey = root.Group + "\n" + root.EntryAddress;
                            if (!hosts.ContainsKey(hostKey)) hosts.Add(hostKey, host);
                        }
                        if (visited.Add(dependency)) pending.Enqueue(dependency);
                    }
                }
            }

            // 1b. 节点入口（Shared_*/Common 等）只补组边和环，不写 host（plan §4.2）。
            List<DependencyRoot> nodeRoots = (input.NodeRoots ?? Array.Empty<DependencyRoot>())
                .Where(root => root != null && !string.IsNullOrEmpty(root.AssetPath))
                .OrderBy(root => root.Group, StringComparer.Ordinal)
                .ThenBy(root => root.EntryAddress, StringComparer.Ordinal)
                .ThenBy(root => root.AssetPath, StringComparer.Ordinal)
                .ToList();
            foreach (DependencyRoot nodeRoot in nodeRoots)
                AddEdges(nodeRoot, dependencies, boundary, edgeEvidence);

            var allHosts = new SortedDictionary<string, DependencyHost[]>(StringComparer.Ordinal);
            foreach (KeyValuePair<string, Dictionary<string, DependencyHost>> pair in hostsOf)
                allHosts.Add(pair.Key, pair.Value.Values
                    .OrderBy(host => host.Group, StringComparer.Ordinal)
                    .ThenBy(host => host.EntryAddress, StringComparer.Ordinal)
                    .ToArray());

            // 2. 潜在散落：同一依赖被两个以上不同生产组的主机引用；同组多条目不算。
            var findings = new List<DependencyFinding>();
            var exclusions = new List<DependencyExclusion>();
            foreach (KeyValuePair<string, DependencyHost[]> pair in allHosts)
            {
                DependencyHost[] hosts = pair.Value;
                int distinctGroups = hosts.Select(host => host.Group).Distinct(StringComparer.Ordinal).Count();
                if (distinctGroups < 2) continue;

                string reason = input.IncludeAll ? null : FilterReason(pair.Key);
                if (reason != null)
                {
                    exclusions.Add(new DependencyExclusion { AssetPath = pair.Key, Reason = reason, Hosts = hosts });
                    continue;
                }

                findings.Add(new DependencyFinding
                {
                    Kind = DependencyFindingKind.PotentialScatter,
                    AssetPath = pair.Key,
                    Hosts = hosts,
                    SuggestedGroup = SuggestGroup(pair.Key, hosts, layerOf),
                    DataSource = Source,
                });
            }

            // 3. 跨组环：组边来自生产根和节点入口；Shared_* 只作节点，环上的主机只列生产组。
            var edges = edgeEvidence.Keys
                .OrderBy(edge => edge.From, StringComparer.Ordinal)
                .ThenBy(edge => edge.To, StringComparer.Ordinal)
                .ToArray();
            (List<DependencyFinding> cycles, string[] cycleGroups) = FindCycles(edges, edgeEvidence, hostGroups);
            findings.AddRange(cycles);

            // 4. 组级近似只对 PackTogether 可信；其它打包方式标“近似受限”，由 bundle 级报告/BuildLayout 补。
            foreach (KeyValuePair<string, GroupBundleMode> pair in groupModes.OrderBy(pair => pair.Key, StringComparer.Ordinal))
            {
                if (pair.Value == GroupBundleMode.PackTogether) continue;
                findings.Add(new DependencyFinding
                {
                    Kind = DependencyFindingKind.GroupApproximationLimited,
                    AssetPath = pair.Key,
                    Hosts = Array.Empty<DependencyHost>(),
                    SuggestedGroup = "bundle 级报告（BuildLayout）",
                    DataSource = Source,
                });
            }

            findings.Sort(CompareFindings);
            return new DependencyResolution
            {
                Findings = findings.ToArray(),
                AllHosts = allHosts,
                GroupEdges = edges,
                CycleGroups = cycleGroups,
                Exclusions = exclusions.OrderBy(exclusion => exclusion.AssetPath, StringComparer.Ordinal).ToArray(),
            };
        }

        /// <summary>记一条跨组边；同一 (From, To) 只留第一条证据（固定根排序保证可复现）。</summary>
        static void AddEdge(DependencyRoot root, string dependency, string targetGroup,
            Dictionary<(string From, string To), (string Address, string AssetPath)> edgeEvidence)
        {
            var edge = (root.Group, targetGroup);
            if (!edgeEvidence.ContainsKey(edge))
                edgeEvidence.Add(edge, (root.EntryAddress, dependency));
        }

        /// <summary>
        /// 节点入口（Shared_*/Common 等）的组边扫描：沿非 Addressable 依赖走到 Addressable 边界，
        /// 只记组边、不写 host（plan §4.2）。这样环检测能看到 Shared↔Shared、Shared→生产、生产→Shared。
        /// </summary>
        static void AddEdges(DependencyRoot root, IReadOnlyDictionary<string, string[]> dependencies,
            IReadOnlyDictionary<string, string> boundary,
            Dictionary<(string From, string To), (string Address, string AssetPath)> edgeEvidence)
        {
            var visited = new HashSet<string>(StringComparer.Ordinal) { root.AssetPath };
            var pending = new Queue<string>();
            pending.Enqueue(root.AssetPath);
            while (pending.Count > 0)
            {
                string current = pending.Dequeue();
                if (!dependencies.TryGetValue(current, out string[] direct) || direct == null) continue;
                foreach (string dependency in direct)
                {
                    if (string.IsNullOrEmpty(dependency) || dependency == current) continue;
                    if (boundary.TryGetValue(dependency, out string targetGroup))
                    {
                        if (!string.Equals(targetGroup, root.Group, StringComparison.Ordinal))
                            AddEdge(root, dependency, targetGroup, edgeEvidence);
                        continue;
                    }
                    if (visited.Add(dependency)) pending.Enqueue(dependency);
                }
            }
        }

        /// <summary>
        /// 默认零噪声过滤（plan §4.4）。只对“本来会报散落”的候选调用；返回 null 表示保留。
        /// 运行时包资产（Packages/ 下的 shader 等）保留，Editor-only 的包资源过滤。
        /// </summary>
        internal static string FilterReason(string assetPath)
        {
            if (string.IsNullOrEmpty(assetPath)) return "空路径";
            if (!assetPath.StartsWith("Assets/", StringComparison.Ordinal) &&
                !assetPath.StartsWith("Packages/", StringComparison.Ordinal))
                return "Unity 内置资源（不在 Assets/ 或 Packages/ 下）";

            string extension = Path.GetExtension(assetPath) ?? "";
            if (ScriptExtensions.Any(value => extension.Equals(value, StringComparison.OrdinalIgnoreCase)))
                return "脚本（随代码程序集，不是 Addressables 资源）";
            if (assetPath.IndexOf("/Editor/", StringComparison.Ordinal) >= 0 ||
                assetPath.IndexOf("Editor Resources/", StringComparison.Ordinal) >= 0)
                return "Editor-only 资源";
            if (assetPath.IndexOf("/Resources/", StringComparison.Ordinal) >= 0)
                return "Resources 目录（随包，不归 Addressables 管）";
            if (AssetConventions.IsInTestFolder(assetPath)) return "Test 文件夹";
            if (AssetConventions.IsAtlasFile(assetPath)) return "图集文件";
            if (AssetConventions.IsAtlasSprite(assetPath)) return "图集成员（已由图集打包）";
            if (assetPath.StartsWith(AssetConventions.FontsFolder, StringComparison.Ordinal)) return "字体依赖";
            return null;
        }

        /// <summary>
        /// 建议目标组（plan §4.4）：UI/UI_Common → UI_Common；Shader → Shared_Shaders；常驻且无类型特例 → Common；
        /// 同层且类型可判定 → Shared_&lt;Domain&gt;；跨层/混合/未知 → 无法判断。只建议，不移动资源。
        /// </summary>
        internal static string SuggestGroup(string assetPath, DependencyHost[] hosts,
            Func<string, AssetConventions.ContentLayer> layerOf)
        {
            var groups = hosts.Select(host => host.Group).Distinct(StringComparer.Ordinal).ToList();
            string domain = DomainOf(assetPath);
            if (groups.All(IsUiGroup)) return UiCommonGroup;
            if (domain == "Shader") return SharedShaderGroup;

            var layers = groups.Select(layerOf).Distinct().ToList();
            if (layers.Count == 1 && layers[0] == AssetConventions.ContentLayer.Resident)
                return AssetConventions.CommonGroup;
            if (layers.Count == 1 && domain != null) return SharedPrefix + "_" + domain;
            return UnknownSuggestion;
        }

        static bool IsUiGroup(string group) =>
            string.Equals(group, UiGroup, StringComparison.Ordinal) ||
            group.StartsWith(UiPrefix, StringComparison.Ordinal);

        /// <summary>依赖资源的大类（plan §4.4 的“类型可判定”）；判不出来时返回 null。</summary>
        static string DomainOf(string assetPath)
        {
            string extension = (Path.GetExtension(assetPath) ?? "").ToLowerInvariant();
            switch (extension)
            {
                case ".shader":
                case ".shadergraph":
                case ".shadersubgraph":
                    return "Shader";
                case ".mat":
                    return "Material";
                case ".prefab":
                    return "Prefab";
                case ".asset":
                    return "Data";
            }
            if (TextureExtensions.Contains(extension)) return "Texture";
            if (ModelExtensions.Contains(extension)) return "Model";
            if (AnimationExtensions.Contains(extension)) return "Anim";
            if (AudioExtensions.Contains(extension)) return "Audio";
            return null;
        }

        /// <summary>Tarjan 强连通分量：大小 &gt; 1 的分量就是跨组环；每个分量出一条 finding。</summary>
        static (List<DependencyFinding>, string[]) FindCycles((string From, string To)[] edges,
            Dictionary<(string From, string To), (string Address, string AssetPath)> evidence,
            HashSet<string> hostGroups)
        {
            var findings = new List<DependencyFinding>();
            var cycleGroups = new SortedSet<string>(StringComparer.Ordinal);
            if (edges.Length == 0) return (findings, Array.Empty<string>());

            List<string> nodes = edges.SelectMany(edge => new[] { edge.From, edge.To })
                .Distinct(StringComparer.Ordinal).OrderBy(node => node, StringComparer.Ordinal).ToList();
            var adjacency = nodes.ToDictionary(node => node, _ => new List<string>(), StringComparer.Ordinal);
            foreach ((string From, string To) edge in edges) adjacency[edge.From].Add(edge.To);
            foreach (List<string> targets in adjacency.Values) targets.Sort(StringComparer.Ordinal);

            var index = new Dictionary<string, int>(StringComparer.Ordinal);
            var low = new Dictionary<string, int>(StringComparer.Ordinal);
            var stack = new Stack<string>();
            var onStack = new HashSet<string>(StringComparer.Ordinal);
            var components = new List<List<string>>();
            int nextIndex = 0;

            void Visit(string node)
            {
                index[node] = low[node] = nextIndex++;
                stack.Push(node);
                onStack.Add(node);
                foreach (string target in adjacency[node])
                {
                    if (!index.ContainsKey(target))
                    {
                        Visit(target);
                        low[node] = Math.Min(low[node], low[target]);
                    }
                    else if (onStack.Contains(target))
                    {
                        low[node] = Math.Min(low[node], index[target]);
                    }
                }

                if (low[node] != index[node]) return;
                var component = new List<string>();
                string member;
                do
                {
                    member = stack.Pop();
                    onStack.Remove(member);
                    component.Add(member);
                } while (member != node);
                components.Add(component);
            }

            foreach (string node in nodes)
                if (!index.ContainsKey(node)) Visit(node);

            foreach (List<string> component in components.Where(value => value.Count > 1))
            {
                var members = new HashSet<string>(component, StringComparer.Ordinal);
                List<(string From, string To)> componentEdges = edges
                    .Where(edge => members.Contains(edge.From) && members.Contains(edge.To))
                    .OrderBy(edge => edge.From, StringComparer.Ordinal)
                    .ThenBy(edge => edge.To, StringComparer.Ordinal)
                    .ToList();
                if (componentEdges.Count == 0) continue;

                var hosts = new Dictionary<string, DependencyHost>(StringComparer.Ordinal);
                foreach ((string From, string To) edge in componentEdges)
                {
                    // Shared_*/Common 等节点组只作图节点：环上证据可来自它们，但 finding 的主机只列生产组。
                    if (!hostGroups.Contains(edge.From)) continue;
                    if (!evidence.TryGetValue(edge, out (string Address, string AssetPath) value)) continue;
                    var host = new DependencyHost(edge.From, value.Address);
                    string key = host.Group + "\n" + host.EntryAddress;
                    if (!hosts.ContainsKey(key)) hosts.Add(key, host);
                }

                (string From, string To) first = componentEdges[0];
                string assetPath = evidence.TryGetValue(first, out (string Address, string AssetPath) firstEvidence)
                    ? firstEvidence.AssetPath
                    : component[0];
                findings.Add(new DependencyFinding
                {
                    Kind = DependencyFindingKind.CrossGroupCycle,
                    AssetPath = assetPath,
                    Hosts = hosts.Values
                        .OrderBy(host => host.Group, StringComparer.Ordinal)
                        .ThenBy(host => host.EntryAddress, StringComparer.Ordinal)
                        .ToArray(),
                    SuggestedGroup = "",
                    DataSource = Source,
                });
                foreach (string group in component) cycleGroups.Add(group);
            }

            return (findings, cycleGroups.ToArray());
        }

        /// <summary>固定排序：潜在散落 → 环 → bundle 级重复信息 → 近似受限；再按资源路径、主机组。</summary>
        internal static int CompareFindings(DependencyFinding left, DependencyFinding right)
        {
            int kind = ((int)left.Kind).CompareTo((int)right.Kind);
            if (kind != 0) return kind;
            int path = string.CompareOrdinal(left.AssetPath, right.AssetPath);
            if (path != 0) return path;
            string leftGroup = left.Hosts != null && left.Hosts.Length > 0 ? left.Hosts[0].Group : "";
            string rightGroup = right.Hosts != null && right.Hosts.Length > 0 ? right.Hosts[0].Group : "";
            int group = string.CompareOrdinal(leftGroup, rightGroup);
            if (group != 0) return group;
            string leftAddress = left.Hosts != null && left.Hosts.Length > 0 ? left.Hosts[0].EntryAddress : "";
            string rightAddress = right.Hosts != null && right.Hosts.Length > 0 ? right.Hosts[0].EntryAddress : "";
            return string.CompareOrdinal(leftAddress, rightAddress);
        }
    }
}
