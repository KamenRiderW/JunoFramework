using System;
using System.Collections.Generic;
using System.Threading;
using Cysharp.Threading.Tasks;
using JunoFramework.Core.Events;
using JunoFramework.Game;
using UnityEngine;

namespace JunoFramework.Tests
{
    /// <summary>
    /// 冒烟测试的 EventBus 组：测事件的订阅、发出和注销，处理函数出错互不影响，生命周期结束自动注销。
    /// 测的是：订阅 / 发布 / 注销、异常隔离、分发中增删订阅、嵌套和递归保护、
    /// 生命周期绑定（CancellationToken、AssetScope、MonoBehaviour 销毁）、对象销毁了没注销、Post 之后的帧才分发、别的线程 Post、追踪信息。
    /// 用自建的 EventBus 实例，不碰 EventBus.Global。不挂在场景里：Run Smoke Tests 会自动跑；也可以从 Boot 启动后
    /// new GameObject("EventBusSmokeTest").AddComponent&lt;EventBusSmokeTest&gt;()（要 Services 就绪：用了 AssetScope）。
    /// 结果看 Console 里的 [EventBusSmokeTest] 日志。预期的额外日志：2 条 [Events] 错误（处理函数抛异常、嵌套过深），
    /// 1 条 [Events] 警告（对象销毁了没注销）。WebGL 上没有线程，少两项。
    /// </summary>
    public class EventBusSmokeTest : MonoBehaviour
    {
        const string Tag = "[EventBusSmokeTest]";

        public sealed class Ping
        {
            public Ping(int value) => Value = value;
            public int Value { get; }
        }

        public sealed class Pong
        {
        }

        struct Tick
        {
            public int N;
        }

        async void Start()
        {
            DontDestroyOnLoad(gameObject);
            try
            {
#if UNITY_EDITOR
                Application.runInBackground = true;
#endif
                if (!Services.IsReady)
                {
                    Debug.LogError("[EventBusSmokeTest] FAIL: start Play from the Boot scene first");
                    return;
                }

                PublishAndSubscribe();
                OrderAndDispose();
                ExceptionIsolation();
                ChangesDuringDispatch();
                NestedAndRecursion();
                await Lifetimes();
                await DestroyedTarget();
                await PostInLaterFrames();
#if !UNITY_WEBGL || UNITY_EDITOR
                await PostFromAnotherThread();
#endif
                Tracing();

                Debug.Log("[EventBusSmokeTest] DONE");
            }
            catch (Exception e)
            {
                Debug.LogError($"[EventBusSmokeTest] FAIL: unexpected exception {e}");
            }
            finally
            {
                Destroy(gameObject);
            }
        }

        static void PublishAndSubscribe()
        {
            Debug.Log("[EventBusSmokeTest] -- PublishAndSubscribe");
            var bus = new EventBus("Test");
            var received = new List<Ping>();
            bus.Subscribe<Ping>(received.Add);
            var ping = new Ping(7);
            bus.Publish(ping);
            Check(received.Count == 1 && received[0] == ping, "a subscriber receives the published object itself, once");

            int ticks = 0;
            bus.Subscribe<Tick>(t => ticks += t.N);
            bus.Publish(new Tick { N = 3 });
            Check(ticks == 3, "value-type events work too");

            int pongs = 0;
            bus.Subscribe<Pong>(_ => pongs++);
            bus.Publish(new Ping(8));
            var empty = new EventBus("Empty");
            empty.Publish(new Pong());
            Check(pongs == 0 && received.Count == 2 && empty.PublishCount<Pong>() == 1 && empty.SubscriberCount<Pong>() == 0,
                "events go only to subscribers of that type; publishing without subscribers is fine (only counted)");
        }

