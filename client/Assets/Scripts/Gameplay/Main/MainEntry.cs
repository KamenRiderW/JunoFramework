using System;
using System.Threading;
using Cysharp.Threading.Tasks;
using JunoFramework.Core.Diagnostics;
using JunoFramework.Game;
using JunoFramework.Game.Hot;
using JunoFramework.Game.Localization;
using JunoFramework.Game.Login;
using JunoFramework.Game.UI;
using JunoFramework.Gameplay.DailyReward;
using JunoFramework.Gameplay.Service;
using JunoFramework.Generated;
using TMPro;
using UnityEngine;

namespace JunoFramework.Gameplay.Main
{
    /// <summary>
    /// 主场景的入口：显示主界面，按主界面的按钮打开窗口或换到玩法场景。
    /// 场景是 Assets/Scenes/Main.unity，key Scene/Main。登录之后进入的首个正式场景（Boot → 登录 → 主场景）：
    /// 成长等系统的主入口、玩法场景的调度中心。标题下是当前玩家的状态条（PlayerSession；没登录时显示 "Not logged in"，
    /// 开发时从别的路径进来会这样），数值变化时自动刷新。
    /// - 场景文件上打了 Preload_Main（主界面、入口配置、入口用到的界面），进场景前下载、进场景时预加载；
    ///   LoadAsync 里创建主界面、按配置生成按钮，OnEnter 显示。
    /// - 成长入口：用 UI 系统打开入口配置里的界面（Services.Ui.OpenAsync，参数是入口的名字）；界面的开关、叠放、返回键、释放都归 UI 系统管。
    /// - 玩法入口：交给 GameFlow 切场景；正式包里去掉"仅开发包"的入口。
    /// - 返回键（没开窗口时）：确认退出游戏（GameFlow.RequestQuit；WebGL 上不处理）。
    /// - 全部下载：主界面状态条下面的入口；OnEnter 时重新算还剩多少，每次启动后第一次进来时问一次（一次启动只问一次）。
    /// - 每日签到：问完"全部下载"以后，登录后今天还能领时自动弹一次签到窗口（DailyRewardPopup）。
    /// - 中文补充字体：入口引用了它，进场景前的下载阶段一起下载；LoadAsync 里等 UiFonts 把它挂上（登录时已经在后台开始）。
    /// 失败处理：界面打不开由 UI 系统打 [UI] 错误日志，开发者模式另外弹详情（本地配置类失败，普通模式只打日志）。
    /// </summary>
    public sealed class MainEntry : SceneEntry
    {
        // 退出登录的确认框（文本表 Main sheet）。
        static readonly TextKey LogoutKey = new TextKey("Main.Logout");
        static readonly TextKey LogoutTitleKey = new TextKey("Main.LogoutTitle");
        static readonly TextKey LogoutMessageKey = new TextKey("Main.LogoutMessage");

        [Tooltip("中文补充字体（UI/Font/CJK）。只是为了让主场景依赖它：进主场景前的下载阶段会一起下载（网络失败有提示和 Retry）。" +
                 "挂上、常驻由 UiFonts 管。")]
        [SerializeField] TMP_FontAsset _cjkFont;

        MainHud _hud;
        bool _confirmingLogout;

        /// <summary>主界面；LoadAsync 成功后才有（测试用）。</summary>
        public MainHud Hud => _hud;

        public static string LogoutTitle => GameText.Get(LogoutTitleKey);
        public static string LogoutMessage => GameText.Get(LogoutMessageKey);
        public static string LogoutButton => GameText.Get(LogoutKey);

