using System;
using System.Collections.Generic;
using System.Linq;
using Cysharp.Threading.Tasks;
using JunoFramework.Core.Assets;
using JunoFramework.Dev;
using JunoFramework.Game;
using JunoFramework.Game.Audio;
using JunoFramework.Game.HotUpdate;
using UnityEngine;
using UnityEngine.UI;

namespace JunoFramework.Tests
{
    /// <summary>
    /// 声音的试听面板：选一个样本，点按钮放它各种候选压缩设置的版本，来回比听起来差多少。
    /// "音频压缩规范"。上面一排选样本，下面每个"听的候选"一个按钮（标名字，从高到低，第一个是原样 PCM），
    /// 点了就放；循环的声音（环境声、音乐、接缝）切换候选时接着同一个位置放，方便来回比。音量 1（不跟游戏里的音量设置走）。
    /// 一个样本的候选点到时才加载，换样本时把上一个样本的都释放。
    /// 触发：开发者面板 "Audio Listen"、命令行参数 -openAudioListen（WebGL 网址参数 ?openAudioListen）。只在 Editor 和开发包里有，要先生成测量资源。
    /// </summary>
    public sealed class AudioListenPanel : MonoBehaviour
    {
        public const string ActionLabel = "Audio Listen";
        public const string OpenArgument = "-openAudioListen";
        const string Tag = "[AudioListen]";
        const int SortingOrder = 31000; // 开发者面板（32000）之下
        static readonly string[] OkButton = { "OK" };
        static AudioListenPanel _instance;

        [GameInit(GameInitStage.Install)]
        static void Install()
        {
            _instance = null;
            DevOverlay.RegisterAction(DevGroups.Benchmarks, ActionLabel, "Listen to the audio candidates (generate content first).", Open);
            if (SmokeTestRunner.HasArgument(OpenArgument)) Open();
        }

        public static void Open()
        {
            if (_instance != null) return;
            var go = new GameObject("AudioListenPanel");
            DontDestroyOnLoad(go);
            _instance = go.AddComponent<AudioListenPanel>();
        }

        AudioBenchManifest _manifest;
        AssetScope _scope;
        AudioBenchManifest.Entry _playing;
        AudioSource _source;
        Text _title, _now;
        RectTransform _samples, _candidates;
        readonly Dictionary<string, Button> _sampleButtons = new Dictionary<string, Button>();
        readonly Dictionary<string, Button> _candidateButtons = new Dictionary<string, Button>();

        async void Start()
        {
            try
            {
                await UniTask.WaitUntil(() => Services.IsReady && Services.Scenes.CurrentEntry != null && !Services.Scenes.IsLoading, cancellationToken: destroyCancellationToken);
                if (!await AudioBenchManifest.ExistsAsync())
                {
                    await DevOverlay.ShowPanelDialogAsync(ActionLabel, AudioBenchManifest.MissingMessage, OkButton);
                    Destroy(gameObject);
                    return;
                }
                using (var scope = Services.Assets.CreateScope("AudioListenManifest"))
                    _manifest = await AudioBenchManifest.LoadAsync(scope, destroyCancellationToken);
                BuildUi();
                SelectSample(_manifest.Samples[0]);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception e)
            {
                Debug.LogError($"{Tag} failed to open: {e}");
                Destroy(gameObject);
            }
        }

        void OnDestroy()
        {
            GameAudio.DevStopClips();
            _scope?.Dispose();
            if (_instance == this) _instance = null;
        }

        void SelectSample(string sample)
        {
            Stop();
            _scope?.Dispose();
            _scope = Services.Assets.CreateScope("AudioListen " + sample);
            foreach (var pair in _sampleButtons) Highlight(pair.Value, pair.Key == sample);
            foreach (Transform child in _candidates) Destroy(child.gameObject);
            _candidateButtons.Clear();
            foreach (var entry in _manifest.entries.Where(e => e.sample == sample && e.listen).OrderBy(e => e.order))
            {
                var e = entry;
                _candidateButtons[e.key] = DevUi.CreateButton(e.candidate, _candidates, e.label, 26, () => PlayAsync(e).Forget());
            }
            var first = _manifest.entries.First(e => e.sample == sample);
            _title.text = $"Audio Listen: {sample} ({first.category}, {first.seconds:F1} s{(first.loop ? ", loops" : "")})";
            _now.text = "Tap a version to play it. Looping sounds keep their position when you switch.";
        }

        async UniTaskVoid PlayAsync(AudioBenchManifest.Entry entry)
        {
            try
            {
                float time = _playing != null && _playing.sample == entry.sample && entry.loop && _source != null && _source.isPlaying ? _source.time : 0f;
                _now.text = $"Loading {entry.label}...";
                // 记下这次用的作用域：加载的时候换了样本（换回来也算），它已经释放，加载到的声音不能再用。
                var scope = _scope;
                var clip = await scope.LoadAsync<AudioClip>(entry.key, destroyCancellationToken);
                if (scope != _scope || scope.IsDisposed) return;
                while (clip.loadState == AudioDataLoadState.Loading) await UniTask.Yield(destroyCancellationToken);
                GameAudio.DevStopClips();
                _source = GameAudio.DevPlayClip(clip, entry.loop, 1f, time);
                _playing = entry;
                foreach (var pair in _candidateButtons) Highlight(pair.Value, pair.Key == entry.key);
                _now.text = $"Playing: {entry.label}  ({entry.settings})";
                Debug.Log($"{Tag} {entry.sample}/{entry.candidate} from {time:F2} s");
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception e)
            {
                _now.text = $"Failed: {entry.label}: {e.Message}";
                Debug.LogError($"{Tag} {entry.key}: {e}");
            }
        }

