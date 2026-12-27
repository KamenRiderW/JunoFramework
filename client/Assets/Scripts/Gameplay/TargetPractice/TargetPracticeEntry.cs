using System;
using System.Threading;
using Cysharp.Threading.Tasks;
using JunoFramework.Core.Diagnostics;
using JunoFramework.Core.Pooling;
using JunoFramework.Game;
using JunoFramework.Game.Audio;
using JunoFramework.Game.HotUpdate;
using JunoFramework.Gameplay.Growth.Service;
using JunoFramework.Game.Input;
using JunoFramework.Game.Localization;
using JunoFramework.Gameplay.PlayScene;
using JunoFramework.Generated;
using TMPro;
using UnityEngine;

namespace JunoFramework.Gameplay.TargetPractice
{
    /// <summary>
    /// 演示玩法"点击打靶"的场景入口：限时一局，点击发子弹打飞过的靶子，结束时按命中数领金币。
    /// 场景 Scene/TargetPractice：限时一局，靶子从两侧横向飞过，点击发射子弹，命中加分，
    /// 时间到显示结算并领奖（每命中一次 10 金币，由服务器算）。玩法本身只是占位（真正的玩法还没定），用来验证玩法场景骨架（GameplayEntry）和带粒子 / 拖尾 / 动画的对象池。
    /// 场景文件上打了 Preload_TargetPractice（靶子、子弹、火花三个预制体），LoadAsync 里建池、预热。
    /// 相机是正交的，玩法都在 z = 0 平面上；鼠标和触屏都能用（GameInput.TryGetPointerDown），点在界面上的不算。
    /// </summary>
    public sealed class TargetPracticeEntry : GameplayEntry
    {
        /// <summary>预热时每帧创建几个（按安卓真机实测调整）。</summary>
        public const int PrewarmPerFrame = 4;

        const int TargetPrewarm = 8;
        const int BulletPrewarm = 16;
        const int HitPrewarm = 16;

        [SerializeField] Camera _camera;
        [SerializeField] TMP_Text _scoreText;
        [SerializeField] TMP_Text _timeText;
        [SerializeField] float _roundSeconds = 60f;
        [SerializeField] float _spawnInterval = 0.7f;
        [SerializeField] int _maxTargets = 5;
        [SerializeField] Vector2 _targetSpeed = new Vector2(2f, 3.5f);
        [SerializeField] float _bulletSpeed = 24f;

        /// <summary>
        /// 最高分存储（3a-3b，样例数据）：测试可替换；null = 默认的 PlayerPrefs 实现。
        /// 每局开局读一次、结算最多写一次；[GameInit(Reset)] 每次进 Play 清回默认（正式行为）。
        /// </summary>
        public static IHighScoreStore HighScoreStore { get; set; }

        /// <summary>测试用：让开局走“场景内容坏了”（LoadAsync 失败、没有池）的分支，用来断言结算不写最高分。</summary>
        internal static bool FailContentLoads { get; set; }

        [GameInit(GameInitStage.Reset)]
        static void ResetHighScore()
        {
            HighScoreStore = null;
            FailContentLoads = false;
        }

        static IHighScoreStore Store => HighScoreStore ??= new PlayerPrefsHighScoreStore();

        [Tooltip("开火、命中的音效（这个场景自己的音效表 TargetPracticeSounds 里的玩法音效，3D：开火在枪口、命中在靶子那里放）。")]
        [SoundName(SoundKind.Sfx)] [SerializeField] string _shootSound = "Shoot";

        [SoundName(SoundKind.Sfx)] [SerializeField] string _hitSound = "Hit";

        PrefabPool _targets;
        PrefabPool _bullets;
        PrefabPool _hits;
        float _remaining;
        float _spawnTimer;
        int _shownSeconds = -1;
        bool _bestHandled;

        public int Score { get; private set; }
        public int Shots { get; private set; }

        /// <summary>这一局开始时的最高分（开局读一次，结算破了才更新）。</summary>
        public int Best { get; private set; }
        public float Remaining => _remaining;
        public PrefabPool TargetPool => _targets;
        public PrefabPool BulletPool => _bullets;
        public PrefabPool HitPool => _hits;
        public Camera Camera => _camera;

        /// <summary>HUD 上现在显示的分数文字（测试用：断言 {best} 真的换了）。</summary>
        public string HudScoreText => _scoreText != null ? _scoreText.text : "";

        /// <summary>领奖用的玩法 id：奖励按命中数算，由服务器算（每命中一次的金币在表格 Growth.TbGameplayReward 里，只导给服务器）。</summary>
        protected override string GameplayId => GrowthRules.TargetPracticeId;

        /// <summary>测试用：关掉自动生成靶子（只打测试自己放的靶子）。</summary>
        public bool SpawningEnabled { get; set; } = true;

