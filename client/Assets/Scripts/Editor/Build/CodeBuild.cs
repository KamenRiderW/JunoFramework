using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using dnlib.DotNet;
using HybridCLR.Editor;
using HybridCLR.Editor.Commands;
using HybridCLR.Editor.Installer;
using HybridCLR.Editor.Settings;
using JunoFramework.Core.Assets;
using JunoFramework.Core.Assets.Signing;
using JunoFramework.Game.HotUpdate;
using UnityEditor;
using UnityEditor.AddressableAssets;
using UnityEditor.AddressableAssets.Settings;
using UnityEditor.AddressableAssets.Settings.GroupSchemas;
using UnityEditorInternal;
using UnityEngine;
using UnityEngine.ResourceManagement.ResourceProviders;

namespace JunoFramework.EditorTools
{
    /// <summary>
    /// 代码热更的构建：出包和构建前设好 HybridCLR、编译热更代码，完整构建后存下代码存档。
    /// docs/modules/assets-and-hot-update.md。
    /// - BeginBuild（出包、完整构建前）：按平台设 HybridCLR（IL2CPP 开、Mono 关；产品构建的热更名单取 BuildPlan.hotOrder，旧入口回退 AssetConventions.HotAssemblies），
    ///   Build Settings 的 Development 勾选和这次的包一致（HybridCLR 生成的桥接代码要和它一致）；IL2CPP 跑 HybridCLR 的 Generate/All
    ///   （编译、link.xml、裁剪后的随包 DLL、桥接函数、AOT 泛型清单），Mono 只编译（算 hash 用）；生成 Code 分组的文件（代码清单、热更 DLL、
    ///   补充元数据用的裁剪后随包 DLL），.meta 的 GUID 按路径算（每次一样），临时登记进 Code 分组。Dispose 时取消登记、删文件、还原 Development 勾选。
    /// - Archive（完整构建后）：在内容状态存档旁边存 Code/：代码清单、随包程序集的 hash、裁剪后的随包 DLL（zip）。
    /// - BeginContentUpdate（热更构建前）：只重新编译；随包程序集（Mono 平台是所有程序集）和发版时的 hash 比，变了就中止；
    ///   热更代码用到发版时裁剪后的随包 DLL 里没有的类型、函数就中止（HybridCLR 的缺失元数据检查）；生成 Code 分组的文件，补充元数据用发版时的。
    /// 出包只走 JunoFramework 的出包菜单（Unity 自己的 Build 菜单不会准备这些）。
    /// </summary>
    public static class CodeBuild
    {
        /// <summary>生成的文件放这里（不进 git，构建完删掉）。</summary>
        public const string GeneratedDir = "Assets/Data/Code";

        /// <summary>内容状态存档旁边的代码存档文件夹。</summary>
        public const string ArchiveFolder = "Code";

        const string ManifestFile = "Manifest.json";
        const string HashesFile = "assemblies.txt";
        const string StrippedZip = "stripped-aot.zip";

        /// <summary>HybridCLR 的 AOT 泛型清单放到 Assets 外面（放 Assets 里会编进 Assembly-CSharp、触发编译）。相对 Assets。</summary>
        const string AotReferenceFile = "../HybridCLRData/Generated/AOTGenericReferences.cs";

        /// <summary>不管这次的热更代码有没有用到，补充元数据都带上它们（以后的热更代码多半会用到它们的泛型）。</summary>
        static readonly string[] BaselineMetadata = { "mscorlib", "System", "System.Core" };

        static Session _active;

        /// <summary>出包时 PlayerBuild 已经准备好了代码，完整构建沿用、不再准备一遍。</summary>
        public static bool IsActive => _active != null;

        /// <summary>
        /// N3：最近一次 CodeBuild.Session 释放时恢复失败的汇总；null 表示没失败。
        /// ProductBuildRunner 在 PlayerBuild 返回后读取，汇总成 BUILD-RESTORE（CLI exit 1）。
        /// </summary>
        internal static string LastRestoreProblem { get; private set; }

        /// <summary>N3：每次准备代码前清掉上一次的恢复结果，避免同一编辑器进程里的旧问题混进这次构建。</summary>
        internal static void ClearLastRestoreProblem() => LastRestoreProblem = null;

        /// <summary>
        /// 测试用：释放会话时按步骤名（cleanup/development/hybridclr）注入异常，模拟恢复失败（N3 失败注入）；
        /// 正常构建为 null。抛出的异常由 Dispose 收集进 RestoreProblem，不再让 using 变成 BUILD-EXCEPTION。
        /// </summary>
        internal static Action<string> RestoreFailureForTest;

        /// <summary>
        /// 测试/证据用：生成 entries 之后、写清单文件之前调用（参数是清单和要写进 Code 分组的文件）。
        /// 用来保存一次真实构建的清单/DLL/元数据字节做 entries 重算（证据）；正常构建为 null。
        /// </summary>
        internal static Action<CodeManifest, List<(string Path, string Key, byte[] Bytes)>> GeneratedForTest;

        /// <summary>
        /// 测试/证据用：写清单文件前改写清单（坏 entry、旧的无 entries 清单夹具）；改写后跳过生成器自检。
        /// 正常构建为 null，不影响生产路径。
        /// </summary>
        internal static Action<CodeManifest> ManifestForTest;

        /// <summary>
        /// 测试/证据用：写文件前改写某个 key 的字节（坏元数据夹具；entries 按改写后的字节生成，运行时 SHA 能过、元数据装载失败）。
        /// 正常构建为 null。
        /// </summary>
        internal static Func<string, byte[], byte[]> FileBytesForTest;

        public static bool IsIl2Cpp(BuildTarget target) =>
            PlayerSettings.GetScriptingBackend(BuildPipeline.GetBuildTargetGroup(target)) == ScriptingImplementation.IL2CPP;

        /// <summary>这个平台的代码能不能热更（IL2CPP + HybridCLR）。Windows 用 Mono，代码随包、不热更。</summary>
        public static bool IsCodeHotUpdatable(BuildTarget target) => IsIl2Cpp(target);

        /// <summary>
        /// 这次构建是否生成/加载热更代码：产品构建只看 plan.Product.Update == CodeAndResources；
        /// update=Resources/None 时即使平台是 IL2CPP，代码也随包（Code 清单 builtin=true，不生成 DLL/补充元数据）。
        /// 旧入口没有产品计划时保持原口径（IL2CPP 即热更）。
        /// </summary>
        internal static bool CodeHotUpdatableForBuild(BuildTarget target) =>
            BuildPlanScope.Current != null ? BuildPlanScope.Current.CodeHotUpdate : IsCodeHotUpdatable(target);

        /// <summary>BuildCheck/报告用：产品计划是否允许代码热更；plan 为空返回 null（调用方回退旧口径）。</summary>
        internal static bool? CodeHotUpdatableForPlan(BuildPlan plan)
        {
            if (plan?.Product == null) return null;
            return plan.Product.Update == BuildPlanScope.UpdateCodeAndResources;
        }

        /// <summary>清单 builtin：代码随包（Resources/None）为 true，CodeAndResources 为 false。plan 为空时沿用旧口径（非 IL2CPP）。</summary>
        internal static bool CodeBuiltinForPlan(BuildPlan plan, BuildTarget target)
        {
            bool? codeHot = CodeHotUpdatableForPlan(plan);
            return codeHot.HasValue ? !codeHot.Value : !IsIl2Cpp(target);
        }