        protected override async UniTask LoadAsync(IProgress<float> progress, CancellationToken ct)
        {
            // 可能被重试（开发者模式的 Retry）：Scope 是新的，上一次建的主界面先销毁。
            if (_hud != null)
            {
                Destroy(_hud.gameObject);
                _hud = null;
            }

            // 中文补充字体：登录时已经在后台开始下载；场景依赖它，下载阶段已经下好，这里多半当帧完成。
            // 加载失败不挡住主界面：打错误日志，中文先显示空白（下次 EnsureCjkAsync 会重试）。
            if (_cjkFont == null) GameLog.Error("[Scene] MainEntry has no CJK font reference: it will not be downloaded before entering Scene/Main.", this);
            try
            {
                await UiFonts.EnsureCjkAsync(ct);
            }
            catch (Exception e) when (!(e is OperationCanceledException))
            {
                GameLog.Error($"[Scene] CJK fallback font failed to load, Chinese text will show as blank: {e.Message}");
            }

            // 两样都在 Preload_Main 里，已经预加载进 Scope，这里当帧命中。
            var entries = await Scope.LoadAsync<MainEntries>(AssetKeys.Config_MainEntries, ct);
            progress.Report(0.5f);
            var go = await Scope.InstantiateAsync(AssetKeys.UI_MainHud, transform, ct);
            var hud = go.GetComponent<MainHud>();
            if (hud == null)
            {
                Destroy(go);
                throw new InvalidOperationException($"'{AssetKeys.UI_MainHud}' has no MainHud component.");
            }
            hud.Build(entries.Growth, entries.GetGameplay(DevBuild.Enabled),
                entry => OpenPanel(entry).Forget(),
                entry => GameFlow.EnterGameplayAsync(entry.SceneKey).Forget());
            if (hud.Status != null) hud.Status.Bind(PlayerSession.Current, GameplayServices.IsReady ? GameplayServices.Growth.Growth : null);
            hud.BindFullDownload(Services.Scenes.FullDownload);
            hud.LogoutRequested += () => ConfirmLogoutAsync().Forget();
            go.SetActive(false); // OnEnter 时再显示
            _hud = hud;
            progress.Report(1f);
        }

        protected override void OnEnter()
        {
            // LoadAsync 失败时（普通模式照常进入场景）没有主界面，那次失败已经打过日志。
            if (_hud != null) _hud.gameObject.SetActive(true);
            OfferFullDownloadAsync().Forget();
        }

        /// <summary>
        /// "全部下载"：每次进主界面重新算还剩多少（入口显示的大小）；登录后第一次进来时问一次要不要全部下载
        /// （同一份远程内容点过 Later 就不再问，见 FullDownload.OfferAsync）。不挡进场景。问完以后（出错也照样）看要不要自动弹签到窗口。
        /// </summary>
        async UniTaskVoid OfferFullDownloadAsync()
        {
            var download = Services.Scenes.FullDownload;
            try
            {
                await download.RefreshAsync(destroyCancellationToken);
                await download.OfferAsync(destroyCancellationToken);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception e)
            {
                GameLog.Error($"[Scene] Full download check failed: {e}");
            }
            DailyRewardPopup.TryAutoOpen(destroyCancellationToken);
        }

        /// <summary>返回键（没开窗口时）：确认退出游戏（WebGL 上不处理）。</summary>
        protected override bool OnBack() => GameFlow.RequestQuit();

        /// <summary>"退出登录"：确认框（返回键 = 取消）→ GameFlow.LogoutAsync（SDK 登录的 SDK 也登出，回登录场景）。正在切场景时不理。</summary>
        async UniTaskVoid ConfirmLogoutAsync()
        {
            if (_confirmingLogout || !Services.IsReady || Services.Scenes.IsLoading) return;
            _confirmingLogout = true;
            try
            {
                bool ok = await Services.Ui.ConfirmAsync(LogoutTitle, LogoutMessage, LogoutButton, GameText.Get(CommonTexts.Cancel), destroyCancellationToken);
                if (ok) await GameFlow.LogoutAsync();
            }
            catch (OperationCanceledException)
            {
                // 确认框开着时离开了主场景（被踢、断线回登录）
            }
            finally
            {
                _confirmingLogout = false;
            }
        }

        /// <summary>打开成长入口的界面（参数是入口的名字）。打不开时 UI 系统已经打过日志，返回 null。</summary>
        public UniTask<UiPanel> OpenPanel(MainEntries.GrowthEntry entry) =>
            Services.Ui.OpenAsync(entry.PanelKey, entry.Title, destroyCancellationToken);
    }
}