        protected override async UniTask LoadAsync(IProgress<float> progress, CancellationToken ct)
        {
            // 可能被重试（开发者模式的 Retry）：Scope 是新的，池要重新建。
            _targets = _bullets = _hits = null;
            var targets = await PrefabPool.CreateAsync(Scope, AssetKeys.Char_PracticeTarget, new PoolOptions { MaxInactive = 16 }, ct);
            var bullets = await PrefabPool.CreateAsync(Scope, AssetKeys.FX_PracticeBullet, new PoolOptions { MaxInactive = 32 }, ct);
            var hits = await PrefabPool.CreateAsync(Scope, AssetKeys.FX_PracticeHit, new PoolOptions { MaxInactive = 32 }, ct);
            await targets.PrewarmAsync(TargetPrewarm, PrewarmPerFrame, progress.Slice(0f, 0.3f), ct);
            await bullets.PrewarmAsync(BulletPrewarm, PrewarmPerFrame, progress.Slice(0.3f, 0.65f), ct);
            await hits.PrewarmAsync(HitPrewarm, PrewarmPerFrame, progress.Slice(0.65f, 1f), ct);
            _targets = targets;
            _bullets = bullets;
            _hits = hits;
            await base.LoadAsync(progress, ct);
        }

        protected override void OnGameplayStart()
        {
            Score = 0;
            Shots = 0;
            Best = LoadBest();
            _bestHandled = false;
            _shownScore = -1;
            _shownBest = -1;
            _remaining = _roundSeconds;
            _spawnTimer = 0f;
            UpdateHud();

            // LoadAsync 失败时（普通模式照常进入场景，错误已经打过日志）没有池，这一局玩不了，直接结算，玩家可以返回。
            // 内容失败不写最高分：结算走没有成绩的 Finish，也不调 SaveBest。
            if (FailContentLoads || _targets == null || _bullets == null || _hits == null)
                Finish(GameText.Get(UnavailableKey), GameText.Get(ContentFailedKey));
        }

        protected override void OnGameplayExit()
        {
            // 场上的靶子、飞行中的子弹、没播完的火花都收回，作用域释放时池里就没有在用的实例。
            _targets?.ReleaseAll();
            _bullets?.ReleaseAll();
            _hits?.ReleaseAll();
        }

#if JUNOFRAMEWORK_OFFLINE
        /// <summary>
        /// 离线包的返回/结算重开（3a-3a）：这次运行没有通用主场景（OfflineGameEntry 把 SceneFlow.MainAvailable 置 false），
        /// 所以重载本玩法场景、开新的一局，不去加载 Scene/Main。在线不覆盖，仍回通用主场景（GameplayEntry 的默认实现）。
        /// </summary>
        protected override UniTask<bool> ReturnAsync() => SceneFlow.EnterGameplayAsync(AssetKeys.Scene_TargetPractice);
#endif

        void Update()
        {
            if (!IsPlaying) return;

            _remaining -= Time.deltaTime;
            if (SpawningEnabled)
            {
                _spawnTimer -= Time.deltaTime;
                if (_spawnTimer <= 0f && _targets.CountActive < _maxTargets)
                {
                    _spawnTimer = _spawnInterval;
                    SpawnRandomTarget();
                }
            }
            if (TryGetPointerDown(out var pointer)) FireAt(pointer);

            if (_remaining <= 0f)
            {
                _remaining = 0f;
                SaveBest(Score);
                UpdateHud();
                Finish(GameText.Get(TimeUpKey), GameText.Format(SummaryKey, ("score", Score), ("hits", Score), ("shots", Shots), ("best", Best)), Score);
                return;
            }
            UpdateHud();
        }

        /// <summary>
        /// 朝屏幕上的这一点开火：点中靶子就追着它飞，否则飞到点击的位置。
        /// 返回瞄准的靶子（没点中为 null）。游戏没在进行时什么都不做。
        /// </summary>
        public PracticeTarget FireAt(Vector2 screenPosition)
        {
            if (!IsPlaying) return null;
            var ray = _camera.ScreenPointToRay(screenPosition);
            PracticeTarget target = null;
            Vector3 point;
            if (Physics.Raycast(ray, out var hit, 100f) && hit.collider.TryGetComponent(out target))
                point = hit.collider.transform.position;
            else
                point = PointOnPlayPlane(ray);

            var muzzle = MuzzlePosition();
            var go = _bullets.Get(muzzle, Quaternion.identity);
            go.GetComponent<PracticeBullet>().Launch(point, target, _bulletSpeed, OnBulletArrived);
            Shots++;
            GameAudio.Play(_shootSound, muzzle);
            return target;
        }

        /// <summary>在指定位置放一个靶子（速度为 0 时不动）。测试和自动生成都用它。</summary>
        public PracticeTarget SpawnTarget(Vector3 position, Vector3 velocity)
        {
            var go = _targets.Get(position, Quaternion.identity);
            var target = go.GetComponent<PracticeTarget>();
            target.Launch(velocity, HalfWidth() + 1.5f, OnTargetLeft);
            return target;
        }