        /// <summary>旧入口/Editor 兼容的热更名单（开发包带上只给开发包的）；产品构建不用它，走 BuildPlan.hotOrder。</summary>
        public static List<string> HotAssembliesFor(bool development) =>
            AssetConventions.HotAssemblies.Where(a => development || !a.DevOnly).Select(a => a.Name).ToList();

        /// <summary>
        /// 告诉运行时的 CodeLoader：Editor 里按 BuildPlan.hotOrder 的新顺序调 [GameInit]，和产品构建的代码清单一致
        /// 解析不出计划时回退旧名单；旧名单里计划漏掉的程序集补在后面，避免 Editor 漏调入口。
        /// 每次加载编辑器代码时设（关了域重载时进 Play 不重载，值留着）。
        /// </summary>
        [InitializeOnLoadMethod]
        static void TellCodeLoaderTheOrder()
        {
            BuildPlan plan = null;
            try
            {
                plan = ModuleResolver.ResolveEditorAll().Plan;
            }
            catch (Exception e)
            {
                Debug.LogWarning($"[Code] Editor 热更顺序读 BuildPlan 失败，回退旧名单：{e.Message}");
            }
            CodeLoader.EditorHotAssemblyOrder = EditorHotOrderFromPlan(plan);
        }

        /// <summary>
        /// Editor 热更顺序：计划里有 hotOrder 就按它（旧名单只补计划漏掉的程序集）；计划为空/解析失败才整份回退旧名单。
        /// 正反例直接调这个方法，不依赖 domain reload 的静态入口。
        /// </summary>
        internal static List<string> EditorHotOrderFromPlan(BuildPlan plan)
        {
            var order = new List<string>();
            if (plan?.HotUpdate?.HotOrder != null)
                order.AddRange(plan.HotUpdate.HotOrder.Select(entry => entry.Name));
            if (order.Count == 0) return HotAssembliesFor(true);
            foreach (string name in HotAssembliesFor(true))
                if (!order.Contains(name)) order.Add(name);
            return order;
        }

        // ---- 出包、完整构建 ----

        /// <summary>
        /// 出包、完整构建前准备代码。失败返回 null，原因在 problem。已经在准备好的状态里（出包时的完整构建）返回 null、problem 为 null。
        /// </summary>
        public static IDisposable BeginBuild(BuildTarget target, bool development, out string problem, out string report)
        {
            problem = null;
            report = null;
            ClearLastRestoreProblem();
            if (_active != null)
            {
                report = _active.Report;
                return null;
            }
            bool il2cpp = IsIl2Cpp(target);
            // 产品路径按 plan.update 决定代码热更，不再只看平台后端。
            bool codeHot = CodeHotUpdatableForBuild(target);
            if (codeHot && !il2cpp)
            {
                problem = $"产品计划要求代码热更（update=CodeAndResources），但 {target} 的 scripting backend 是 Mono；" +
                          "CodeAndResources 需要 IL2CPP（ModuleResolver 应已拦住，先检查产品配置）。";
                return null;
            }
            var session = new Session(target, development, codeHot);
            try
            {
                CleanLeftovers();
                if (codeHot && !new InstallerController().HasInstalledHybridCLR())
                {
                    problem = "HybridCLR 还没装：先跑菜单 HybridCLR/Installer...（要 git、联网；见 docs/manual.md 第 1 节「第一次在这台电脑上跑起来」）。";
                    session.Dispose();
                    return null;
                }
                // 产品构建取计划的 hotOrder（按开发包/正式包过 DevOnly）；旧入口回退 AssetConventions.HotAssemblies。
                var hot = BuildPlanScope.HotAssembliesForBuild(development);
                ApplySettings(target, development, hot, codeHot);
                var watch = System.Diagnostics.Stopwatch.StartNew();
                if (codeHot) PrebuildCommand.GenerateAll();
                else CompileDllCommand.CompileDll(target, development);

                // builtin=true：热更程序集在安装包里，CodeLoader 从已加载程序集里找，不再从 Code 组读 DLL。
                // Resources/None 的产品（包括 IL2CPP）都走这里；只有 CodeAndResources 才生成热更 DLL/补充元数据。
                var manifest = new CodeManifest { builtin = !codeHot, assemblies = hot.ToArray(), note = Note(target, development, codeHot) };
                var files = new List<(string Path, string Key, byte[] Bytes)>();
                var entries = new List<CodeManifest.Entry>();
                if (codeHot)
                {
                    manifest.metadata = MetadataFor(target).ToArray();
                    // 每个热更 DLL/元数据文件一条 entry；kind 由 metadata/assemblies 列表决定，不按 key 前缀猜。
                    foreach (string name in manifest.metadata)
                        AddCodeFile(files, entries, $"{GeneratedDir}/Aot/{name}.dll.bytes", CodeManifest.MetadataKey(name),
                            CodeManifest.KindMetadata, File.ReadAllBytes($"{SettingsUtil.GetAssembliesPostIl2CppStripDir(target)}/{name}.dll"));
                    foreach (string name in hot)
                        AddCodeFile(files, entries, $"{GeneratedDir}/{name}.dll.bytes", CodeManifest.AssemblyKey(name),
                            CodeManifest.KindAssembly, ReadCompiled(target, name));
                }
                manifest.entries = entries.ToArray();
                FinishManifest(manifest, files);
                files.Insert(0, ($"{GeneratedDir}/{ManifestFile}", FrameworkKeysCodeManifest, Encoding.UTF8.GetBytes(JsonUtility.ToJson(manifest, true))));
                session.Register(files);
                session.Manifest = manifest;
                session.Report = Describe(manifest, files, codeHot, watch.Elapsed.TotalSeconds);
                report = session.Report;
                _active = session;
                return session;
            }
            catch (Exception e)
            {
                problem = $"准备代码失败：{e}";
                session.Dispose();
                return null;
            }
        }

        /// <summary>完整构建成功后，在内容状态存档旁边存代码（archiveDir 是存档所在的文件夹）。没有在准备好的状态里时什么都不做。</summary>
        public static void Archive(string archiveDir)
        {
            if (_active == null) return;
            // 先写到旁边的临时文件夹、写完再整个换进来：写一半失败时旧代码存档原样还在，不会被删成一空。
            string dir = Path.Combine(archiveDir, ArchiveFolder);
            string temp = dir + ".tmp";
            string old = dir + ".old";
            if (Directory.Exists(temp)) Directory.Delete(temp, true);
            if (Directory.Exists(old)) Directory.Delete(old, true);
            Directory.CreateDirectory(temp);
            try
            {
                File.WriteAllText(Path.Combine(temp, ManifestFile), JsonUtility.ToJson(_active.Manifest, true));
                File.WriteAllText(Path.Combine(temp, HashesFile), FormatHashes(InPackageHashes(_active.Target, _active.Development, _active.CodeHot)));
                bool hadOld = Directory.Exists(dir);
                if (hadOld) Directory.Move(dir, old);
                try
                {
                    Directory.Move(temp, dir);
                }
                catch
                {
                    if (hadOld && !Directory.Exists(dir) && Directory.Exists(old)) Directory.Move(old, dir);
                    throw;
                }
                if (Directory.Exists(old)) Directory.Delete(old, true);
            }
            catch
            {
                if (Directory.Exists(temp)) Directory.Delete(temp, true);
                throw;
            }
            _active.ArchiveDir = dir;
            ArchiveStripped();
        }

