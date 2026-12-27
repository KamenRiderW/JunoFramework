namespace JunoFramework.Core.Pooling
{
    /// <summary>
    /// 池化物体取出、放回时的回调：物体上的脚本实现它，取出时重置自己的状态。
    /// 挂在池化实例（或其子物体）上。池在实例化时缓存这些组件，运行时不再 GetComponent。
    /// 顺序：Get 时先激活（Awake / OnEnable 先执行），再调用 OnSpawn；Release 时先把实例标记为已入池、从活动集摘出，
    /// 再调用 OnDespawn，最后停用并挂回池的根节点（所以 OnDespawn 里 IsInPool 已经是 true）。
    /// 回调里自归还：池 Release 触发的 OnDespawn / OnDisable 里的 Release 是 no-op（不会重复入池）；OnSpawn / OnEnable 里 Release
    /// 表示“这次取用作废”，池会换实例重试，重试完仍取不到时 Get 返回 null 并打 [Pool] 错误——不要在取出回调里 Release。
    /// 重置粒子、拖尾、刚体速度、动画状态等都写在 OnSpawn 里，池只做通用的 Transform 重置，不会替你做这些。
    /// </summary>
    public interface IPoolable
    {
        void OnSpawn();
        void OnDespawn();
    }
}
