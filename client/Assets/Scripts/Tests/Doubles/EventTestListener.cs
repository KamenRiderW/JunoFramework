using System;
using JunoFramework.Core.Events;
using UnityEngine;

namespace JunoFramework.Tests
{
    /// <summary>
    /// 冒烟测试 EventBus、Observable 两组用的监听者：一种跟着物体的生命周期订阅，一种忘了取消，看物体销毁以后各会怎样。
    /// EventBusSmokeTest、ObservableSmokeTest 用的监听者：测"绑定 destroyCancellationToken 自动注销"和"对象销毁了没注销"
    /// （事件的订阅、可观察数据的绑定各一套）。
    /// </summary>
    public sealed class EventTestListener : MonoBehaviour
    {
        public int Received { get; private set; }

        /// <summary>可观察数据的回调被调了几次。</summary>
        public int ValueCalls { get; private set; }

        /// <summary>绑定这个物体的生命周期（正确的写法）。</summary>
        public IDisposable BindWithLifetime(IReadOnlyObservableValue<int> value) => value.Bind(OnValue, destroyCancellationToken);

        /// <summary>不绑定生命周期、也不保存凭证（忘了解绑的写法）。</summary>
        public void BindWithoutLifetime(IReadOnlyObservableValue<int> value) => value.Bind(OnValue, System.Threading.CancellationToken.None);

        void OnValue(int value) => ValueCalls++;

        /// <summary>绑定这个物体的生命周期订阅（正确的写法）。</summary>
        public IDisposable SubscribeWithLifetime(EventBus bus) => bus.Subscribe<EventBusSmokeTest.Ping>(OnPing, destroyCancellationToken);

        /// <summary>不绑定生命周期、也不保存凭证（忘了注销的写法）。</summary>
        public void SubscribeWithoutLifetime(EventBus bus) => bus.Subscribe<EventBusSmokeTest.Ping>(OnPing);

        void OnPing(EventBusSmokeTest.Ping ping) => Received++;
    }
}
