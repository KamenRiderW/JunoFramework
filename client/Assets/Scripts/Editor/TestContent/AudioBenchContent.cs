using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEditor.AddressableAssets;
using UnityEditor.AddressableAssets.Settings;
using UnityEngine;

namespace JunoFramework.EditorTools
{
    /// <summary>
    /// 生成、删除声音的测量资源：把样本声音按各种候选压缩设置各做一份，放进 Test 组，再写一份清单。
    /// "音频压缩规范"。做法：把样本按候选设置各生成一份副本，放进 Assets/Data/Test/AudioBench/&lt;样本&gt;/&lt;候选&gt;.&lt;扩展名&gt，
    /// 登记进 Test 组（key Test/AudioBench/&lt;样本&gt;/&lt;候选&gt;，每个资源一个包），另写一份清单 Test/AudioBench/Manifest（JSON），
    /// 开发包里的 AudioBenchmark（量）、AudioListenPanel（听）按清单读。导入设置按文件名套用候选（AudioImportRules 调 ApplyCandidate），
    /// 声音规矩不查、不生成 key 常量；不进 git（.gitignore），用完用菜单删除。生成或删除之后要重新做完整构建 / 出包。
    /// 样本：工程里的几个音效和合成音乐，加 TestOutput/AudioBench/samples/ 下下载的 CC0 素材（不进 git，样本与测量方法见 docs/decisions/audio-compression.md）。
    /// </summary>
    public static class AudioBenchContent
    {
        public const string ManifestPath = AssetConventions.AudioBenchFolder + "Manifest.json";
        public const string ManifestKey = AssetConventions.AudioBenchKeyPrefix + "Manifest";
        const string SamplesRoot = "TestOutput/AudioBench/samples/";

        /// <summary>样本的类别：决定单声道、默认的加载方式、要不要循环、测 CPU 时同时放几个。</summary>
        enum Category
        {
            Sfx,
            Voice,
            Ambience,
            Music,
            Seam,
        }

        sealed class Sample
        {
            public string Name;
            public Category Category;
            public string Source;
        }

        sealed class Candidate
        {
            public string Id;
            public string Label;
            public AudioCompressionFormat Format;
            public float Quality = 1f;
            public int Rate; // 0 = 原样
            public AudioClipLoadType? Load; // null = 类别默认
            public bool Listen = true;
        }

        static readonly Sample[] Samples =
        {
            new Sample { Name = "UiClick", Category = Category.Sfx, Source = "Assets/Audio/Sfx/Short/UiClick.ogg" },
            new Sample { Name = "Hit1", Category = Category.Sfx, Source = "Assets/Audio/Sfx/Short/Hit1.ogg" },
            new Sample { Name = "Shoot1", Category = Category.Sfx, Source = "Assets/Audio/Sfx/Short/Shoot1.ogg" },
            new Sample { Name = "Voice", Category = Category.Voice, Source = SamplesRoot + "voice/Female/mission_completed.ogg" },
            new Sample { Name = "Forest", Category = Category.Ambience, Source = SamplesRoot + "download/Forest_Ambience.mp3" },
            new Sample { Name = "Calm", Category = Category.Music, Source = SamplesRoot + "music/CinematicCalm.wav" },
            new Sample { Name = "Heist", Category = Category.Music, Source = SamplesRoot + "music/HeavyHeist.wav" },
            new Sample { Name = "MenuLoop", Category = Category.Seam, Source = "Assets/Audio/Music/MenuTheme.wav" },
        };

