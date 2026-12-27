namespace JunoFramework.Core.Pooling
{
    /// <summary>
    /// 对象池的设置：池里最多留几个闲着的物体。
    /// </summary>
    public sealed class PoolOptions
    {
        /// <summary>池里最多保留多少个闲置实例，超出的在归还时直接销毁。小于等于 0 表示不限。</summary>
        public int MaxInactive = 64;
    }
}
