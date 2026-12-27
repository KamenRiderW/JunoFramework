using JunoFramework.Game.Audio;
using JunoFramework.Game.Hot;
using JunoFramework.Game.Input;
using UnityEngine;

namespace JunoFramework.Tests
{
    /// <summary>
    /// 试验场景里的胶囊角色：能走、能跳，按攻击、互动在屏幕中间飘一行字，用来验证输入、相机和声音。
    /// GameInput 移动（相对镜头的朝向：往前 = 镜头看的方向）、跳，CharacterController 加重力。
    /// 环绕相机跟着它；跳的时候在身上放一下 3D 音效（3D 音效）。攻击、互动没有动作，按了在屏幕中间飘一行字（手动试触屏按钮、手柄时看得见）。只用来验证输入、相机和声音，不是示例玩法的角色（不做动画、斜坡、台阶这些）。
    /// </summary>
    [RequireComponent(typeof(CharacterController))]
    public sealed class SandboxPlayer : MonoBehaviour
    {
        [Tooltip("移动速度（米 / 秒）。")]
        [SerializeField] float _moveSpeed = 5f;

        [Tooltip("跳的高度（米）。")]
        [SerializeField] float _jumpHeight = 1.2f;

        [Tooltip("重力加速度（米 / 秒²，负数往下）。")]
        [SerializeField] float _gravity = -20f;

        [Tooltip("转身速度（度 / 秒）：角色朝移动的方向转。")]
        [SerializeField] float _turnSpeed = 720f;

        [Tooltip("移动方向参照的镜头（主相机）。空 = 用 Camera.main。")]
        [SerializeField] Transform _view;

        [Tooltip("跳的时候放的声音（玩法音效，3D，跟着角色）。")]
        [SoundName(SoundKind.Sfx)] [SerializeField] string _jumpSound = "SandboxJump";

        [Tooltip("按了攻击、互动时飘的那行字停多久（秒）。")]
        [Min(0.1f)] [SerializeField] float _feedbackSeconds = 1f;

        CharacterController _controller;
        float _verticalSpeed;

        /// <summary>跳了几次（测试看）。</summary>
        public int Jumps { get; private set; }

        public bool IsGrounded => _controller != null && _controller.isGrounded;

        void Awake() => _controller = GetComponent<CharacterController>();

        void Update()
        {
            float dt = Time.deltaTime;
            if (dt <= 0f) return; // 暂停时不动

            var move = GameInput.Move;
            var horizontal = Vector3.zero;
            if (move != Vector2.zero)
            {
                var view = _view != null ? _view : Camera.main != null ? Camera.main.transform : null;
                var forward = view != null ? Vector3.ProjectOnPlane(view.forward, Vector3.up) : Vector3.forward;
                if (forward.sqrMagnitude < 1e-4f) forward = view != null ? Vector3.ProjectOnPlane(view.up, Vector3.up) : Vector3.forward; // 正上方往下看
                forward.Normalize();
                var right = Vector3.Cross(Vector3.up, forward);
                horizontal = (forward * move.y + right * move.x) * _moveSpeed;
                var facing = Quaternion.LookRotation(horizontal.normalized, Vector3.up);
                transform.rotation = Quaternion.RotateTowards(transform.rotation, facing, _turnSpeed * dt);
            }

            if (_controller.isGrounded)
            {
                if (_verticalSpeed < 0f) _verticalSpeed = -2f; // 贴住地面
                if (GameInput.JumpPressed)
                {
                    _verticalSpeed = Mathf.Sqrt(-2f * _gravity * _jumpHeight);
                    Jumps++;
                    GameAudio.Play(_jumpSound, transform);
                }
            }
            if (GameInput.AttackPressed) NoticeCenter.Show("Attack", _feedbackSeconds);
            if (GameInput.InteractPressed) NoticeCenter.Show("Interact", _feedbackSeconds);

            _verticalSpeed += _gravity * dt;
            _controller.Move((horizontal + Vector3.up * _verticalSpeed) * dt);
        }
    }
}
