using UnityEngine;

namespace JunoFramework.Dev
{
    /// <summary>测量工具 Gameplay Code Benchmark 随包那份里的一个"敌人"：每帧找玩家、追、攻击、回家。随包那一份，见 GameplayBenchAot。玩家位置、这一帧的时间、射线检测的层由测量工具每帧写进静态字段。</summary>
    public sealed class GameplayBenchEnemyAot : MonoBehaviour
    {
        public static Vector3 Player;
        public static float DeltaTime;
        public static int SightMask;

        static readonly int SpeedHash = Animator.StringToHash("Speed");
        static readonly int AttackHash = Animator.StringToHash("Attack");

        const float SightRange = 12f;
        const float AttackRange = 1.8f;
        const float AttackTime = 0.8f;
        const float MoveSpeed = 3.5f;
        const float ReturnSpeedFactor = 0.6f;
        const float TurnDegreesPerSecond = 360f;
        const float Acceleration = 10f;
        const float EyeHeight = 1.5f;
        const float TargetHeight = 1f;

        enum State
        {
            Idle,
            Chase,
            Attack,
            Return,
        }

        Transform _transform;
        Animator _animator;
        Vector3 _home;
        State _state;
        float _timer;
        float _speed;

        public void Init(Vector3 home)
        {
            _transform = transform;
            _animator = GetComponent<Animator>();
            _home = home;
            ResetToHome();
        }

        public void ResetToHome()
        {
            _transform.SetPositionAndRotation(_home, Quaternion.identity);
            _state = State.Idle;
            _timer = 0f;
            _speed = 0f;
        }

        /// <summary>组件开着时每个敌人自己推进；集中驱动时测量工具把组件关掉、由 TickAll 调 Step。</summary>
        void Update() => Step();

        public void Step()
        {
            float dt = DeltaTime;
            var position = _transform.position;
            var toPlayer = Player - position;
            toPlayer.y = 0f;
            float distance = toPlayer.magnitude;

            bool canSee = false;
            if (distance < SightRange)
            {
                var eye = position + Vector3.up * EyeHeight;
                var toTarget = Player + Vector3.up * TargetHeight - eye;
                float length = toTarget.magnitude;
                canSee = length < 0.001f || !Physics.Raycast(eye, toTarget / length, length, SightMask);
            }

            var target = position;
            float wantedSpeed = 0f;
            bool attacking = false;
            switch (_state)
            {
                case State.Idle:
                    if (canSee) _state = State.Chase;
                    break;
                case State.Chase:
                    if (!canSee)
                    {
                        _state = State.Return;
                    }
                    else if (distance < AttackRange)
                    {
                        _state = State.Attack;
                        _timer = AttackTime;
                    }
                    else
                    {
                        target = Player;
                        wantedSpeed = MoveSpeed;
                    }
                    break;
                case State.Attack:
                    attacking = true;
                    _timer -= dt;
                    if (_timer <= 0f)
                    {
                        if (distance < AttackRange) _timer = AttackTime;
                        else _state = State.Chase;
                    }
                    break;
                case State.Return:
                    if (canSee)
                    {
                        _state = State.Chase;
                    }
                    else if ((_home - position).sqrMagnitude < 0.04f)
                    {
                        _state = State.Idle;
                    }
                    else
                    {
                        target = _home;
                        wantedSpeed = MoveSpeed * ReturnSpeedFactor;
                    }
                    break;
            }

            _speed = Mathf.MoveTowards(_speed, wantedSpeed, Acceleration * dt);
            var move = target - position;
            move.y = 0f;
            float remaining = move.magnitude;
            if (_speed > 0f && remaining > 0.001f)
            {
                var step = move / remaining * Mathf.Min(_speed * dt, remaining);
                var rotation = Quaternion.RotateTowards(_transform.rotation, Quaternion.LookRotation(move), TurnDegreesPerSecond * dt);
                _transform.SetPositionAndRotation(position + step, rotation);
            }

            _animator.SetFloat(SpeedHash, _speed);
            _animator.SetBool(AttackHash, attacking);
        }
    }
}