        /// <summary>听的候选（影响音质）：加载方式用类别默认的。从高到低排，第一个是原样。</summary>
        static readonly Candidate[] QualityCandidates =
        {
            new Candidate { Id = "Pcm", Label = "PCM (original)", Format = AudioCompressionFormat.PCM },
            new Candidate { Id = "Adpcm", Label = "ADPCM", Format = AudioCompressionFormat.ADPCM },
            new Candidate { Id = "Vorbis100", Label = "Vorbis 100", Format = AudioCompressionFormat.Vorbis, Quality = 1f },
            new Candidate { Id = "Vorbis70", Label = "Vorbis 70", Format = AudioCompressionFormat.Vorbis, Quality = 0.7f },
            new Candidate { Id = "Vorbis50", Label = "Vorbis 50", Format = AudioCompressionFormat.Vorbis, Quality = 0.5f },
            new Candidate { Id = "Vorbis30", Label = "Vorbis 30", Format = AudioCompressionFormat.Vorbis, Quality = 0.3f },
            new Candidate { Id = "AdpcmHz22050", Label = "ADPCM 22050Hz", Format = AudioCompressionFormat.ADPCM, Rate = 22050 },
            new Candidate { Id = "Vorbis70Hz22050", Label = "Vorbis 70 22050Hz", Format = AudioCompressionFormat.Vorbis, Quality = 0.7f, Rate = 22050 },
            new Candidate { Id = "Vorbis50Hz22050", Label = "Vorbis 50 22050Hz", Format = AudioCompressionFormat.Vorbis, Quality = 0.5f, Rate = 22050 },
            new Candidate { Id = "Vorbis30Hz22050", Label = "Vorbis 30 22050Hz", Format = AudioCompressionFormat.Vorbis, Quality = 0.3f, Rate = 22050 },
        };

        /// <summary>只量不听的（加载方式）：短声音（音效、语音）。</summary>
        static readonly Candidate[] ShortLoadCandidates =
        {
            new Candidate { Id = "Vorbis70Compressed", Label = "Vorbis 70, compressed in memory", Format = AudioCompressionFormat.Vorbis, Quality = 0.7f, Load = AudioClipLoadType.CompressedInMemory, Listen = false },
            new Candidate { Id = "AdpcmCompressed", Label = "ADPCM, compressed in memory", Format = AudioCompressionFormat.ADPCM, Load = AudioClipLoadType.CompressedInMemory, Listen = false },
        };

        /// <summary>只量不听的：长声音（环境声、音乐）。加载时解压是现在长声音误放进 Sfx/ 时的样子。</summary>
        static readonly Candidate[] LongLoadCandidates =
        {
            new Candidate { Id = "Vorbis50Decompress", Label = "Vorbis 50, decompress on load", Format = AudioCompressionFormat.Vorbis, Quality = 0.5f, Load = AudioClipLoadType.DecompressOnLoad, Listen = false },
            new Candidate { Id = "Vorbis50Streaming", Label = "Vorbis 50, streaming", Format = AudioCompressionFormat.Vorbis, Quality = 0.5f, Load = AudioClipLoadType.Streaming, Listen = false },
        };

        /// <summary>循环接缝（WebGL 的 AAC）：只听几档。</summary>
        static readonly string[] SeamCandidateIds = { "Pcm", "Vorbis70", "Vorbis50", "Vorbis30" };

        static IEnumerable<Candidate> CandidatesFor(Category category)
        {
            switch (category)
            {
                case Category.Sfx:
                case Category.Voice:
                    return QualityCandidates.Concat(ShortLoadCandidates);
                case Category.Ambience:
                case Category.Music:
                    return QualityCandidates.Concat(LongLoadCandidates);
                default:
                    return QualityCandidates.Where(c => SeamCandidateIds.Contains(c.Id));
            }
        }

        static bool Mono(Category c) => c == Category.Sfx || c == Category.Voice;
        static AudioClipLoadType DefaultLoad(Category c) => c == Category.Sfx || c == Category.Voice ? AudioClipLoadType.DecompressOnLoad : AudioClipLoadType.CompressedInMemory;
        static bool Background(Category c) => c == Category.Music || c == Category.Seam;
        static bool Loop(Category c) => c == Category.Ambience || c == Category.Music || c == Category.Seam;

        /// <summary>测 CPU 时同时放几个：音效到声音源上限（16），语音 4，环境声和音乐 2（换音乐时两首交叉），接缝 1。</summary>
        static int Voices(Category c) => c == Category.Sfx ? 16 : c == Category.Voice ? 4 : c == Category.Seam ? 1 : 2;

        static string FolderOf(Sample s) => AssetConventions.AudioBenchFolder + s.Name + "/";
        static string PathOf(Sample s, Candidate c) => FolderOf(s) + c.Id + Path.GetExtension(s.Source).ToLowerInvariant();
        static string KeyOf(Sample s, Candidate c) => AssetConventions.AudioBenchKeyPrefix + s.Name + "/" + c.Id;

