using JunoFramework.Game.Audio;
using UnityEditor;
using UnityEngine;

namespace JunoFramework.EditorTools
{
    /// <summary>
    /// 选中场景里的声源时，在场景视图里画出它的最近、最远距离两个球。
    /// 声源指 SoundEmitter，按名字在项目的音效表里找那一条的距离。
    /// 环境声（2D）、找不到的名字不画。只在编辑器里。
    /// </summary>
    static class SoundEmitterGizmo
    {
        static readonly Color Near = new Color(1f, 0.85f, 0.2f, 0.9f);
        static readonly Color Far = new Color(1f, 0.55f, 0.1f, 0.35f);

        [DrawGizmo(GizmoType.Selected | GizmoType.Active)]
        static void Draw(SoundEmitter emitter, GizmoType type)
        {
            if (string.IsNullOrEmpty(emitter.Sound)) return;
            var entry = SoundTables.Find(emitter.Sound, out _);
            if (entry == null || entry.Kind != SoundKind.Sfx) return;
            var position = emitter.transform.position;
            Gizmos.color = Near;
            Gizmos.DrawWireSphere(position, entry.MinDistance);
            Gizmos.color = Far;
            Gizmos.DrawWireSphere(position, entry.MaxDistance);
        }
    }
}