        void Stop()
        {
            GameAudio.DevStopClips();
            _source = null;
            _playing = null;
            foreach (var pair in _candidateButtons) Highlight(pair.Value, false);
        }

        static void Highlight(Button button, bool on)
        {
            ((Image)button.targetGraphic).color = on ? DevUi.AccentColor : DevUi.ButtonColor;
            DevUi.GetLabel(button).color = on ? Color.black : DevUi.TextColor;
        }

        // ---- 界面 ----

        void BuildUi()
        {
            gameObject.layer = 5;
            var canvas = gameObject.AddComponent<Canvas>();
            canvas.renderMode = RenderMode.ScreenSpaceOverlay;
            canvas.sortingOrder = SortingOrder;
            var scaler = gameObject.AddComponent<CanvasScaler>();
            scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
            scaler.referenceResolution = new Vector2(1280, 720);
            scaler.matchWidthOrHeight = 0.5f;
            gameObject.AddComponent<GraphicRaycaster>();

            DevUi.Stretch(DevUi.CreateImage("Background", transform, DevUi.PanelColor).rectTransform);
            var safe = DevUi.Stretch(DevUi.CreateRect("SafeArea", transform));
            var area = Screen.safeArea;
            if (Screen.width > 0 && Screen.height > 0)
            {
                safe.anchorMin = new Vector2(area.xMin / Screen.width, area.yMin / Screen.height);
                safe.anchorMax = new Vector2(area.xMax / Screen.width, area.yMax / Screen.height);
            }

            var column = DevUi.Place(DevUi.CreateRect("Column", safe), Vector2.zero, Vector2.one, new Vector2(24, 24), new Vector2(-24, -24));
            var layout = column.gameObject.AddComponent<VerticalLayoutGroup>();
            layout.spacing = 16;
            layout.childControlWidth = true;
            layout.childControlHeight = true;
            layout.childForceExpandWidth = true;
            layout.childForceExpandHeight = false;

            var top = DevUi.CreateRect("Top", column);
            top.gameObject.AddComponent<LayoutElement>().preferredHeight = 64;
            _title = DevUi.CreateText("Title", top, "Audio Listen", 28, TextAnchor.MiddleLeft);
            DevUi.Place(_title.rectTransform, Vector2.zero, Vector2.one, Vector2.zero, new Vector2(-300, 0));
            var stop = DevUi.CreateButton("Stop", top, "Stop", 26, Stop);
            DevUi.Place((RectTransform)stop.transform, new Vector2(1, 0), Vector2.one, new Vector2(-284, 0), new Vector2(-148, 0));
            var close = DevUi.CreateButton("Close", top, "Close", 26, () => Destroy(gameObject));
            DevUi.Place((RectTransform)close.transform, new Vector2(1, 0), Vector2.one, new Vector2(-136, 0), Vector2.zero);

            _now = DevUi.CreateText("Now", column, "", 22, TextAnchor.MiddleLeft);
            _now.color = DevUi.MutedTextColor;
            _now.gameObject.AddComponent<LayoutElement>().preferredHeight = 64;

            _samples = Grid("Samples", column, 4, 60, 2);
            foreach (string sample in _manifest.Samples)
            {
                string s = sample;
                _sampleButtons[s] = DevUi.CreateButton(s, _samples, s, 24, () => SelectSample(s));
            }
            _candidates = Grid("Versions", column, 2, 76, 5);
        }

        static RectTransform Grid(string name, RectTransform parent, int columns, float cellHeight, int rows)
        {
            var rt = DevUi.CreateRect(name, parent);
            rt.gameObject.AddComponent<LayoutElement>().preferredHeight = rows * (cellHeight + 12);
            var grid = rt.gameObject.AddComponent<GridLayoutGroup>();
            grid.constraint = GridLayoutGroup.Constraint.FixedColumnCount;
            grid.constraintCount = columns;
            grid.spacing = new Vector2(12, 12);
            rt.gameObject.AddComponent<GridCellFitter>().Init(grid, columns, cellHeight);
            return rt;
        }

        /// <summary>按格子容器的宽度把每格的宽度算出来（GridLayoutGroup 自己不会铺满宽度）。</summary>
        sealed class GridCellFitter : MonoBehaviour
        {
            GridLayoutGroup _grid;
            int _columns;
            float _height;
            float _width = -1f;

            public void Init(GridLayoutGroup grid, int columns, float height)
            {
                _grid = grid;
                _columns = columns;
                _height = height;
            }

            void LateUpdate()
            {
                float width = ((RectTransform)transform).rect.width;
                if (Mathf.Approximately(width, _width) || width <= 0f) return;
                _width = width;
                _grid.cellSize = new Vector2((width - _grid.spacing.x * (_columns - 1)) / _columns, _height);
            }
        }
    }
}
