using System;
using System.Collections.Generic;
using UnityEngine;

namespace JunoFramework.Game.Audio
{
    /// <summary>
    /// [SoundName] 标记：标在存声音名字的字段上，Inspector 里从音效表的名字里选，不用手打。
    /// 标在 string 字段上；出包前检查名字在音效表里、类别对（声音规矩）。
    /// 空字符串表示"不出声"。给了类别时只列这几类的名字（比如场景音乐只列音乐；场景里的声源 SoundEmitter 列玩法音效和环境声）；不给 = 所有类别。
    /// </summary>
    public sealed class SoundNameAttribute : PropertyAttribute
    {
        public SoundNameAttribute(params SoundKind[] kinds) => Kinds = kinds ?? Array.Empty<SoundKind>();

        /// <summary>允许的类别；空 = 所有类别。</summary>
        public IReadOnlyList<SoundKind> Kinds { get; }

        /// <summary>这个类别能不能填进这个字段。</summary>
        public bool Allows(SoundKind kind) => Allows(Kinds, kind);

        /// <summary>kinds 为空 = 所有类别都行。</summary>
        public static bool Allows(IReadOnlyList<SoundKind> kinds, SoundKind kind)
        {
            if (kinds == null || kinds.Count == 0) return true;
            foreach (var k in kinds)
                if (k == kind) return true;
            return false;
        }
    }
}
