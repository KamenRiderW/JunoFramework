using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEngine;

namespace JunoFramework.EditorTools
{
    /// <summary>
    /// 声音文件导入时自动按规定设好导入设置，手动改了下次导入会改回来。
    /// docs/modules/audio.md。Assets/Audio/ 下 Sfx/Short/、Sfx/Long/、Ambience/、Music/ 四个文件夹里的声音文件导入时
    /// 自动按 AssetConventions.AudioFormats 设好（单声道、加载方式、压缩、后台加载），去掉平台覆盖——不用手动设，手动改了下次导入会改回来。
    /// 出包前由声音规矩（AudioRules）再查一遍；菜单 JunoFramework/资源/整理声音导入设置 把不对的重新导入。
    /// </summary>
    public sealed class AudioImportRules : AssetPostprocessor
    {
        void OnPreprocessAudio()
        {
            // 声音的测量资源：按文件名里的候选设好，不按 AudioFormats。
            if (AssetConventions.IsAudioBenchFile(assetPath))
            {
                AudioBenchContent.ApplyCandidate((AudioImporter)assetImporter, assetPath);
                return;
            }
            var format = AssetConventions.AudioFormatFor(assetPath);
            if (format == null) return;
            Apply((AudioImporter)assetImporter, format.Value);
        }

        /// <summary>把导入器设成这一套（改了返回 true）。</summary>
        public static bool Apply(AudioImporter importer, AssetConventions.AudioFormat format)
        {
            bool changed = false;
            if (importer.forceToMono != format.ForceToMono)
            {
                importer.forceToMono = format.ForceToMono;
                changed = true;
            }
            if (importer.loadInBackground != format.LoadInBackground)
            {
                importer.loadInBackground = format.LoadInBackground;
                changed = true;
            }
            if (importer.ambisonic)
            {
                importer.ambisonic = false;
                changed = true;
            }
            var settings = importer.defaultSampleSettings;
            if (!Matches(settings, format))
            {
                settings.loadType = format.LoadType;
                settings.compressionFormat = format.Compression;
                settings.quality = format.Quality;
                settings.sampleRateSetting = AudioSampleRateSetting.PreserveSampleRate;
                settings.preloadAudioData = true;
                importer.defaultSampleSettings = settings;
                changed = true;
            }
            foreach (string platform in AssetConventions.AudioPlatforms)
            {
                if (!importer.ContainsSampleSettingsOverride(platform)) continue;
                importer.ClearSampleSettingOverride(platform);
                changed = true;
            }
            return changed;
        }

        /// <summary>这个声音文件的导入设置问题（没问题返回 null）：不在 Sfx/Short/、Sfx/Long/、Ambience/、Music/ 下，或者设置和 AudioFormats 不一致（查的和 Apply 设的是同一组）。</summary>
        public static string Problem(string assetPath)
        {
            var format = AssetConventions.AudioFormatFor(assetPath);
            if (format == null)
            {
                // 根内和根外要分开说：根内没声明文件夹时，去 Assets/Audio/ 下找是错的。
                var manifest = SourceManifests.ForAsset(assetPath);
                if (manifest != null)
                    return $"在内容根 {manifest.Root} 里，但 source-manifest 没声明对应的声音文件夹" +
                           "（在 manifest 的 audioFolders 里声明 Audio/Sfx/Short、Audio/Sfx/Long、Audio/Ambience 或 Audio/Music，" +
                           "声音放进根内对应目录；导入设置自动套用）";
                return $"不在 {AssetConventions.SfxShortFolder}、{AssetConventions.SfxLongFolder}、{AssetConventions.AmbienceFolder}、{AssetConventions.MusicFolder} 下" +
                       "（声音文件按用途和时长放进这几个文件夹，导入设置自动套用；直接放在 Sfx/ 下的不行）";
            }
            var importer = AssetImporter.GetAtPath(assetPath) as AudioImporter;
            if (importer == null) return "不是声音文件";
            var problems = new List<string>();
            var clip = AssetDatabase.LoadAssetAtPath<AudioClip>(assetPath);
            string duration = clip != null ? AssetConventions.AudioDurationProblem(assetPath, clip.length) : null;
            if (duration != null) problems.Add(duration);
            var f = format.Value;
            if (importer.forceToMono != f.ForceToMono) problems.Add($"Force To Mono 是 {importer.forceToMono}，要是 {f.ForceToMono}");
            if (importer.loadInBackground != f.LoadInBackground) problems.Add($"Load In Background 是 {importer.loadInBackground}，要是 {f.LoadInBackground}");
            // Apply 会把 Ambisonic 关掉（这些声音都是普通的单声道/立体声）：检查要查同一组，不然 Apply 改了的东西 Problem 认不出来。
            if (importer.ambisonic) problems.Add("Ambisonic 勾上了，要去掉（导入时 Apply 会关掉）");
            var s = importer.defaultSampleSettings;
            if (s.loadType != f.LoadType) problems.Add($"Load Type 是 {s.loadType}，要是 {f.LoadType}");
            if (s.compressionFormat != f.Compression) problems.Add($"压缩是 {s.compressionFormat}，要是 {f.Compression}");
            if (!Mathf.Approximately(s.quality, f.Quality)) problems.Add($"质量是 {s.quality:P0}，要是 {f.Quality:P0}");
            if (s.sampleRateSetting != AudioSampleRateSetting.PreserveSampleRate) problems.Add($"采样率是 {s.sampleRateSetting}，要是 {AudioSampleRateSetting.PreserveSampleRate}");
            if (!s.preloadAudioData) problems.Add("Preload Audio Data 没勾");
            var overridden = AssetConventions.AudioPlatforms.Where(importer.ContainsSampleSettingsOverride).ToList();
            if (overridden.Count > 0) problems.Add($"有平台覆盖（{string.Join("、", overridden)}），要去掉");
            return problems.Count == 0 ? null : string.Join("，", problems);
        }

        /// <summary>菜单"整理声音导入设置"：Assets/Audio 下设置不对的按规矩改好、重新导入。返回改了几个。</summary>
        public static int Organize()
        {
            int count = 0;
            foreach (string path in AllClipPaths())
            {
                var format = AssetConventions.AudioFormatFor(path);
                if (format == null || !(AssetImporter.GetAtPath(path) is AudioImporter importer)) continue;
                if (!Apply(importer, format.Value)) continue;
                importer.SaveAndReimport();
                count++;
            }
            return count;
        }

        internal static void OrganizeMenu()
        {
            int count = Organize();
            Debug.Log($"[AudioRules] 整理声音导入设置：改了 {count} 个声音文件（规矩见 docs/modules/audio.md）。");
        }

        /// <summary>项目里所有声音文件（Assets 下，不含 Packages）。</summary>
        public static IEnumerable<string> AllClipPaths() =>
            AssetDatabase.FindAssets("t:AudioClip", new[] { "Assets" }).Select(AssetDatabase.GUIDToAssetPath).Distinct().OrderBy(p => p);

        static bool Matches(AudioImporterSampleSettings s, AssetConventions.AudioFormat f) =>
            s.loadType == f.LoadType && s.compressionFormat == f.Compression && Mathf.Approximately(s.quality, f.Quality) &&
            s.sampleRateSetting == AudioSampleRateSetting.PreserveSampleRate && s.preloadAudioData;
    }
}