        /// <summary>
        /// 出完包以后调（PlayerBuild）：用这次出包真正裁剪出来的随包 DLL 覆盖存档里的（HybridCLR 出包后把它们拷到 AssembliesPostIl2CppStrip；
        /// Generate/All 时那次临时构建裁剪出来的少几个，比如 .NET Standard 的转发程序集 netstandard，缺失元数据检查会误报）。
        /// </summary>
        public static void ArchiveStripped()
        {
            if (_active?.ArchiveDir == null || !_active.CodeHot || !IsIl2Cpp(_active.Target)) return;
            string zip = Path.Combine(_active.ArchiveDir, StrippedZip);
            string temp = zip + ".tmp";
            if (File.Exists(temp)) File.Delete(temp);
            try
            {
                ZipFile.CreateFromDirectory(SettingsUtil.GetAssembliesPostIl2CppStripDir(_active.Target), temp, System.IO.Compression.CompressionLevel.Optimal, false);
                if (File.Exists(zip)) File.Replace(temp, zip, null);
                else File.Move(temp, zip);
            }
            catch
            {
                if (File.Exists(temp)) File.Delete(temp);
                throw;
            }
        }

        /// <summary>
        /// 存档文件夹换了位置（完整构建的临时目录换成正式目录）以后，让后面的 ArchiveStripped 写到新位置。
        /// Archive 记的是 &lt;根&gt;/Code（不是根本身），所以这里按 &lt;from&gt;/Code 比；也兼容调用方直接传 &lt;from&gt;/Code。
        /// </summary>
        public static void RepointArchive(string from, string to)
        {
            if (_active?.ArchiveDir == null) return;
            _active.ArchiveDir = RepointedArchiveDir(_active.ArchiveDir, from, to);
        }

        /// <summary>
        /// RepointArchive 的计算（单独拆出来给正反例）：current 对上 &lt;from&gt;/Code（或直接是 &lt;from&gt;/Code）时返回 &lt;to&gt;/Code，
        /// 否则原样返回。回归场景：Archive 存的是 &lt;临时根&gt;/Code，只拿它和临时根比永远不相等，IL2CPP 出包的 stripped-aot.zip 会写回临时目录。
        /// </summary>
        internal static string RepointedArchiveDir(string current, string from, string to)
        {
            if (string.IsNullOrEmpty(current) || string.IsNullOrEmpty(from) || string.IsNullOrEmpty(to)) return current;
            string currentFull = Path.GetFullPath(current);
            string fromFull = Path.GetFullPath(from);
            bool pointsAtFrom = string.Equals(currentFull, Path.Combine(fromFull, ArchiveFolder), StringComparison.OrdinalIgnoreCase) ||
                                string.Equals(currentFull, fromFull, StringComparison.OrdinalIgnoreCase);
            return pointsAtFrom ? Path.Combine(to, ArchiveFolder) : current;
        }

        // ---- 热更构建 ----

        /// <summary>
        /// 热更构建前准备代码（archiveDir 是发版时的存档文件夹）。检查不过（随包代码变了、用到了被裁剪掉的随包函数、没有代码存档）返回 null，原因在 problem。
        /// </summary>
        public static IDisposable BeginContentUpdate(BuildTarget target, bool development, string archiveDir, out string problem, out string report)
        {
            problem = null;
            report = null;
            ClearLastRestoreProblem();
            string dir = Path.Combine(archiveDir, ArchiveFolder);
            if (!File.Exists(Path.Combine(dir, ManifestFile)) || !File.Exists(Path.Combine(dir, HashesFile)))
            {
                problem = $"存档旁边没有代码存档（{dir}，之前的完整构建）：查不了随包代码有没有变，先做一次完整构建（发新版本）。";
                return null;
            }
            var released = JsonUtility.FromJson<CodeManifest>(File.ReadAllText(Path.Combine(dir, ManifestFile)));
            bool il2cpp = IsIl2Cpp(target);
            // 产品路径按 plan.update 决定代码热更；Resources/None 即使在 IL2CPP 上也只换资源。
            bool codeHot = CodeHotUpdatableForBuild(target);
            if (codeHot && !il2cpp)
            {
                problem = $"产品计划要求代码热更（update=CodeAndResources），但 {target} 的 scripting backend 是 Mono；" +
                          "CodeAndResources 需要 IL2CPP（ModuleResolver 应已拦住，先检查产品配置）。";
                return null;
            }
            if (released.builtin != !codeHot)
            {
                problem = $"发版存档的代码口径和这次产品计划不一致（存档 builtin={released.builtin}，这次 " +
                          $"update={BuildPlanScope.Current?.Update ?? "旧入口"} 要求 builtin={!codeHot}）。" +
                          "热更能换的内容类型必须和发版时一致；要么改回发版时的 update，要么发新版本（完整构建、出包）。";
                return null;
            }
            var session = new Session(target, development, codeHot);
            try
            {
                CleanLeftovers();
                // 产品构建取计划的 hotOrder（按开发包/正式包过 DevOnly）；旧入口回退 AssetConventions.HotAssemblies。
                var hot = BuildPlanScope.HotAssembliesForBuild(development);
                ApplySettings(target, development, hot, codeHot);
                var watch = System.Diagnostics.Stopwatch.StartNew();
                CompileDllCommand.CompileDll(target, development);

                // 随包代码（Mono 平台是全部代码）和发版时比：热更只能换热更程序集。
                var changes = HashChanges(ParseHashes(File.ReadAllText(Path.Combine(dir, HashesFile))), InPackageHashes(target, development, codeHot));
                if (changes.Count > 0)
                {
                    problem = (codeHot
                                  ? "随包代码和发版时不一样（热更只能换热更程序集）"
                                  : $"代码和发版时不一样（update={BuildPlanScope.Current?.Update ?? "旧入口"}，代码随包、不热更）") +
                              "，要么还原，要么发新版本（完整构建、出包；新安装包上架以后，用 " + JunoFrameworkTools.MenuAppUpdate +
                              " 决定旧版本要不要强更，见 docs/manual.md 6.4 节「本地测试正式包 / 正式发布」）：\n- " + string.Join("\n- ", changes);
                    session.Dispose();
                    return null;
                }

                var manifest = new CodeManifest
                {
                    builtin = !codeHot,
                    assemblies = hot.ToArray(),
                    metadata = codeHot ? released.metadata ?? new string[0] : new string[0],
                    note = Note(target, development, codeHot),
                };
                var files = new List<(string Path, string Key, byte[] Bytes)>();
                var entries = new List<CodeManifest.Entry>();
                if (codeHot)
                {
                    string stripped = ExtractStripped(dir, target);
                    var missing = MissingMetadata(stripped, hot, target);
                    if (missing.Count > 0)
                    {
                        problem = "热更代码用到了安装包里没有的随包程序集、类型或函数（发版时被裁剪掉了，或者是发版之后才加的），" +
                                  "要么改热更代码不用它，要么发新版本：\n- " + string.Join("\n- ", missing);
                        session.Dispose();
                        return null;
                    }
                    // 补充元数据用发版时的字节；entries 按这次实际写进 Code 分组的字节生成（不沿用发版存档的旧 entries）。
                    foreach (string name in manifest.metadata)
                        AddCodeFile(files, entries, $"{GeneratedDir}/Aot/{name}.dll.bytes", CodeManifest.MetadataKey(name),
                            CodeManifest.KindMetadata, File.ReadAllBytes(Path.Combine(stripped, name + ".dll")));
                    foreach (string name in hot)
                        AddCodeFile(files, entries, $"{GeneratedDir}/{name}.dll.bytes", CodeManifest.AssemblyKey(name),
                            CodeManifest.KindAssembly, ReadCompiled(target, name));
                }
                manifest.entries = entries.ToArray();
                FinishManifest(manifest, files);
                files.Insert(0, ($"{GeneratedDir}/{ManifestFile}", FrameworkKeysCodeManifest, Encoding.UTF8.GetBytes(JsonUtility.ToJson(manifest, true))));
                session.Register(files);
                session.Manifest = manifest;
                session.Report = Describe(manifest, files, codeHot, watch.Elapsed.TotalSeconds) + (codeHot ? "（补充元数据用发版时的）" : "");
                report = session.Report;
                _active = session;
                return session;
            }
            catch (Exception e)
            {
                problem = $"准备代码失败：{e}";
                session.Dispose();
                return null;
            }
        }