        static void OrderAndDispose()
        {
            Debug.Log("[EventBusSmokeTest] -- OrderAndDispose");
            var bus = new EventBus("Test");
            var order = new List<string>();
            bus.Subscribe<Ping>(_ => order.Add("a"));
            var b = bus.Subscribe<Ping>(_ => order.Add("b"));
            bus.Subscribe<Ping>(_ => order.Add("c"));
            bus.Publish(new Ping(1));
            Check(string.Join("", order) == "abc", $"handlers are called in subscription order ({string.Join("", order)})");

            order.Clear();
            b.Dispose();
            b.Dispose();
            bus.Publish(new Ping(2));
            Check(string.Join("", order) == "ac" && bus.SubscriberCount<Ping>() == 2,
                "Dispose unsubscribes (a second Dispose does nothing); the subscriber count drops");

            int calls = 0;
            Action<Ping> handler = _ => calls++;
            var first = bus.Subscribe(handler);
            bus.Subscribe(handler);
            bus.Publish(new Ping(3));
            first.Dispose();
            bus.Publish(new Ping(4));
            Check(calls == 3, "the same handler subscribed twice is called twice; each subscription is disposed separately");
        }

        static void ExceptionIsolation()
        {
            Debug.Log("[EventBusSmokeTest] -- ExceptionIsolation (expect 1 [Events] error)");
            var bus = new EventBus("Test");
            bool after = false;
            bus.Subscribe<Ping>(_ => throw new InvalidOperationException("expected test exception from an event handler"));
            bus.Subscribe<Ping>(_ => after = true);
            bool threw = false;
            try { bus.Publish(new Ping(1)); }
            catch (Exception) { threw = true; }
            var last = Last(bus);
            Check(after && !threw && last.Handlers == 2 && last.Failures == 1,
                "a throwing handler is logged; the next handler still runs and Publish does not throw");
        }

        static void ChangesDuringDispatch()
        {
            Debug.Log("[EventBusSmokeTest] -- ChangesDuringDispatch");
            var bus = new EventBus("Test");
            int late = 0;
            bool added = false;
            bus.Subscribe<Ping>(_ =>
            {
                if (added) return;
                added = true;
                bus.Subscribe<Ping>(__ => late++);
            });
            bus.Publish(new Ping(1));
            int afterFirst = late;
            bus.Publish(new Ping(2));
            Check(afterFirst == 0 && late == 1, "a subscription added during dispatch does not get that event, only later ones");

            var bus2 = new EventBus("Test2");
            var order = new List<string>();
            IDisposable second = null;
            bus2.Subscribe<Ping>(_ =>
            {
                order.Add("a");
                second.Dispose();
            });
            second = bus2.Subscribe<Ping>(_ => order.Add("b"));
            IDisposable self = null;
            self = bus2.Subscribe<Ping>(_ =>
            {
                order.Add("c");
                self.Dispose();
            });
            bus2.Publish(new Ping(1));
            bus2.Publish(new Ping(2));
            Check(string.Join("", order) == "aca" && bus2.SubscriberCount<Ping>() == 1,
                $"disposing during dispatch takes effect at once: a later handler is skipped, a handler can dispose itself ({string.Join("", order)})");
        }

        static void NestedAndRecursion()
        {
            Debug.Log("[EventBusSmokeTest] -- NestedAndRecursion (expect 1 [Events] error)");
            var bus = new EventBus("Test");
            var order = new List<string>();
            bus.Subscribe<Ping>(_ =>
            {
                order.Add("ping-start");
                bus.Publish(new Pong());
                order.Add("ping-end");
            });
            bus.Subscribe<Pong>(_ => order.Add("pong"));
            bus.Publish(new Ping(1));
            var recent = bus.Recent;
            Check(string.Join(",", order) == "ping-start,pong,ping-end" && recent.Count == 2 && recent[0].Type == typeof(Ping) && recent[0].Depth == 0
                  && recent[1].Type == typeof(Pong) && recent[1].Depth == 1,
                "a handler can publish another event; it is dispatched immediately (nested, depth 1 in the trace)");

            var loop = new EventBus("Loop");
            int calls = 0;
            loop.Subscribe<Ping>(p =>
            {
                calls++;
                loop.Publish(new Ping(p.Value + 1));
            });
            loop.Publish(new Ping(0));
            bool pong = false;
            loop.Subscribe<Pong>(_ => pong = true);
            loop.Publish(new Pong()); // 嵌套层数已经恢复，照样能分发
            Check(calls == EventBus.MaxDispatchDepth && pong,
                $"endless re-publishing stops at {EventBus.MaxDispatchDepth} levels with an error; the bus still works afterwards ({calls})");
        }