        /// <summary>
        /// 这个工具生成的文件：清单，和已知样本文件夹里、扩展名和样本一样的东西（旧候选也算）。
        /// 样本文件夹里的别的文件、不是样本名的文件夹都不算，清理时不碰。
        /// </summary>
        static List<string> ToolFiles()
        {
            var result = new List<string>();
            if (File.Exists(BuildPaths.Resolve(ManifestPath))) result.Add(ManifestPath);
            string root = AssetConventions.AudioBenchFolder.TrimEnd('/');
            if (!AssetDatabase.IsValidFolder(root)) return result;
            foreach (string guid in AssetDatabase.FindAssets("", new[] { root }))
            {
                string path = AssetDatabase.GUIDToAssetPath(guid);
                if (string.IsNullOrEmpty(path) || path == ManifestPath || AssetDatabase.IsValidFolder(path)) continue;
                if (TryFindSampleFile(path, out _)) result.Add(path);
            }
            return result;
        }

        static bool TryFindSampleFile(string path, out Sample sample)
        {
            sample = null;
            if (path == null || !path.StartsWith(AssetConventions.AudioBenchFolder, StringComparison.Ordinal)) return false;
            var parts = path.Substring(AssetConventions.AudioBenchFolder.Length).Split('/');
            if (parts.Length != 2) return false;
            sample = Samples.FirstOrDefault(s => s.Name == parts[0]);
            if (sample == null) return false;
            string name = Path.GetFileNameWithoutExtension(parts[1]);
            return name.Length > 0 && parts[1].EndsWith(Path.GetExtension(sample.Source), StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>去掉这个工具的 Addressables 条目里、不在 keep 里的（上次生成留下的旧候选/孤儿条目）。返回去掉了几个。</summary>
        static int RemoveEntries(AddressableAssetSettings settings, HashSet<string> keep, List<string> problems)
        {
            int removed = 0;
            foreach (var entry in settings.groups.SelectMany(g => g.entries).ToList())
            {
                if (entry.address == null || !entry.address.StartsWith(AssetConventions.AudioBenchKeyPrefix, StringComparison.Ordinal)) continue;
                if (keep.Contains(entry.address)) continue;
                if (settings.RemoveAssetEntry(entry.guid, false)) removed++;
                else problems.Add($"去不掉 Addressables 条目 {entry.address}（{entry.AssetPath}）");
            }
            return removed;
        }

        static void RemoveEmptyFolders()
        {
            string root = AssetConventions.AudioBenchFolder.TrimEnd('/');
            if (!AssetDatabase.IsValidFolder(root)) return;
            string rootFull = BuildPaths.Resolve(root);
            foreach (string dir in Directory.GetDirectories(rootFull))
                if (Directory.GetFileSystemEntries(dir).Length == 0)
                {
                    Directory.Delete(dir);
                    if (File.Exists(dir + ".meta")) File.Delete(dir + ".meta");
                }
            if (Directory.GetFileSystemEntries(rootFull).Length == 0)
            {
                Directory.Delete(rootFull);
                string rootMeta = BuildPaths.Resolve(root + ".meta");
                if (File.Exists(rootMeta)) File.Delete(rootMeta);
            }
        }

        // ---- 导入设置（AudioImportRules 调） ----

        /// <summary>按路径里的样本名、候选名设好导入器（不认识的路径不动）。</summary>
        public static void ApplyCandidate(AudioImporter importer, string assetPath)
        {
            if (!TryFind(assetPath, out var sample, out var candidate)) return;
            importer.forceToMono = Mono(sample.Category);
            importer.loadInBackground = Background(sample.Category);
            importer.ambisonic = false;
            var settings = importer.defaultSampleSettings;
            settings.loadType = candidate.Load ?? DefaultLoad(sample.Category);
            settings.compressionFormat = candidate.Format;
            settings.quality = candidate.Quality;
            settings.sampleRateSetting = candidate.Rate > 0 ? AudioSampleRateSetting.OverrideSampleRate : AudioSampleRateSetting.PreserveSampleRate;
            if (candidate.Rate > 0) settings.sampleRateOverride = (uint)candidate.Rate;
            settings.preloadAudioData = true;
            importer.defaultSampleSettings = settings;
            foreach (string platform in AssetConventions.AudioPlatforms)
                if (importer.ContainsSampleSettingsOverride(platform)) importer.ClearSampleSettingOverride(platform);
        }

        static bool TryFind(string assetPath, out Sample sample, out Candidate candidate)
        {
            sample = null;
            candidate = null;
            if (!AssetConventions.IsAudioBenchFile(assetPath)) return false;
            var parts = assetPath.Substring(AssetConventions.AudioBenchFolder.Length).Split('/');
            if (parts.Length != 2) return false;
            sample = Samples.FirstOrDefault(s => s.Name == parts[0]);
            string id = Path.GetFileNameWithoutExtension(parts[1]);
            candidate = sample == null ? null : CandidatesFor(sample.Category).FirstOrDefault(c => c.Id == id);
            return candidate != null;
        }

        // ---- 生成、删除 ----

        public static bool Exists => File.Exists(BuildPaths.Resolve(ManifestPath));

        /// <summary>菜单"自检工具/创建声音测量资源"。样本缺了就中止并列出来。</summary>
        public static void Create()
        {
            var missing = Samples.Where(s => !File.Exists(BuildPaths.Resolve(s.Source))).Select(s => $"{s.Name}：{s.Source}").ToList();
            if (missing.Count > 0)
            {
                Debug.LogError("[AudioBench] 生成中止：缺样本（下载的样本放在 " + SamplesRoot + "，样本与测量方法见 docs/decisions/audio-compression.md）：\n- " + string.Join("\n- ", missing));
                return;
            }
            var settings = AddressableAssetSettingsDefaultObject.Settings;
            if (settings == null)
            {
                Debug.LogError("[AudioBench] 生成中止：没有 Addressables 设置。");
                return;
            }
            var group = settings.FindGroup(AssetConventions.TestGroup);
            if (group == null)
            {
                Debug.LogError($"[AudioBench] 生成中止：找不到 Addressables 的 {AssetConventions.TestGroup} 分组（docs/modules/assets-and-hot-update.md）。");
                return;
            }
            var watch = System.Diagnostics.Stopwatch.StartNew();
            var paths = new List<string>();
            AssetDatabase.StartAssetEditing();
            try
            {
                foreach (var sample in Samples)
                {
                    Directory.CreateDirectory(BuildPaths.Resolve(FolderOf(sample)));
                    foreach (var candidate in CandidatesFor(sample.Category))
                    {
                        string path = PathOf(sample, candidate);
                        string fullPath = BuildPaths.Resolve(path);
                        string sourcePath = BuildPaths.Resolve(sample.Source);
                        if (!File.Exists(fullPath) || new FileInfo(fullPath).Length != new FileInfo(sourcePath).Length) File.Copy(sourcePath, fullPath, true);
                        paths.Add(path);
                    }
                }
            }
            finally
            {
                AssetDatabase.StopAssetEditing();
            }
            AssetDatabase.Refresh(ImportAssetOptions.ForceSynchronousImport);

            // 上次生成留下的旧候选（样本名/扩展名对得上、这次候选里没有的）连条目一起清掉。
            var expected = new HashSet<string>(StringComparer.Ordinal);
            var expectedKeys = new HashSet<string>(StringComparer.Ordinal) { ManifestKey };
            foreach (var sample in Samples)
                foreach (var candidate in CandidatesFor(sample.Category))
                {
                    expected.Add(PathOf(sample, candidate));
                    expectedKeys.Add(KeyOf(sample, candidate));
                }
            var problems = new List<string>();
            int staleEntries = RemoveEntries(settings, expectedKeys, problems);
            int staleFiles = 0;
            foreach (string path in ToolFiles().Where(p => p != ManifestPath && !expected.Contains(p)).ToList())
            {
                string staleGuid = AssetDatabase.AssetPathToGUID(path);
                if (!string.IsNullOrEmpty(staleGuid) && settings.FindAssetEntry(staleGuid) != null)
                {
                    problems.Add($"旧文件 {path} 的 Addressables 条目去不掉，文件先留着");
                    continue;
                }
                try
                {
                    File.Delete(BuildPaths.Resolve(path));
                    string metaPath = BuildPaths.Resolve(path + ".meta");
                    if (File.Exists(metaPath)) File.Delete(metaPath); // 资产删了要连 .meta 一起删，不然 Refresh 后留下指向空文件的 .meta
                    staleFiles++;
                }
                catch (Exception e)
                {
                    problems.Add($"删不掉旧文件 {path}：{e.Message}");
                }
            }
            RemoveEmptyFolders();

            // 已经导入过的文件（上次生成留下的）按现在的候选再设一次。
            foreach (string path in paths)
                if (AssetImporter.GetAtPath(path) is AudioImporter importer && NeedsReapply(importer, path)) importer.SaveAndReimport();

            var manifest = new Manifest();
            foreach (var sample in Samples)
            {
                int order = 0;
                foreach (var candidate in CandidatesFor(sample.Category))
                {
                    string path = PathOf(sample, candidate);
                    var entry = settings.CreateOrMoveEntry(AssetDatabase.AssetPathToGUID(path), group, false, false);
                    if (entry == null)
                    {
                        problems.Add($"建不出 {path} 的 Addressables 条目");
                        continue;
                    }
                    entry.address = KeyOf(sample, candidate);
                    var clip = AssetDatabase.LoadAssetAtPath<AudioClip>(path);
                    manifest.entries.Add(new ManifestEntry
                    {
                        key = KeyOf(sample, candidate),
                        sample = sample.Name,
                        category = sample.Category.ToString(),
                        candidate = candidate.Id,
                        label = candidate.Label,
                        settings = Describe(sample, candidate),
                        listen = candidate.Listen,
                        loop = Loop(sample.Category),
                        voices = Voices(sample.Category),
                        order = order++,
                        seconds = clip != null ? clip.length : 0f,
                    });
                }
            }
            File.WriteAllText(BuildPaths.Resolve(ManifestPath), JsonUtility.ToJson(manifest, true));
            AssetDatabase.ImportAsset(ManifestPath, ImportAssetOptions.ForceSynchronousImport);
            var manifestEntry = settings.CreateOrMoveEntry(AssetDatabase.AssetPathToGUID(ManifestPath), group, false, false);
            if (manifestEntry == null) problems.Add($"建不出清单 {ManifestKey} 的 Addressables 条目");
            else manifestEntry.address = ManifestKey;
            settings.SetDirty(UnityEditor.AddressableAssets.Settings.AddressableAssetSettings.ModificationEvent.BatchModification, null, true, true);
            AssetDatabase.SaveAssets();
            Debug.Log($"[AudioBench] 已生成 {manifest.entries.Count} 个测量资源（{Samples.Length} 个样本，{watch.Elapsed.TotalSeconds:F0} 秒），在 {AssetConventions.AudioBenchFolder}，" +
                      $"Test 组、清单 {ManifestKey}。" +
                      (staleEntries > 0 || staleFiles > 0 ? $"清掉了上次留下的 {staleEntries} 个 Addressables 条目、{staleFiles} 个旧候选文件。" : "") +
                      $"重新出开发包后用开发者面板的 \"Audio Benchmark\"、\"Audio Listen\"；用完用菜单 {JunoFrameworkTools.MenuRemoveAudioBench} 删除。");
            if (problems.Count > 0) Debug.LogError("[AudioBench] 生成时有没处理好的地方：\n- " + string.Join("\n- ", problems));
        }

        static bool NeedsReapply(AudioImporter importer, string path)
        {
            if (!TryFind(path, out var sample, out var candidate)) return false;
            // 和 ApplyCandidate 写的是同一组：少比一项，候选只改那一项时就不会重新导入、量到的是旧设置
            var s = importer.defaultSampleSettings;
            return importer.forceToMono != Mono(sample.Category) || importer.loadInBackground != Background(sample.Category) || importer.ambisonic
                   || s.loadType != (candidate.Load ?? DefaultLoad(sample.Category))
                   || s.compressionFormat != candidate.Format || !Mathf.Approximately(s.quality, candidate.Quality)
                   || s.sampleRateSetting != (candidate.Rate > 0 ? AudioSampleRateSetting.OverrideSampleRate : AudioSampleRateSetting.PreserveSampleRate)
                   || (candidate.Rate > 0 && s.sampleRateOverride != (uint)candidate.Rate)
                   || !s.preloadAudioData
                   || AssetConventions.AudioPlatforms.Any(importer.ContainsSampleSettingsOverride);
        }

        static string Describe(Sample sample, Candidate c) =>
            $"{c.Format}{(c.Format == AudioCompressionFormat.Vorbis ? $" q{c.Quality * 100:0}" : "")}, {(c.Rate > 0 ? c.Rate + " Hz" : "original rate")}, " +
            $"{(Mono(sample.Category) ? "mono" : "original channels")}, {c.Load ?? DefaultLoad(sample.Category)}{(Background(sample.Category) ? ", background" : "")}";

        /// <summary>
        /// 菜单"自检工具/删除声音测量资源"：删掉这个工具生成的清单、候选文件和它们的 Addressables 条目。
        /// 只删工具生成的东西（样本文件夹里的别的文件不碰）；条目去不掉的文件先留着，日志写实际删了多少。
        /// </summary>
        public static void Remove()
        {
            var settings = AddressableAssetSettingsDefaultObject.Settings;
            if (settings == null)
            {
                Debug.LogError("[AudioBench] 删除中止：没有 Addressables 设置，先确认条目能去掉再删文件。");
                return;
            }
            var problems = new List<string>();
            var files = ToolFiles();
            if (files.Count == 0)
            {
                Debug.Log($"[AudioBench] 没有找到这个工具生成的声音测量资源（{AssetConventions.AudioBenchFolder}），不用删。");
                return;
            }

            int entries = 0;
            foreach (var entry in settings.groups.SelectMany(g => g.entries).ToList())
            {
                if (entry.address == null || !entry.address.StartsWith(AssetConventions.AudioBenchKeyPrefix, StringComparison.Ordinal)) continue;
                if (settings.RemoveAssetEntry(entry.guid, false)) entries++;
                else problems.Add($"去不掉 Addressables 条目 {entry.address}（{entry.AssetPath}）");
            }
            settings.SetDirty(UnityEditor.AddressableAssets.Settings.AddressableAssetSettings.ModificationEvent.BatchModification, null, true, true);
            AssetDatabase.SaveAssets();

            int deleted = 0;
            foreach (string path in files)
            {
                string guid = AssetDatabase.AssetPathToGUID(path);
                if (!string.IsNullOrEmpty(guid) && settings.FindAssetEntry(guid) != null)
                {
                    problems.Add($"条目去不掉，文件先留着：{path}");
                    continue;
                }
                try
                {
                    File.Delete(BuildPaths.Resolve(path));
                    string metaPath = BuildPaths.Resolve(path + ".meta");
                    if (File.Exists(metaPath)) File.Delete(metaPath); // 同上：不留指向空文件的 .meta
                    deleted++;
                }
                catch (Exception e)
                {
                    problems.Add($"删不掉 {path}：{e.Message}");
                }
            }
            RemoveEmptyFolders();
            AssetDatabase.Refresh();

            string root = AssetConventions.AudioBenchFolder.TrimEnd('/');
            string rootFull = BuildPaths.Resolve(root);
            bool leftovers = Directory.Exists(rootFull) && Directory.GetFiles(rootFull, "*", SearchOption.AllDirectories).Length > 0;
            string message = $"[AudioBench] 已删除声音测量资源：{entries} 个 Addressables 条目、{deleted} 个工具生成的文件。" +
                             (leftovers ? $" {AssetConventions.AudioBenchFolder} 里还有不是这个工具生成的文件，保留着（清单已删，它们不会再被当成测量资源）。" : "") +
                             "记得重新做完整构建 / 出包。";
            if (problems.Count == 0) Debug.Log(message);
            else Debug.LogError(message + "\n有没删掉的：\n- " + string.Join("\n- ", problems));
        }

        // ---- 清单（和 JunoFramework.Tests 里的 AudioBenchManifest 同一个格式） ----

        [Serializable]
        sealed class Manifest
        {
            public List<ManifestEntry> entries = new List<ManifestEntry>();
        }

        [Serializable]
        sealed class ManifestEntry
        {
            public string key;
            public string sample;
            public string category;
            public string candidate;
            public string label;
            public string settings;
            public bool listen;
            public bool loop;
            public int voices;
            public int order;
            public float seconds;
        }
    }
}