        // ---- HybridCLR 的设置 ----

        static void ApplySettings(BuildTarget target, bool development, List<string> hot, bool codeHot)
        {
            var settings = HybridCLRSettings.Instance;
            settings.enable = codeHot;
            settings.useGlobalIl2cpp = false;
            settings.hotUpdateAssemblyDefinitions = hot.Select(FindAsmdef).ToArray();
            settings.hotUpdateAssemblies = new string[0];
            settings.preserveHotUpdateAssemblies = new string[0];
            settings.patchAOTAssemblies = BaselineMetadata;
            settings.outputAOTGenericReferenceFile = AotReferenceFile;
            HybridCLRSettings.Save();
            EditorUserBuildSettings.development = development; // HybridCLR 出包前查桥接代码的 Development 和这个勾选一致
        }

        static AssemblyDefinitionAsset FindAsmdef(string name)
        {
            foreach (string guid in AssetDatabase.FindAssets("t:AssemblyDefinitionAsset", new[] { "Assets/Scripts" }))
            {
                string path = AssetDatabase.GUIDToAssetPath(guid);
                if (Path.GetFileNameWithoutExtension(path) == name) return AssetDatabase.LoadAssetAtPath<AssemblyDefinitionAsset>(path);
            }
            throw new InvalidOperationException($"热更程序集 {name}（BuildPlan.hotOrder / 旧名单）没有对应的 asmdef（文件名要和程序集名一样）。");
        }

        /// <summary>补充元数据：固定带的 + HybridCLR 的 AOT 泛型清单里的，只取裁剪后确实有的。</summary>
        static List<string> MetadataFor(BuildTarget target)
        {
            var names = new List<string>(BaselineMetadata);
            string file = Path.GetFullPath(Path.Combine(Application.dataPath, AotReferenceFile));
            if (File.Exists(file))
            {
                bool inList = false;
                foreach (string line in File.ReadAllLines(file))
                {
                    if (line.Contains("{{ AOT assemblies")) inList = true;
                    else if (inList && line.Contains("}}")) break;
                    else if (inList)
                    {
                        int start = line.IndexOf('"'), end = line.LastIndexOf(".dll\"", StringComparison.Ordinal);
                        if (start >= 0 && end > start) names.Add(line.Substring(start + 1, end - start - 1));
                    }
                }
            }
            else Debug.LogWarning($"[Code] 没有找到 HybridCLR 的 AOT 泛型清单 {file}，补充元数据只带固定的 {string.Join(", ", BaselineMetadata)}。");
            string dir = SettingsUtil.GetAssembliesPostIl2CppStripDir(target);
            return names.Distinct().Where(n => File.Exists($"{dir}/{n}.dll")).OrderBy(n => n, StringComparer.Ordinal).ToList();
        }

        static byte[] ReadCompiled(BuildTarget target, string name)
        {
            string path = $"{SettingsUtil.GetHotUpdateDllsOutputDirByTarget(target)}/{name}.dll";
            if (!File.Exists(path)) throw new FileNotFoundException($"编译结果里没有热更程序集 {name}（{path}）。", path);
            return File.ReadAllBytes(path);
        }

        // ---- 随包代码的 hash ----

        /// <summary>
        /// 进安装包的、由脚本编译出来的程序集（IL2CPP：热更程序集以外的；Mono：全部）的内容指纹（SemanticHash）。预编译的 DLL（插件）不在里面。
        /// </summary>
        static Dictionary<string, string> InPackageHashes(BuildTarget target, bool development, bool codeHot)
        {
            var hot = new HashSet<string>(codeHot ? BuildPlanScope.HotAssembliesForBuild(development) : new List<string>());
            var result = new SortedDictionary<string, string>(StringComparer.Ordinal);
            foreach (string file in Directory.GetFiles(SettingsUtil.GetHotUpdateDllsOutputDirByTarget(target), "*.dll"))
            {
                string name = Path.GetFileNameWithoutExtension(file);
                if (hot.Contains(name)) continue;
                result[name] = SemanticHash(File.ReadAllBytes(file));
            }
            return new Dictionary<string, string>(result);
        }