        async UniTask Lifetimes()
        {
            Debug.Log("[EventBusSmokeTest] -- Lifetimes");
            var bus = new EventBus("Test");
            int calls = 0;
            var cts = new CancellationTokenSource();
            bus.Subscribe<Ping>(_ => calls++, cts.Token);
            bus.Publish(new Ping(1));
            cts.Cancel();
            bus.Publish(new Ping(2));
            Check(calls == 1 && bus.SubscriberCount<Ping>() == 0, "a subscription bound to a CancellationToken is removed when it is cancelled");
            cts.Dispose();

            var scope = Services.Assets.CreateScope("EventBusSmokeTest");
            int scoped = 0;
            bus.Subscribe<Ping>(_ => scoped++, scope.Token);
            bus.Publish(new Ping(3));
            scope.Dispose();
            bus.Publish(new Ping(4));
            Check(scoped == 1 && bus.SubscriberCount<Ping>() == 0, "a subscription bound to AssetScope.Token is removed when the scope is disposed");

            var go = new GameObject("EventTestListener");
            var listener = go.AddComponent<EventTestListener>();
            listener.SubscribeWithLifetime(bus);
            bus.Publish(new Ping(5));
            int before = listener.Received;
            Destroy(go);
            await UniTask.NextFrame(); // Destroy 在帧末才真正销毁
            bus.Publish(new Ping(6));
            Check(before == 1 && bus.SubscriberCount<Ping>() == 0 && go == null,
                "a subscription bound to destroyCancellationToken is removed when the MonoBehaviour is destroyed");

            var cancelled = new CancellationToken(true);
            var token = bus.Subscribe<Ping>(_ => calls++, cancelled);
            bus.Publish(new Ping(7));
            token.Dispose();
            Check(calls == 1 && bus.SubscriberCount<Ping>() == 0, "subscribing with an already cancelled lifetime does nothing");
        }

        async UniTask DestroyedTarget()
        {
            Debug.Log("[EventBusSmokeTest] -- DestroyedTarget (expect 1 [Events] warning)");
            var bus = new EventBus("Test");
            var go = new GameObject("EventTestListener");
            var listener = go.AddComponent<EventTestListener>();
            listener.SubscribeWithoutLifetime(bus);
            Destroy(go);
            await UniTask.NextFrame();
            bus.Publish(new Ping(1));
            var last = Last(bus);
            Check(bus.SubscriberCount<Ping>() == 0 && last.Handlers == 0,
                "a forgotten handler whose object was destroyed is not called; it is removed with a warning");
        }

