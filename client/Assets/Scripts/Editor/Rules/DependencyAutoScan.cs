using System;
using UnityEditor;
using UnityEditor.AddressableAssets;
using UnityEditor.AddressableAssets.Settings;
using UnityEngine;

namespace JunoFramework.EditorTools
{
    /// <summary>
    /// 组级依赖报告的后台扫描（4b plan §4.5）：Addressables 变化后排一次，防抖后扫一次、同一批只报一次。
    /// 和 AssetKeysGenerator 一样用独立 SessionState pending + EditorApplication.update；但本类不写工程文件，
    /// 编译/Play/构建/batch 时只挂着不扫，失败保留 pending 并延后重排。不修改 AssetKeysGenerator。
    /// 每批的组级结果缓存在进程内，Addressables 再变或域重载后失效；菜单/Info 用 ScanCached 复用，避免重复计算。
    /// </summary>
    public static class DependencyAutoScan
    {
        public const string Tag = GroupDependencyDataSource.Tag;

        /// <summary>挂起标记：编译中、Play 里排上的，域重载后由 Init 接着扫。</summary>
        const string PendingKey = "JunoFramework.Dependencies.AutoScanPending";

        /// <summary>一批 Addressables 变化停下来多久才扫；期间再变就从最后一次变化重新计时。</summary>
        internal static double DebounceSeconds = 0.5;

        /// <summary>扫描抛异常后隔多久再排，避免同一帧里反复扫。</summary>
        internal static double RetryDelaySeconds = 2.0;

        static bool _syncScheduled;
        static double _lastModifiedAt;
        static double _nextAttemptAt;
        static DependencyScanDetails _cachedDetails;

        // 测试注入：不真的改工程、不等真实编辑器时间；正常路径都是 null。
        internal static Func<DependencyScanDetails> ScanOverride;
        internal static Func<double> ClockOverride;
        internal static Func<bool> PlayingOverride;
        internal static Func<bool> CompilingOverride;
        internal static Func<bool> BuildingOverride;
        internal static Func<bool> BatchModeOverride;

        /// <summary>当前有没有排着一次后台扫描。</summary>
        internal static bool IsScheduled => _syncScheduled;

        /// <summary>SessionState 里还有没有挂起标记（失败重排、域重载续跑都靠它）。</summary>
        internal static bool HasPending => SessionState.GetBool(PendingKey, false);

        /// <summary>本批缓存的组级报告；Addressables 变化或域重载后为 null。</summary>
        internal static DependencyScanDetails Cached => _cachedDetails;

        [InitializeOnLoadMethod]
        static void Init()
        {
            // 先减后加：测试里模拟域重载时不会叠出两条订阅。
            AddressableAssetSettings.OnModificationGlobal -= OnModified;
            AddressableAssetSettings.OnModificationGlobal += OnModified;
            if (SessionState.GetBool(PendingKey, false)) Schedule();
        }

        static void OnModified(AddressableAssetSettings settings, AddressableAssetSettings.ModificationEvent evt, object data)
        {
            _cachedDetails = null;
            _lastModifiedAt = Now();
            Schedule();
        }

        static void Schedule()
        {
            // 已经排着时只刷新防抖时间；不重复订阅 update。
            if (_syncScheduled) return;
            _syncScheduled = true;
            SessionState.SetBool(PendingKey, true);
            // 用 update 而不是 delayCall：编辑器失焦时 delayCall 可能迟迟不执行。
            EditorApplication.update += Tick;
        }

        static void Tick()
        {
            // 成功扫描后 update 已摘掉；这里再挡一次，避免残留的 update 调用把同一批扫第二遍。
            if (!_syncScheduled) return;
            if (SkipReason() != null) return;
            double now = Now();
            if (now < _nextAttemptAt) return;
            if (now - _lastModifiedAt < DebounceSeconds) return;

            // 先摘掉 update 再扫；失败时 finally 里重新排。pending 只在成功时清。
            EditorApplication.update -= Tick;
            _syncScheduled = false;
            bool success = false;
            try
            {
                DependencyScanDetails details = RunScan();
                Report(details);
                success = true;
            }
            catch (Exception exception)
            {
                Debug.LogWarning($"{Tag} 自动扫描失败：{exception.Message}；保留 pending，{RetryDelaySeconds:F1} 秒后重试。");
            }
            finally
            {
                if (success)
                {
                    SessionState.SetBool(PendingKey, false);
                    _nextAttemptAt = 0;
                }
                else
                {
                    Schedule();
                    _nextAttemptAt = Now() + RetryDelaySeconds;
                }
            }
        }