        /// <summary>
        /// 程序集内容的指纹：引用的程序集、每个类型的名字、基类、接口、特性，字段、方法、属性、事件的签名和特性，方法体的 IL（操作数按名字），嵌入的资源。
        /// 不算调试信息：DLL 文件里嵌着 PDB 的 ID，只改注释、空行（行号变了）文件就会变，按文件算 hash 会把这种改动当成"代码变了"（实测过）。
        /// </summary>
        public static string SemanticHash(byte[] dll)
        {
            var module = dnlib.DotNet.ModuleDefMD.Load(dll);
            var sb = new StringBuilder();
            foreach (var reference in module.GetAssemblyRefs().OrderBy(r => r.FullName, StringComparer.Ordinal)) sb.Append("ref ").Append(reference.FullName).Append('\n');
            foreach (var resource in module.Resources.OrderBy(r => r.Name.String, StringComparer.Ordinal))
            {
                sb.Append("res ").Append(resource.Name).Append(' ');
                if (resource is dnlib.DotNet.EmbeddedResource embedded) sb.Append(Convert.ToBase64String(SHA256.Create().ComputeHash(embedded.CreateReader().ToArray())));
                sb.Append('\n');
            }
            AppendAttributes(sb, module.Assembly?.CustomAttributes);
            foreach (var type in module.GetTypes().OrderBy(t => t.FullName, StringComparer.Ordinal))
            {
                sb.Append("type ").Append(type.FullName).Append(' ').Append(type.Attributes).Append(" : ").Append(type.BaseType?.FullName).Append('\n');
                foreach (var iface in type.Interfaces.Select(i => i.Interface.FullName).OrderBy(n => n, StringComparer.Ordinal)) sb.Append(" impl ").Append(iface).Append('\n');
                AppendAttributes(sb, type.CustomAttributes);
                foreach (var field in type.Fields)
                {
                    sb.Append(" field ").Append(field.FullName).Append(' ').Append(field.Attributes).Append(' ').Append(field.Constant?.Value);
                    if (field.HasFieldRVA) sb.Append(" rva ").Append(Convert.ToBase64String(field.InitialValue ?? new byte[0]));
                    sb.Append('\n');
                    AppendAttributes(sb, field.CustomAttributes);
                }
                foreach (var method in type.Methods)
                {
                    sb.Append(" method ").Append(method.FullName).Append(' ').Append(method.Attributes).Append(' ').Append(method.ImplAttributes).Append('\n');
                    AppendAttributes(sb, method.CustomAttributes);
                    if (!method.HasBody) continue;
                    var body = method.Body;
                    var index = new Dictionary<dnlib.DotNet.Emit.Instruction, int>();
                    for (int i = 0; i < body.Instructions.Count; i++) index[body.Instructions[i]] = i;
                    sb.Append("  locals ").Append(string.Join(",", body.Variables.Select(v => v.Type?.FullName))).Append(" init ").Append(body.InitLocals).Append('\n');
                    foreach (var instruction in body.Instructions)
                    {
                        sb.Append("  ").Append(instruction.OpCode.Name).Append(' ');
                        switch (instruction.Operand)
                        {
                            case dnlib.DotNet.Emit.Instruction target:
                                sb.Append('@').Append(index.TryGetValue(target, out int t) ? t : -1);
                                break;
                            case dnlib.DotNet.Emit.Instruction[] targets:
                                sb.Append(string.Join(",", targets.Select(x => "@" + (index.TryGetValue(x, out int y) ? y : -1))));
                                break;
                            case dnlib.DotNet.Emit.Local local:
                                sb.Append('L').Append(local.Index);
                                break;
                            case dnlib.DotNet.Parameter parameter:
                                sb.Append('P').Append(parameter.Index);
                                break;
                            case null:
                                break;
                            default:
                                sb.Append(instruction.Operand);
                                break;
                        }
                        sb.Append('\n');
                    }
                    foreach (var handler in body.ExceptionHandlers)
                        sb.Append("  eh ").Append(handler.HandlerType).Append(' ').Append(Index(index, handler.TryStart)).Append('-').Append(Index(index, handler.TryEnd))
                            .Append(' ').Append(Index(index, handler.HandlerStart)).Append('-').Append(Index(index, handler.HandlerEnd)).Append(' ').Append(handler.CatchType?.FullName).Append('\n');
                }
                foreach (var property in type.Properties) sb.Append(" prop ").Append(property.FullName).Append('\n');
                foreach (var evt in type.Events) sb.Append(" event ").Append(evt.FullName).Append('\n');
            }
            using var sha = SHA256.Create();
            return BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(sb.ToString()))).Replace("-", "").ToLowerInvariant();
        }

        static int Index(Dictionary<dnlib.DotNet.Emit.Instruction, int> index, dnlib.DotNet.Emit.Instruction instruction) =>
            instruction != null && index.TryGetValue(instruction, out int i) ? i : -1;

        static void AppendAttributes(StringBuilder sb, dnlib.DotNet.CustomAttributeCollection attributes)
        {
            if (attributes == null) return;
            foreach (string text in attributes.Select(a => a.TypeFullName + "(" + string.Join(",", a.ConstructorArguments.Select(x => x.Value)) +
                                                            ";" + string.Join(",", a.NamedArguments.Select(x => x.Name + "=" + x.Value)) + ")")
                         .OrderBy(s => s, StringComparer.Ordinal))
                sb.Append("  attr ").Append(text).Append('\n');
        }

        static string FormatHashes(Dictionary<string, string> hashes) =>
            string.Join("\n", hashes.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => $"{p.Key} {p.Value}")) + "\n";

        static Dictionary<string, string> ParseHashes(string text)
        {
            var result = new Dictionary<string, string>();
            foreach (string line in text.Split('\n'))
            {
                var parts = line.Trim().Split(' ');
                if (parts.Length == 2) result[parts[0]] = parts[1];
            }
            return result;
        }

        static List<string> HashChanges(Dictionary<string, string> before, Dictionary<string, string> now)
        {
            var changes = new List<string>();
            foreach (var pair in now.OrderBy(p => p.Key, StringComparer.Ordinal))
            {
                if (!before.TryGetValue(pair.Key, out string old)) changes.Add($"{pair.Key}（新加的）");
                else if (old != pair.Value) changes.Add($"{pair.Key}（变了）");
            }
            foreach (string name in before.Keys.Where(n => !now.ContainsKey(n)).OrderBy(n => n, StringComparer.Ordinal)) changes.Add($"{name}（去掉了）");
            return changes;
        }

        // ---- 缺失元数据检查 ----

        static string ExtractStripped(string archiveDir, BuildTarget target)
        {
            string zip = Path.Combine(archiveDir, StrippedZip);
            if (!File.Exists(zip)) throw new FileNotFoundException($"代码存档里没有发版时裁剪后的随包 DLL（{zip}）。", zip);
            string dir = BuildPaths.Resolve($"Library/JunoFramework/CodeArchive/{target}");
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
            ZipFile.ExtractToDirectory(zip, dir);
            // 热更 DLL 按 .NET Standard 编译、引用 netstandard（转发到 mscorlib 等）。Generate/All 那次裁剪出来的没有它，缺失元数据检查会把每个热更程序集都报成
            // "Missing AOT Assembly: netstandard"：补上 Unity 自带的 IL2CPP 用的转发程序集，引用照样按转发到 mscorlib 等裁剪后的 DLL 里查。
            string netstandard = Path.Combine(dir, "netstandard.dll");
            string facade = Path.Combine(EditorApplication.applicationContentsPath, "MonoBleedingEdge/lib/mono/unityaot-linux/Facades/netstandard.dll");
            if (!File.Exists(netstandard) && File.Exists(facade)) File.Copy(facade, netstandard);
            return dir;
        }

        /// <summary>
        /// 编译器给每个程序集加的程序集级特性：裁剪后的 mscorlib 里没有它们，但运行时不用（不反射读程序集特性就不会去找），不算缺。
        /// </summary>
        static readonly HashSet<string> HarmlessMissingTypes = new HashSet<string>
        {
            "System.Runtime.CompilerServices.CompilationRelaxationsAttribute",
            "System.Runtime.CompilerServices.RuntimeCompatibilityAttribute",
            "System.Diagnostics.DebuggableAttribute",
            "System.Diagnostics.DebuggableAttribute/DebuggingModes",
            "System.Runtime.Versioning.TargetFrameworkAttribute",
        };

        /// <summary>
        /// 只在特性里出现的类型（特性本身、特性参数的枚举等），减去在代码里（字段、签名、方法体）也用到的。
        /// 裁剪掉了也不影响运行：只有反射读这个特性时才会去找它（CodeLoader 找 [GameInit] 时 HybridCLR 会跳过认不出的特性，真机上实测过）。
        /// </summary>
        static HashSet<string> AttributeTypes(dnlib.DotNet.ModuleDefMD module)
        {
            var inAttributes = new HashSet<string>();
            void Collect(dnlib.DotNet.CustomAttributeCollection attributes)
            {
                if (attributes == null) return;
                foreach (var attribute in attributes)
                {
                    if (attribute.AttributeType != null) inAttributes.Add(attribute.AttributeType.FullName);
                    foreach (var argument in attribute.ConstructorArguments) if (argument.Type != null) inAttributes.Add(argument.Type.FullName);
                    foreach (var argument in attribute.NamedArguments) if (argument.Type != null) inAttributes.Add(argument.Type.FullName);
                }
            }
            Collect(module.Assembly?.CustomAttributes);
            Collect(module.CustomAttributes);
            var inCode = new HashSet<string>();
            foreach (var type in module.GetTypes())
            {
                Collect(type.CustomAttributes);
                if (type.BaseType != null) inCode.Add(type.BaseType.FullName);
                foreach (var field in type.Fields)
                {
                    Collect(field.CustomAttributes);
                    inCode.Add(field.FieldType?.FullName ?? "");
                }
                foreach (var property in type.Properties) Collect(property.CustomAttributes);
                foreach (var evt in type.Events) Collect(evt.CustomAttributes);
                foreach (var method in type.Methods)
                {
                    Collect(method.CustomAttributes);
                    foreach (var parameter in method.ParamDefs) Collect(parameter.CustomAttributes);
                    if (method.ReturnType != null) inCode.Add(method.ReturnType.FullName);
                    foreach (var parameter in method.Parameters) inCode.Add(parameter.Type?.FullName ?? "");
                    if (!method.HasBody) continue;
                    foreach (var instruction in method.Body.Instructions)
                    {
                        if (instruction.Operand is dnlib.DotNet.ITypeDefOrRef t) inCode.Add(t.FullName);
                        else if (instruction.Operand is dnlib.DotNet.IMemberRef m && m.DeclaringType != null && !(m is dnlib.DotNet.MemberRef r && r.Name == ".ctor" && IsAttributeLike(r)))
                            inCode.Add(m.DeclaringType.FullName);
                    }
                }
            }
            inAttributes.ExceptWith(inCode);
            return inAttributes;
        }

        static bool IsAttributeLike(dnlib.DotNet.MemberRef ctor) => ctor.DeclaringType?.Name.EndsWith("Attribute", StringComparison.Ordinal) == true;

        /// <summary>
        /// 缺失元数据检查（照 HybridCLR 的 MissingMetadataChecker 写的，多了上面的例外）：热更代码引用的随包程序集、类型、字段、函数，在发版时裁剪后的随包 DLL 里要都有。
        /// 返回"程序集：缺的东西"，没有缺的返回空列表。
        /// </summary>
        static List<string> MissingMetadata(string strippedDir, List<string> hot, BuildTarget target)
        {
            var hotSet = new HashSet<string>(hot);
            var aot = new HashSet<string>(Directory.GetFiles(strippedDir, "*.dll").Select(Path.GetFileNameWithoutExtension).Where(n => !hotSet.Contains(n)));
            var cache = new HybridCLR.Editor.Meta.AssemblyCache(new HybridCLR.Editor.Meta.PathAssemblyResolver(strippedDir));
            // 热更 DLL 按 .NET Standard 编译，类型引用都指向 netstandard，再由它转发到 mscorlib 等。HybridCLR 的缓存加载 netstandard 时
            // 不会顺带加载转发的目标，先把所有裁剪后的随包 DLL 载进缓存，转发才解析得出来（否则连 System.Object 都报缺）。
            foreach (string assembly in aot.OrderBy(n => n, StringComparer.Ordinal)) cache.LoadModule(assembly, false);
            var missing = new List<string>();
            foreach (string name in hot)
            {
                var module = dnlib.DotNet.ModuleDefMD.Load(File.ReadAllBytes($"{SettingsUtil.GetHotUpdateDllsOutputDirByTarget(target)}/{name}.dll"), cache.ModCtx);
                foreach (var reference in module.GetAssemblyRefs())
                {
                    if (aot.Contains(reference.Name)) cache.LoadModule(reference.Name, true);
                    else if (!hotSet.Contains(reference.Name)) missing.Add($"{name}：程序集 {reference.Name}");
                }
                // 先加载完引用的随包程序集再读特性：读特性要解析枚举参数的类型，早了会解析失败（dnlib 会记住失败的结果）。
                var attributeOnly = AttributeTypes(module);
                foreach (var typeRef in module.GetTypeRefs())
                    if (aot.Contains(typeRef.DefinitionAssembly.Name) && !HarmlessMissingTypes.Contains(typeRef.FullName) && !attributeOnly.Contains(typeRef.FullName) &&
                        typeRef.ResolveTypeDef() == null)
                        missing.Add($"{name}：类型 {typeRef.FullName}");
                foreach (var memberRef in module.GetMemberRefs())
                {
                    var declaring = memberRef.DeclaringType;
                    if (declaring?.DefinitionAssembly == null || !aot.Contains(declaring.DefinitionAssembly.Name) || HarmlessMissingTypes.Contains(declaring.FullName) ||
                        attributeOnly.Contains(declaring.FullName)) continue;
                    if (memberRef.IsFieldRef && memberRef.ResolveFieldDef() == null)
                        missing.Add($"{name}：字段 {memberRef.FullName}");
                    else if (memberRef.IsMethodRef && memberRef.ResolveMethodDef() == null)
                    {
                        var element = declaring.ToTypeSig().ElementType;
                        if (element != dnlib.DotNet.ElementType.Array && element != dnlib.DotNet.ElementType.SZArray) missing.Add($"{name}：函数 {memberRef.FullName}");
                    }
                }
            }
            return missing;
        }

        // ---- 生成的文件和 Code 分组 ----

        const string FrameworkKeysCodeManifest = JunoFramework.Game.FrameworkKeys.Code_Manifest;

        /// <summary>清单里的说明：只写平台、包的种类和代码是否热更（不写时间：清单内容不变时热更构建不会把它打进补丁）。</summary>
        static string Note(BuildTarget target, bool development, bool codeHot) =>
            $"{target} {(development ? "development" : "release")} {(codeHot ? "code-hot" : "code-in-package")}";

        /// <summary>
        /// 加一个要写进 Code 分组的代码文件，并按同一份字节生成 entries 项（key/kind/bytes/sha256）。
        /// kind 由调用方按清单的 metadata/assemblies 列表给出，不按 key 的前缀猜。
        /// </summary>
        static void AddCodeFile(List<(string Path, string Key, byte[] Bytes)> files, List<CodeManifest.Entry> entries,
            string path, string key, string kind, byte[] bytes)
        {
            if (FileBytesForTest != null) bytes = FileBytesForTest(key, bytes);
            files.Add((path, key, bytes));
            entries.Add(new CodeManifest.Entry
            {
                key = key,
                kind = kind,
                bytes = bytes.LongLength,
                sha256 = CodeManifest.Sha256Hex(bytes),
            });
        }

        /// <summary>
        /// 写清单前的收尾：测试夹具可以改写清单（坏 entry / 旧清单）；正常构建必须通过 entries 完整性自检
        /// （缺失/重复/多余/空、kind 不符、bytes/sha 非法都在出包前失败），再交给证据钩子。
        /// </summary>
        static void FinishManifest(CodeManifest manifest, List<(string Path, string Key, byte[] Bytes)> files)
        {
            if (ManifestForTest != null)
            {
                ManifestForTest(manifest);
            }
            else
            {
                if (!CodeManifest.TryMapEntries(manifest, out Dictionary<string, CodeManifest.Entry> byKey, out string problem))
                    throw new InvalidOperationException("代码清单 entries 校验失败：" + problem);
                var keys = files.Select(file => file.Key).ToList();
                var contents = files.Select(file => file.Bytes).ToList();
                if (!CodeManifest.TryVerifyBytes(byKey, keys, contents, out problem))
                    throw new InvalidOperationException("代码清单 entries 和实际文件字节不一致：" + problem);
            }
            GeneratedForTest?.Invoke(manifest, files);
        }

        // ---- 构建检查 SIGN-CODE ----

        /// <summary>
        /// 构建检查 SIGN-CODE：Code 分组随包时明确按 builtin/安装包签名例外；远程 Code 组要求 provider 是
        /// VerifiedAssetBundleProvider；同时核对当前版本的代码存档清单 entries 完整（旧的无 entries 存档只提示，这次完整构建会重写）。
        /// 远程 Patch_Code 的签名索引/真机组合由远程代码路径后续接入；这里提供索引覆盖断言（CheckRemoteCodeIndexCoverage）供它们复用。
        /// </summary>
        public static BuildCheckOutcome CheckSignCode(BuildCheckContext context)
        {
            AddressableAssetSettings settings = context.Settings ?? AddressableAssetSettingsDefaultObject.Settings;
            if (settings == null) return BuildCheckOutcome.Failure("SIGN-CODE：找不到 Addressables 设置。");
            bool? planHot = CodeHotUpdatableForPlan(context.BuildPlan);
            bool codeHot = planHot ?? (context.Facts != null ? context.Facts.ScriptingBackend == "IL2CPP" : IsCodeHotUpdatable(context.Target));
            if (!codeHot)
                return BuildCheckOutcome.Success("SIGN-CODE：代码随包（builtin=true，安装包/OS 签名覆盖），" +
                                                 "不要求远程 Code 签名索引（随包例外）。");

            var problems = new List<string>();
            var notes = new List<string>();
            var code = settings.FindGroup(AssetConventions.CodeGroup);
            if (code == null) problems.Add($"找不到 {AssetConventions.CodeGroup} 分组。");
            else CheckSignCodeGroup(settings, code, problems, notes);
            var patchCode = settings.FindGroup(AssetConventions.PatchGroupPrefix + AssetConventions.CodeGroup);
            if (patchCode != null) CheckSignCodeGroup(settings, patchCode, problems, notes);
            CheckArchiveManifest(context, settings, codeHot, problems, notes);

            if (problems.Count > 0)
                return BuildCheckOutcome.Failure("SIGN-CODE：" + string.Join("；", problems));
            return BuildCheckOutcome.Success("SIGN-CODE：" + string.Join("；", notes));
        }

        static void CheckSignCodeGroup(AddressableAssetSettings settings, AddressableAssetGroup group,
            List<string> problems, List<string> notes)
        {
            var schema = group.GetSchema<BundledAssetGroupSchema>();
            if (schema == null)
            {
                problems.Add($"分组 {group.Name} 没有 BundledAssetGroupSchema。");
                return;
            }
            bool remote = IsRemoteGroup(settings, schema);
            Type expected = remote ? typeof(VerifiedAssetBundleProvider) : typeof(AssetBundleProvider);
            Type actual = schema.AssetBundleProviderType.Value;
            if (actual != expected)
                problems.Add($"分组 {group.Name} 的 provider 是 {actual?.Name ?? "(空)"}，应为 {expected.Name}" +
                             $"（{(remote ? "远程 verified" : "随包 pass-through")}）。");
            if (schema.ForceUniqueProvider)
                problems.Add($"分组 {group.Name} 开着 ForceUniqueProvider（必须关闭，否则 catalog 里的 provider id 会带分组 guid）。");
            if (remote)
                notes.Add($"分组 {group.Name} 是远程 Code 组：provider={typeof(VerifiedAssetBundleProvider).Name}，" +
                          "签名索引必须覆盖它的 Code bundle（kind=code）");
            else
                notes.Add($"分组 {group.Name} 随包（local，provider={typeof(AssetBundleProvider).Name}），安装包/OS 签名覆盖，不要求远程索引（随包例外）");
        }

        static bool IsRemoteGroup(AddressableAssetSettings settings, BundledAssetGroupSchema schema)
        {
            var remote = settings.profileSettings.GetProfileDataByName(AssetConventions.RemoteBuildPath);
            return schema != null && remote != null && schema.BuildPath.Id == remote.Id;
        }

        /// <summary>
        /// 当前版本的代码存档清单（ContentState/&lt;平台&gt;/&lt;profile&gt;/&lt;分发方式&gt;/&lt;版本&gt;/Code/Manifest.json）的 entries 完整性。
        /// 第一次完整构建（没有存档）和旧的无 entries 存档只提示：这次 CodeBuild 准备代码时会重新生成并自检；旧清单由运行时拒绝。
        /// </summary>
        static void CheckArchiveManifest(BuildCheckContext context, AddressableAssetSettings settings, bool codeHot,
            List<string> problems, List<string> notes)
        {
            string version = settings.PlayerBuildVersion;
            if (string.IsNullOrEmpty(version)) version = PlayerSettings.bundleVersion;
            string profile = context.Development ? AssetConventions.DevelopmentProfile : AssetConventions.ProductionProfile;
            // 产品构建按计划分发；独立检查没有产品计划时按当前平台在线产品解析（ProductDefaults，fail-closed）。
            AssetConventions.DistributionMode mode;
            if (context.Facts != null) mode = context.Facts.Distribution;
            else if (BuildPlanScope.Current != null) mode = BuildPlanScope.Current.Distribution;
            else if (!ProductDefaults.TryOnlineDistributionFor(context.Target, out mode, out string modeProblem))
            {
                problems.Add(modeProblem);
                return;
            }
            string path = BuildPaths.Resolve(
                $"{AddressablesBuild.ArchiveFolder(context.Target.ToString(), profile, mode)}/{version}/{ArchiveFolder}/{ManifestFile}");
            if (!File.Exists(path))
            {
                notes.Add("当前版本还没有代码存档（第一次完整构建）：entries 在 CodeBuild 准备代码时生成并校验");
                return;
            }
            CodeManifest archived;
            try
            {
                archived = JsonUtility.FromJson<CodeManifest>(File.ReadAllText(path));
            }
            catch (Exception e)
            {
                problems.Add($"读代码存档清单失败（{path}）：{e.Message}");
                return;
            }
            if (archived == null)
            {
                problems.Add($"代码存档清单解析为 null：{path}");
                return;
            }
            if (archived.builtin == codeHot)
            {
                problems.Add($"代码存档的 builtin={archived.builtin} 和这次构建的代码热更口径（codeHot={codeHot}）不一致：{path}");
                return;
            }
            if (archived.builtin)
            {
                notes.Add("代码存档是 builtin（代码随包）");
                return;
            }
            if (archived.entries == null || archived.entries.Length == 0)
            {
                notes.Add("代码存档是旧的无 entries 清单：这次完整构建会写新的 entries（旧的无 entries 远程 Code bundle 由运行时拒绝）");
                return;
            }
            if (!CodeManifest.TryMapEntries(archived, out _, out string problem))
                problems.Add($"代码存档清单的 entries 不完整（{path}）：{problem}");
            else
                notes.Add($"代码存档清单 entries {archived.entries.Length} 条与 assemblies/metadata 一致");
        }

        /// <summary>
        /// 远程 Code bundle 必须出现在签名索引 files[] 里且 kind=code（索引本身由运行时/CLI 验签；这里只做覆盖断言）。
        /// 本地 Code 路径不构建远程 Patch_Code；断言由正反例和远程代码路径使用。
        /// </summary>
        internal static bool CheckRemoteCodeIndexCoverage(ContentIndex index, IEnumerable<string> remoteCodeFiles, out string problem)
        {
            problem = null;
            if (index == null)
            {
                problem = "SIGN-CODE：没有已验证的签名索引。";
                return false;
            }
            var problems = new List<string>();
            foreach (string file in remoteCodeFiles ?? Enumerable.Empty<string>())
            {
                if (string.IsNullOrEmpty(file)) continue;
                if (!index.TryGetFile(file, out ContentFileRef entry))
                    problems.Add($"签名索引 files[] 没有远程 Code bundle '{file}'");
                else if (entry.Kind != ContentFileKind.Code)
                    problems.Add($"'{file}' 在签名索引里的 kind 是 {ContentFileKinds.ToContractString(entry.Kind)}，应为 code");
            }
            if (problems.Count == 0) return true;
            problem = "SIGN-CODE：远程 Code bundle 的签名索引覆盖不完整：\n- " + string.Join("\n- ", problems);
            return false;
        }

        /// <summary>远程 Code bundle 的文件名规则（和 Tools/content_sign.py 的 classify_file 一致：code_/code-/patch_code_）。</summary>
        internal static bool IsRemoteCodeBundleName(string name)
        {
            const string bundle = ".bundle";
            if (string.IsNullOrEmpty(name) || !name.EndsWith(bundle, StringComparison.OrdinalIgnoreCase)) return false;
            string stem = name.Substring(0, name.Length - bundle.Length);
            if (stem.StartsWith(AssetConventions.PatchGroupPrefix.ToLowerInvariant(), StringComparison.Ordinal))
                stem = stem.Substring(AssetConventions.PatchGroupPrefix.Length);
            return stem == "code" || stem.StartsWith("code_", StringComparison.Ordinal) ||
                   stem.StartsWith("code-", StringComparison.Ordinal);
        }

        static string Describe(CodeManifest manifest, List<(string Path, string Key, byte[] Bytes)> files, bool codeHot, double seconds)
        {
            long dlls = files.Where(f => f.Key.StartsWith(JunoFramework.Game.FrameworkKeys.CodePrefix + "Aot", StringComparison.Ordinal) == false && f.Key != FrameworkKeysCodeManifest).Sum(f => (long)f.Bytes.Length);
            long metadata = files.Where(f => f.Key.StartsWith(JunoFramework.Game.FrameworkKeys.CodePrefix + "Aot", StringComparison.Ordinal)).Sum(f => (long)f.Bytes.Length);
            return codeHot
                ? $"代码：热更 {manifest.assemblies.Length} 个程序集（{string.Join(", ", manifest.assemblies)}，{dlls / 1024} KB），" +
                  $"补充元数据 {manifest.metadata.Length} 个（{string.Join(", ", manifest.metadata)}，{metadata / 1024} KB），准备用了 {seconds:F0} 秒"
                : $"代码：随包（{string.Join(", ", manifest.assemblies)} 编进包里，不热更），准备用了 {seconds:F0} 秒";
        }

        /// <summary>上次构建中途出错留下的生成文件和 Code 分组里的条目，构建前清掉。</summary>
        public static void CleanLeftovers()
        {
            var settings = AddressableAssetSettingsDefaultObject.Settings;
            var group = settings.FindGroup(AssetConventions.CodeGroup);
            if (group != null)
                foreach (var entry in group.entries.ToList())
                    settings.RemoveAssetEntry(entry.guid, false);
            if (AssetDatabase.IsValidFolder(GeneratedDir)) AssetDatabase.DeleteAsset(GeneratedDir); // 工具自己的生成物
            if (group != null)
            {
                EditorUtility.SetDirty(group);
                AssetDatabase.SaveAssetIfDirty(group);
            }
        }

        static string DeterministicGuid(string assetPath)
        {
            using var md5 = MD5.Create();
            var hash = md5.ComputeHash(Encoding.UTF8.GetBytes("JunoFramework.Code/" + assetPath));
            return BitConverter.ToString(hash).Replace("-", "").ToLowerInvariant();
        }

        internal sealed class Session : IDisposable
        {
            public readonly BuildTarget Target;
            public readonly bool Development;
            public readonly bool CodeHot;
            readonly bool _previousDevelopment;
            readonly string _previousSettings;
            readonly List<string> _guids = new List<string>();
            bool _disposed;

            public CodeManifest Manifest;
            public string Report;
            public string ArchiveDir;

            /// <summary>
            /// N3：Dispose 恢复失败的原因（清理生成的代码文件 / Development 勾选 / HybridCLR 设置）；
            /// null 表示没改过或全部还原。Dispose 不再抛异常，由 ProductBuildRunner 汇总成 BUILD-RESTORE。
            /// </summary>
            public string RestoreProblem { get; private set; }

            public Session(BuildTarget target, bool development, bool codeHot)
            {
                Target = target;
                Development = development;
                CodeHot = codeHot;
                _previousDevelopment = EditorUserBuildSettings.development;
                _previousSettings = EditorJsonUtility.ToJson(HybridCLRSettings.Instance);
            }

            public void Register(List<(string Path, string Key, byte[] Bytes)> files)
            {
                foreach (var file in files)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(file.Path));
                    File.WriteAllBytes(file.Path, file.Bytes);
                    string guid = DeterministicGuid(file.Path);
                    File.WriteAllText(file.Path + ".meta",
                        $"fileFormatVersion: 2\nguid: {guid}\nTextScriptImporter:\n  externalObjects: {{}}\n  userData: \n  assetBundleName: \n  assetBundleVariant: \n");
                    _guids.Add(guid);
                }
                AssetDatabase.Refresh(ImportAssetOptions.ForceSynchronousImport);
                var settings = AddressableAssetSettingsDefaultObject.Settings;
                var group = settings.FindGroup(AssetConventions.CodeGroup) ?? throw new InvalidOperationException($"找不到 {AssetConventions.CodeGroup} 分组。");
                for (int i = 0; i < files.Count; i++)
                {
                    var entry = settings.CreateOrMoveEntry(_guids[i], group, false, false)
                                ?? throw new InvalidOperationException($"登记 {files[i].Path} 失败（没导入？）");
                    entry.address = files[i].Key;
                }
                EditorUtility.SetDirty(group);
                EditorUtility.SetDirty(settings);
            }

            public void Dispose()
            {
                if (_disposed) return;
                _disposed = true;
                if (_active == this) _active = null;
                var problems = new List<string>();
                // N3：每一步单独 try/catch，一个失败不跳过后面两步；异常不再从 using 逃出去（否则会被记成 BUILD-EXCEPTION）。
                void Step(string what, Action action)
                {
                    try
                    {
                        action();
                    }
                    catch (Exception e)
                    {
                        problems.Add($"{what}：{e.Message}");
                    }
                }
                Step("清理生成的代码文件", () =>
                {
                    RestoreFailureForTest?.Invoke("cleanup");
                    CleanLeftovers();
                });
                Step("Development 勾选", () =>
                {
                    RestoreFailureForTest?.Invoke("development");
                    EditorUserBuildSettings.development = _previousDevelopment;
                    if (EditorUserBuildSettings.development != _previousDevelopment)
                        problems.Add($"Development 勾选应为 {_previousDevelopment}，实际 {EditorUserBuildSettings.development}");
                });
                // HybridCLR 的设置（ProjectSettings/HybridCLRSettings.asset，进 git）还原成构建前的快照。
                // 原来恢复后又用旧的 AssetConventions.HotAssemblies 覆盖 hotUpdateAssemblyDefinitions，
                // 等于把旧热更顺序写回去，和 BuildPlan.hotOrder 不一致。快照是唯一来源，不再二次覆盖。
                Step("HybridCLR 设置", () =>
                {
                    RestoreFailureForTest?.Invoke("hybridclr");
                    EditorJsonUtility.FromJsonOverwrite(_previousSettings, HybridCLRSettings.Instance);
                    HybridCLRSettings.Save();
                    AssetDatabase.SaveAssets();
                });
                RestoreProblem = problems.Count == 0 ? null : string.Join("；", problems);
                LastRestoreProblem = RestoreProblem;
                if (RestoreProblem != null)
                    Debug.LogError($"[Code] 代码构建状态还原失败：{RestoreProblem}。检查 HybridCLR 设置、Development 勾选和生成的代码文件，不要带着临时值构建或提交。");
            }
        }
    }
}