        async UniTask PostInLaterFrames()
        {
            Debug.Log("[EventBusSmokeTest] -- PostInLaterFrames");
            var bus = new EventBus("Test");
            var received = new List<(int Value, int Frame)>();
            bus.Subscribe<Ping>(p => received.Add((p.Value, Time.frameCount)));
            int postFrame = Time.frameCount;
            bus.Post(new Ping(1));
            bus.Post(new Ping(2));
            bus.Post(new Ping(3));
            Check(received.Count == 0 && bus.PendingPostCount == 3, "Post does not dispatch synchronously; the events wait in the queue");

            await SmokeTest.WaitUntil(Tag, () => received.Count == 3, 1f);
            Check(received.Count == 3 && received[0].Value == 1 && received[1].Value == 2 && received[2].Value == 3
                  && received[0].Frame > postFrame && bus.PendingPostCount == 0 && Last(bus).Posted,
                $"posted events are dispatched in a later frame, in order (posted in frame {postFrame}, dispatched in frame {(received.Count > 0 ? received[0].Frame : -1)})");

            // 分发 Post 的事件时又 Post：不在同一次里分发，到之后的帧。
            var bus2 = new EventBus("Test2");
            var frames = new List<int>();
            bus2.Subscribe<Ping>(p =>
            {
                frames.Add(Time.frameCount);
                if (p.Value == 1) bus2.Post(new Ping(2));
            });
            bus2.Post(new Ping(1));
            await SmokeTest.WaitUntil(Tag, () => frames.Count == 2, 1f);
            Check(frames.Count == 2 && frames[1] > frames[0], "an event posted while dispatching posted events is dispatched in a later frame");
        }

        async UniTask PostFromAnotherThread()
        {
            Debug.Log("[EventBusSmokeTest] -- PostFromAnotherThread");
            var bus = new EventBus("Test");
            int mainThread = Thread.CurrentThread.ManagedThreadId;
            int handlerThread = -1;
            bus.Subscribe<Ping>(_ => handlerThread = Thread.CurrentThread.ManagedThreadId);
            int workerThread = -1;
            bool publishThrew = false, subscribeThrew = false;
            var thread = new Thread(() =>
            {
                workerThread = Thread.CurrentThread.ManagedThreadId;
                bus.Post(new Ping(1));
                try { bus.Publish(new Ping(2)); }
                catch (InvalidOperationException) { publishThrew = true; }
                try { bus.Subscribe<Ping>(_ => { }); }
                catch (InvalidOperationException) { subscribeThrew = true; }
            });
            thread.Start();
            thread.Join();
            await SmokeTest.WaitUntil(Tag, () => handlerThread != -1, 1f);
            Check(handlerThread == mainThread && workerThread != mainThread,
                "an event posted from another thread is dispatched on the main thread");
            Check(publishThrew && subscribeThrew && bus.PublishCount<Ping>() == 1,
                "Publish and Subscribe from another thread throw InvalidOperationException (use Post)");
        }

        static void Tracing()
        {
            Debug.Log("[EventBusSmokeTest] -- Tracing");
            var bus = new EventBus("Trace");
            var token = bus.Subscribe<Ping>(OnPingForTrace);
            bus.Subscribe<Ping>(_ => { });
            bus.Publish(new Ping(1));
            bus.Publish(new Pong());
            string text = bus.Describe();
            Check(bus.SubscriberCount<Ping>() == 2 && bus.PublishCount<Ping>() == 1 && bus.PublishCount<Pong>() == 1
                  && text.Contains("Ping: 2 / 1") && text.Contains("Pong: 0 / 1") && text.Contains(nameof(OnPingForTrace)),
                "Describe lists each event type with subscribers / published and the handler names");
            token.Dispose();

            for (int i = 0; i < EventBus.RecentCapacity + 5; i++) bus.Publish(new Ping(i));
            var recent = bus.Recent;
            bool ordered = true;
            for (int i = 1; i < recent.Count; i++) ordered &= recent[i].Sequence == recent[i - 1].Sequence + 1;
            Check(recent.Count == EventBus.RecentCapacity && ordered && recent[recent.Count - 1].Sequence == EventBus.RecentCapacity + 7
                  && recent[recent.Count - 1].Handlers == 1 && !recent[recent.Count - 1].Posted,
                $"Recent keeps the last {EventBus.RecentCapacity} dispatches in order, with handler counts");
        }

        static void OnPingForTrace(Ping ping)
        {
        }

        static EventRecord Last(EventBus bus)
        {
            var recent = bus.Recent;
            return recent.Count > 0 ? recent[recent.Count - 1] : default;
        }

        static void Check(bool ok, string message) => SmokeTest.Check(Tag, ok, message);
    }
}
