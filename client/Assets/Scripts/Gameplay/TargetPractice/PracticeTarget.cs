using System;
using JunoFramework.Core.Pooling;
using UnityEngine;

namespace JunoFramework.Gameplay.TargetPractice
{
    /// <summary>
    /// 打靶的靶子：横着匀速飞过屏幕，飞出边界时让场景入口收回。
    /// 靶子（Char/PracticeTarget，池化）：取出后由 TargetPracticeEntry.Launch 设定速度，横向匀速移动，飞出边界时通知入口收回。
    /// 晃动动画在子物体 Visual 的 Animator 上（和根节点的移动互不干扰），取出时由 PooledEffect 重置；碰撞体在根节点上，用来点击判定。
    /// </summary>
    public sealed class PracticeTarget : MonoBehaviour, IPoolable
    {
        Vector3 _velocity;
        float _limitX;
        Action<PracticeTarget> _onLeft;

        /// <summary>每次取出加一：子弹飞行途中靶子被收回又被重新取出时，用它认出"已经不是原来那个靶子了"。</summary>
        public int SpawnId { get; private set; }

        public bool IsActive => isActiveAndEnabled;

        public void Launch(Vector3 velocity, float limitX, Action<PracticeTarget> onLeft)
        {
            _velocity = velocity;
            _limitX = limitX;
            _onLeft = onLeft;
        }

        public void OnSpawn()
        {
            SpawnId++;
            _velocity = Vector3.zero;
            _onLeft = null;
        }

        public void OnDespawn()
        {
            _velocity = Vector3.zero;
            _onLeft = null;
        }

        void Update()
        {
            if (_velocity == Vector3.zero) return;
            var position = transform.position + _velocity * Time.deltaTime;
            transform.position = position;
            if (Mathf.Abs(position.x) > _limitX) _onLeft?.Invoke(this);
        }
    }
}