        /// <summary>这些情况下只挂着、不扫；返回原因（测试和日志用），能扫时返回 null。</summary>
        internal static string SkipReason()
        {
            if (BatchMode()) return "batch mode";
            if (Compiling()) return "编译中";
            if (Playing()) return "Play/切换 Play";
            if (Building()) return "构建中";
            return null;
        }

        static DependencyScanDetails RunScan()
        {
            if (ScanOverride != null)
            {
                DependencyScanDetails overridden = ScanOverride();
                _cachedDetails = overridden;
                return overridden;
            }
            // 菜单/Info 刚扫过的同一批结果直接复用，不再重复算一遍。
            if (_cachedDetails != null) return _cachedDetails;
            AddressableAssetSettings settings = AddressableAssetSettingsDefaultObject.GetSettings(false);
            _cachedDetails = AddressablesDependencyReport.ScanGroupLevelDetails(settings, includeAll: false);
            return _cachedDetails;
        }

        static void Report(DependencyScanDetails details)
        {
            DependencyScanResult result = details?.Result;
            string header = $"自动扫描（组级近似，同一批只报一次）：{DependencyReportText.Summary(details)}";
            if (result?.Findings == null || result.Findings.Length == 0)
            {
                Debug.Log($"{Tag} {header}；没有潜在散落/跨组环/组级近似受限");
                return;
            }
            Debug.Log($"{Tag} {header}");
            foreach (DependencyFinding finding in result.Findings)
                Debug.Log($"{Tag}   {DependencyReportText.Describe(finding)}");
        }

        /// <summary>
        /// 菜单/Info 取组级报告：本批已有缓存就复用，否则扫一次并放进缓存。includeAll 是 --all 排查，
        /// 结果不缓存，免得把不过滤的报告当成默认报告。
        /// </summary>
        internal static DependencyScanDetails ScanCached(bool includeAll = false, AddressableAssetSettings settings = null)
        {
            if (!includeAll && _cachedDetails != null) return _cachedDetails;
            DependencyScanDetails details;
            if (ScanOverride != null)
            {
                details = ScanOverride();
            }
            else
            {
                details = AddressablesDependencyReport.ScanGroupLevelDetails(
                    settings ?? AddressableAssetSettingsDefaultObject.GetSettings(false), includeAll);
            }
            if (!includeAll) _cachedDetails = details;
            return details;
        }

        // ---- 测试 / 证据入口：只驱动和生产路径相同的调度，不另写一套 ----

        internal static void NotifyModifiedForTests() =>
            OnModified(null, default, null);

        internal static void TickForTests() => Tick();

        internal static void ResetForTests(bool clearPending = true)
        {
            EditorApplication.update -= Tick;
            _syncScheduled = false;
            _lastModifiedAt = 0;
            _nextAttemptAt = 0;
            _cachedDetails = null;
            ScanOverride = null;
            ClockOverride = null;
            PlayingOverride = null;
            CompilingOverride = null;
            BuildingOverride = null;
            BatchModeOverride = null;
            DebounceSeconds = 0.5;
            RetryDelaySeconds = 2.0;
            if (clearPending) SessionState.SetBool(PendingKey, false);
        }

        /// <summary>模拟域重载：静态调度和缓存丢掉，SessionState pending 留下，再走 Init 续排。</summary>
        internal static void SimulateDomainReloadForTests()
        {
            EditorApplication.update -= Tick;
            _syncScheduled = false;
            _cachedDetails = null;
            _lastModifiedAt = 0;
            _nextAttemptAt = 0;
            Init();
        }

        static double Now() => ClockOverride != null ? ClockOverride() : EditorApplication.timeSinceStartup;
        static bool Playing() => PlayingOverride != null
            ? PlayingOverride()
            : EditorApplication.isPlayingOrWillChangePlaymode;
        static bool Compiling() => CompilingOverride != null ? CompilingOverride() : EditorApplication.isCompiling;
        static bool Building() => BuildingOverride != null ? BuildingOverride() : BuildPipeline.isBuildingPlayer;
        static bool BatchMode() => BatchModeOverride != null ? BatchModeOverride() : Application.isBatchMode;
    }
}