        /// <summary>测试用：让这一局在下一帧结束。</summary>
        public void EndRoundSoon() => _remaining = Mathf.Min(_remaining, 0.0001f);

        void SpawnRandomTarget()
        {
            float halfWidth = HalfWidth();
            bool fromLeft = UnityEngine.Random.value < 0.5f;
            float y = UnityEngine.Random.Range(-2f, _camera.orthographicSize - 2f);
            float speed = UnityEngine.Random.Range(_targetSpeed.x, _targetSpeed.y);
            var start = new Vector3(fromLeft ? -halfWidth - 0.8f : halfWidth + 0.8f, y, 0f);
            SpawnTarget(start, new Vector3(fromLeft ? speed : -speed, 0f, 0f));
        }

        void OnTargetLeft(PracticeTarget target) => _targets.Release(target.gameObject);

        void OnBulletArrived(PracticeBullet bullet, PracticeTarget target)
        {
            if (target != null)
            {
                Score++;
                _hits.Get(target.transform.position, Quaternion.identity); // 火花播完自己回池（PooledEffect）
                GameAudio.Play(_hitSound, target.transform.position);
                _targets.Release(target.gameObject);
            }
            _bullets.Release(bullet.gameObject);
        }

        Vector3 MuzzlePosition()
        {
            var bottom = _camera.ViewportToWorldPoint(new Vector3(0.5f, 0.06f, -_camera.transform.position.z));
            return new Vector3(bottom.x, bottom.y, 0f);
        }

        float HalfWidth() => _camera.orthographicSize * _camera.aspect;

        static Vector3 PointOnPlayPlane(Ray ray)
        {
            var plane = new Plane(Vector3.back, Vector3.zero);
            return plane.Raycast(ray, out float distance) ? ray.GetPoint(distance) : ray.origin;
        }

        /// <summary>
        /// 这一帧有没有按下（GameInput 给框架用的指针按下：触屏优先，手机浏览器上一下不算两下）。点在界面上的不算。
        /// 打靶是直接点场景的演示，所以读指针；示例玩法用 GameInput 的玩法动作。
        /// </summary>
        static bool TryGetPointerDown(out Vector2 position) => GameInput.TryGetPointerDown(out position, out bool overUi) && !overUi;

        static readonly TextKey UnavailableKey = new TextKey("Gameplay.Unavailable");
        static readonly TextKey ContentFailedKey = new TextKey("Gameplay.ContentFailed");
        static readonly TextKey TimeUpKey = new TextKey("TargetPractice.TimeUp");
        static readonly TextKey SummaryKey = new TextKey("TargetPractice.Summary");
        static readonly TextKey ScoreKey = new TextKey("TargetPractice.Score");
        static readonly TextKey TimeKey = new TextKey("TargetPractice.Time");

        int _shownScore = -1;
        int _shownBest = -1;

        /// <summary>开局读一次最高分；读不出来（存储抛异常）用 0，打一条 [Offline] 日志，不挡开局。</summary>
        static int LoadBest()
        {
            int best = 0;
            try
            {
                best = Store.Load();
            }
            catch (Exception e)
            {
                GameLog.Warn($"[Offline] TargetPractice best score could not be read: {e.Message}");
            }
            if (best < 0) best = 0;
            GameLog.Info($"[Offline] TargetPractice best score loaded: {best}.");
            return best;
        }

        /// <summary>
        /// 结算时写最高分：一局最多一次；只有比开局读到的最高分高才写（低分不覆盖）。
        /// 内容失败路径不调这里；存储抛异常只打日志、这一局照常结算，Best 保持原值（赋值在 try 内，失败不执行）。
        /// Save 返回实际存下的值（默认实现会把超大分数 clamp 到 MaxScore），用它更新 Best/HUD，避免显示一个没存下去的数。
        /// </summary>
        void SaveBest(int score)
        {
            if (_bestHandled) return;
            _bestHandled = true;
            if (score <= Best) return;
            try
            {
                Best = Store.Save(score);
                GameLog.Info($"[Offline] TargetPractice best score saved: {Best}.");
            }
            catch (Exception e)
            {
                GameLog.Warn($"[Offline] TargetPractice best score could not be saved: {e.Message}");
            }
        }

        void UpdateHud()
        {
            // 变了才重新取文字（每帧都调）。
            if (_scoreText != null && (Score != _shownScore || Best != _shownBest))
            {
                _shownScore = Score;
                _shownBest = Best;
                _scoreText.text = GameText.Format(ScoreKey, ("score", Score), ("best", Best));
            }
            int seconds = Mathf.CeilToInt(_remaining);
            if (seconds == _shownSeconds || _timeText == null) return;
            _shownSeconds = seconds;
            _timeText.text = GameText.Format(TimeKey, ("seconds", seconds));
        }
    }
}
