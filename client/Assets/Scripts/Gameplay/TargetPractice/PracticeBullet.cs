using System;
using JunoFramework.Core.Pooling;
using UnityEngine;

namespace JunoFramework.Gameplay.TargetPractice
{
    /// <summary>
    /// 打靶的子弹：飞向点中的靶子或空地，到了让场景入口判定打没打中。
    /// 子弹（FX/PracticeBullet，池化，带拖尾）：飞向瞄准的靶子（靶子会动，所以每帧追它的当前位置）或点击的空地，
    /// 到达后通知入口判定。拖尾由 PooledEffect 在取出时清空。
    /// </summary>
    public sealed class PracticeBullet : MonoBehaviour, IPoolable
    {
        Vector3 _point;
        PracticeTarget _target;
        int _targetSpawnId;
        float _speed;
        Action<PracticeBullet, PracticeTarget> _onArrive;

        public void Launch(Vector3 point, PracticeTarget target, float speed, Action<PracticeBullet, PracticeTarget> onArrive)
        {
            _point = point;
            _target = target;
            _targetSpawnId = target != null ? target.SpawnId : 0;
            _speed = speed;
            _onArrive = onArrive;
        }

        public void OnSpawn() => Clear();

        public void OnDespawn() => Clear();

        void Update()
        {
            if (_onArrive == null) return;
            // 瞄准的靶子还是同一个、还在场上时追它的当前位置；否则飞到它最后出现的位置（按打空处理）。
            if (_target != null)
            {
                if (_target.IsActive && _target.SpawnId == _targetSpawnId) _point = _target.transform.position;
                else _target = null;
            }

            var position = Vector3.MoveTowards(transform.position, _point, _speed * Time.deltaTime);
            transform.position = position;
            if ((position - _point).sqrMagnitude > 0.0001f) return;

            var onArrive = _onArrive;
            var target = _target;
            _onArrive = null;
            onArrive(this, target);
        }

        void Clear()
        {
            _target = null;
            _onArrive = null;
        }
    }
}
