using UnityEngine;

namespace JunoFramework.Tests
{
    /// <summary>
    /// 试验场景里绕场转圈的小球：带着一个循环的音效，用来听 3D 声音随位置的左右变化。
    /// 的 3D 音效。带一个 SoundEmitter（循环的玩法音效），用来听左右声像和移动。
    /// 按玩法时间（Time.deltaTime）转，玩法暂停时停。只在试验场景里。
    /// </summary>
    public sealed class SandboxOrbit : MonoBehaviour
    {
        [Tooltip("绕着转的中心。")]
        [SerializeField] Vector3 _center = new Vector3(0f, 1.5f, 0f);

        [Tooltip("半径（米）。")]
        [SerializeField] float _radius = 6f;

        [Tooltip("转一圈多少秒（正数逆时针、从上往下看）。")]
        [SerializeField] float _period = 8f;

        float _angle;

        /// <summary>测试用：现在的角度（弧度）。</summary>
        public float Angle => _angle;

        void Update()
        {
            if (_period == 0f) return;
            _angle = Mathf.Repeat(_angle + 2f * Mathf.PI * Time.deltaTime / _period, 2f * Mathf.PI);
            transform.position = _center + new Vector3(Mathf.Cos(_angle), 0f, Mathf.Sin(_angle)) * _radius;
        }
    }
}
