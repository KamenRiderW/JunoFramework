using System;
using UnityEngine;

namespace JunoFramework.Game.Quality
{
    /// <summary>
    /// 画质档的设置资源：默认用哪一档，每档的 3D 渲染比例和像素上限。
    /// 资源在 Assets/Data/System/GameQuality.asset，由 SystemSettings 引用（随安装包：启动时就要用）。
    /// 档位就是 Quality 设置里的等级（Project Settings → Quality，每级一套 URP 资源）：这里每级一项，名字和顺序要和 Quality 设置一致（出包前检查，画质规矩）。
    /// 这里只放 GameQuality 自己管的值（默认档、3D 渲染比例和像素上限）；HDR、阴影、光源、后处理、LOD、贴图精度等在每级的 URP 资源和 Quality 设置里。
    /// 加一档（比如"最高"）：Quality 设置加一级、配一套 URP 资源（渲染器列表里同一个位置放界面渲染器），这里加一项，不用改代码。
    /// Editor 里 Play 时改这里的值马上生效（每次渲染时读），方便边看边调。
    /// </summary>
    [CreateAssetMenu(menuName = "JunoFramework/Game Quality Settings", fileName = "GameQuality")]
    public sealed class GameQualitySettings : ScriptableObject
    {
        /// <summary>一档的设置。</summary>
        [Serializable]
        public sealed class Tier
        {
            [Tooltip("档位名字，和 Quality 设置里那一级的名字一样（也是玩家存档里记的值）。")]
            [SerializeField] string _name;

            [Tooltip("3D 主相机的渲染比例（0.1–1，1 = 屏幕原分辨率）。界面相机、Loading 相机、两边填充的相机始终是原分辨率；" +
                     "界面相机叠在主相机上时（竖屏模式等）界面跟着一起降，这时不低于\"叠加时的下限\"。")]
            [Range(0.1f, 1f)] [SerializeField] float _renderScale = 1f;

            [Tooltip("3D 画面最多多少百万像素（0 = 不限）：按比例降完还超过时再降，管高分屏的浏览器、大平板。不低于\"保底比例\"。")]
            [Min(0f)] [SerializeField] float _maxMegapixels;

            public Tier(string name, float renderScale, float maxMegapixels)
            {
                _name = name;
                _renderScale = renderScale;
                _maxMegapixels = maxMegapixels;
            }

            public string Name => _name;
            public float RenderScale => _renderScale;
            public float MaxMegapixels => _maxMegapixels;
        }

        [Tooltip("默认档（玩家没选过时用；所有平台一样）。写档位的名字。")]
        [SerializeField] string _defaultTier = "High";

        [Tooltip("每一档，顺序和 Quality 设置里的等级一样（从低到高）。")]
        [SerializeField] Tier[] _tiers =
        {
            new Tier("Low", 0.7f, 1.2f),
            new Tier("Medium", 0.85f, 2f),
            new Tier("High", 1f, 3.7f),
        };

        [Tooltip("保底比例：按像素上限降的时候不低于它（开发者面板临时设的比例不受限）。")]
        [Range(0.1f, 1f)] [SerializeField] float _minRenderScale = 0.5f;

        [Tooltip("叠加时的下限：界面相机叠在主相机上（竖屏模式，或者平台上界面相机不能直接画到屏幕）时，界面跟着 3D 一起降，比例不低于它。")]
        [Range(0.1f, 1f)] [SerializeField] float _minSharedRenderScale = 0.85f;

        [Tooltip("界面渲染器在每级 URP 资源的渲染器列表里的位置（界面相机用它：不带任何效果，直接画到屏幕上）。")]
        [Min(0)] [SerializeField] int _uiRendererIndex = 1;

        public string DefaultTier => _defaultTier;
        public Tier[] Tiers => _tiers;
        public float MinRenderScale => _minRenderScale;
        public float MinSharedRenderScale => _minSharedRenderScale;
        public int UiRendererIndex => _uiRendererIndex;
    }
}
