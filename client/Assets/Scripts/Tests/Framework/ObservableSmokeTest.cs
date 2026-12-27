using System;
using System.Collections.Generic;
using System.Threading;
using Cysharp.Threading.Tasks;
using JunoFramework.Core.Events;
using JunoFramework.Game;
using Unity.Profiling;
using UnityEngine;

namespace JunoFramework.Tests
{
    /// <summary>
    /// 冒烟测试的 Observable 组：测可观察的数据绑定后马上通知一次、值变了才通知、生命周期结束自动解绑。
    /// 测的是 ObservableValue 和 EventBus.Post(e, beforeDispatch)；细项：
    /// 绑定马上调一次、值没变不通知、比较器、按顺序调和解绑、生命周期结束自动解绑、回调抛异常不影响别的、通知中增删绑定、通知中又改值、
    /// 停不下来时报错、对象销毁了没解绑、改值不分配内存；Post 的 beforeDispatch 和事件同一次分发、按 Post 的顺序、抛异常照样分发；
    /// PostIf 返回 false 时作废、抛异常照样分发。
    /// 不碰 EventBus.Global。Run Smoke Tests 自动跑。预期的额外日志：4 条 [Events] 错误（回调抛异常、通知停不下来、Post 和 PostIf 的 beforeDispatch 抛异常），
    /// 1 条 [Events] 警告（对象销毁了没解绑）。所有平台 17 项。
    /// </summary>
    public class ObservableSmokeTest : MonoBehaviour
    {
        const string Tag = "[ObservableSmokeTest]";

        public sealed class Ping
        {
            public Ping(int value) => Value = value;
            public int Value { get; }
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
                    Debug.LogError($"{Tag} FAIL: start Play from the Boot scene first");
                    return;
                }

                BindAndSet();
                OrderAndDispose();
                Lifetimes();
                ExceptionIsolation();
                ChangesDuringNotify();
                await DestroyedTarget();
                NoAllocations();
                await PostWithBeforeDispatch();

                Debug.Log($"{Tag} DONE");
            }
            catch (Exception e)
            {
                Debug.LogError($"{Tag} FAIL: unexpected exception {e}");
            }
            finally
            {
                Destroy(gameObject);
            }
        }

        static void Check(bool ok, string message) => SmokeTest.Check(Tag, ok, message);

        static void BindAndSet()
        {
            Debug.Log($"{Tag} -- BindAndSet");
            var value = new ObservableValue<int>(5, "Test.Int");
            var seen = new List<int>();
            value.Bind(seen.Add, CancellationToken.None);
            Check(seen.Count == 1 && seen[0] == 5 && value.Value == 5, "Bind calls the handler at once with the current value");

            bool changed = value.Set(7);
            bool same = value.Set(7);
            value.Value = 8;
            Check(changed && !same && string.Join(",", seen) == "5,7,8", $"each change notifies once with the new value; setting the same value does not ({string.Join(",", seen)})");

            var flag = new ObservableValue<bool>(false, "Test.Bool");
            var flags = new List<bool>();
            flag.Bind(flags.Add, CancellationToken.None);
            flag.Value = true;
            flag.Value = true;
            var text = new ObservableValue<string>("a", "Test.Text", StringComparer.OrdinalIgnoreCase);
            int textCalls = 0;
            text.Bind(_ => textCalls++, CancellationToken.None);
            bool caseOnly = text.Set("A");
            bool other = text.Set("b");
            Check(string.Join(",", flags) == "False,True" && !caseOnly && other && textCalls == 2 && text.Value == "b",
                "a bool works the same; with a comparer, a value it calls equal (case only) does not notify");
        }

        static void OrderAndDispose()
        {
            Debug.Log($"{Tag} -- OrderAndDispose");
            var value = new ObservableValue<int>(0, "Test.Order");
            var order = new List<string>();
            value.Bind(_ => order.Add("a"), CancellationToken.None);
            var b = value.Bind(_ => order.Add("b"), CancellationToken.None);
            value.Bind(_ => order.Add("c"), CancellationToken.None);
            order.Clear();
            value.Value = 1;
            Check(string.Join("", order) == "abc" && value.BindingCount == 3, $"bindings are called in the order they were added ({string.Join("", order)})");

            order.Clear();
            b.Dispose();
            b.Dispose();
            value.Value = 2;
            Check(string.Join("", order) == "ac" && value.BindingCount == 2, "Dispose unbinds (a second Dispose does nothing); the binding count drops");
        }

        static void Lifetimes()
        {
            Debug.Log($"{Tag} -- Lifetimes");
            var value = new ObservableValue<int>(0, "Test.Lifetime");
            int calls = 0;
            using (var lifetime = new CancellationTokenSource())
            {
                value.Bind(_ => calls++, lifetime.Token);
                value.Value = 1;
                lifetime.Cancel();
            }
            value.Value = 2;
            int callsAfterCancel = calls;
            int cancelledCalls = 0;
            using (var cancelled = new CancellationTokenSource())
            {
                cancelled.Cancel();
                value.Bind(_ => cancelledCalls++, cancelled.Token).Dispose();
            }
            value.Value = 3;
            Check(callsAfterCancel == 2 && cancelledCalls == 0 && value.BindingCount == 0,
                "a binding ends when its lifetime is cancelled; with an already cancelled lifetime Bind neither binds nor calls");
        }

        static void ExceptionIsolation()
        {
            Debug.Log($"{Tag} -- ExceptionIsolation (expect 1 [Events] error)");
            var value = new ObservableValue<int>(0, "Test.Throws");
            bool armed = false, after = false, threw = false;
            value.Bind(v =>
            {
                if (armed) throw new InvalidOperationException("expected test exception from a binding");
            }, CancellationToken.None);
            value.Bind(_ => after = true, CancellationToken.None);
            armed = true;
            after = false;
            try { value.Value = 1; }
            catch (Exception) { threw = true; }
            Check(after && !threw && value.BindingCount == 2, "a binding that throws is logged; the others are still called and Set does not throw");
        }

        static void ChangesDuringNotify()
        {
            Debug.Log($"{Tag} -- ChangesDuringNotify (expect 1 [Events] error)");
            var value = new ObservableValue<int>(0, "Test.Changes");
            var added = new List<int>();
            IDisposable late = null;
            bool lateCalled = false;
            value.Bind(v =>
            {
                if (v == 1)
                {
                    value.Bind(added.Add, CancellationToken.None); // 新加的：马上调一次（1），这一轮不再调
                    late?.Dispose(); // 后面的：解绑立刻生效
                }
            }, CancellationToken.None);
            late = value.Bind(v => lateCalled |= v == 1, CancellationToken.None);
            value.Value = 1;
            Check(string.Join(",", added) == "1" && !lateCalled && value.BindingCount == 2,
                "during a notification a new binding gets only its own first call and a binding disposed before its turn is skipped");

            var chain = new ObservableValue<int>(0, "Test.Chain");
            var seen = new List<int>();
            chain.Bind(v =>
            {
                if (v == 1) chain.Value = 2; // 回调里又改了值
            }, CancellationToken.None);
            chain.Bind(seen.Add, CancellationToken.None);
            chain.Value = 1;
            Check(chain.Value == 2 && string.Join(",", seen) == "0,1,2",
                $"setting the value inside a binding finishes this round, then notifies everyone again with the latest value ({string.Join(",", seen)})");

            var loop = new ObservableValue<int>(0, "Test.Loop");
            int rounds = 0;
            bool looping = false;
            loop.Bind(v =>
            {
                if (!looping) return;
                rounds++;
                loop.Value = v + 1; // 停不下来
            }, CancellationToken.None);
            looping = true;
            bool threw = false;
            try { loop.Value = 100; }
            catch (Exception) { threw = true; }
            Check(!threw && rounds == ObservableValue<int>.MaxRounds, $"bindings that keep setting the value stop after {ObservableValue<int>.MaxRounds} rounds with an [Events] error ({rounds})");
        }

        static async UniTask DestroyedTarget()
        {
            Debug.Log($"{Tag} -- DestroyedTarget (expect 1 [Events] warning)");
            var value = new ObservableValue<int>(0, "Test.Destroyed");
            var forgotten = new GameObject("ObservableSmokeTest Forgotten").AddComponent<EventTestListener>();
            forgotten.BindWithoutLifetime(value); // 方法组、没给生命周期
            int callsBefore = forgotten.ValueCalls;
            Destroy(forgotten.gameObject);
            await UniTask.NextFrame();
            value.Value = 1;
            Check(value.BindingCount == 0 && callsBefore == 1 && forgotten.ValueCalls == callsBefore,
                "a binding whose object was destroyed without unbinding is removed on the next change without being called (with an [Events] warning)");

            var bound = new GameObject("ObservableSmokeTest Bound").AddComponent<EventTestListener>();
            bound.BindWithLifetime(value);
            bool boundNow = value.BindingCount == 1 && bound.ValueCalls == 1;
            Destroy(bound.gameObject);
            await UniTask.NextFrame();
            Check(boundNow && value.BindingCount == 0, "binding with the object's destroyCancellationToken ends when it is destroyed");
        }

        static void NoAllocations()
        {
            Debug.Log($"{Tag} -- NoAllocations");
            // 量法同 Audio3DSmokeTest.NoAllocations：同一帧里前后读 "GC Allocated In Frame"，别的线程恰好分配时最多试三遍。
            var value = new ObservableValue<int>(0, "Test.Alloc");
            int sum = 0;
            for (int i = 0; i < 4; i++) value.Bind(v => sum += v, CancellationToken.None);
            for (int i = 0; i < 10; i++) value.Value = i; // 先跑热
            const int Sets = 2000;
            using var recorder = ProfilerRecorder.StartNew(ProfilerCategory.Memory, "GC Allocated In Frame");
            long allocated = -1;
            int attempts = 0;
            while (attempts < 3 && allocated != 0)
            {
                attempts++;
                long before = recorder.CurrentValue;
                for (int i = 0; i < Sets; i++) value.Value = i + 1000 * attempts;
                allocated = recorder.CurrentValue - before;
            }
            long probeBefore = recorder.CurrentValue;
            var probe = new object[1000];
            for (int i = 0; i < probe.Length; i++) probe[i] = new byte[100];
            bool measurable = recorder.Valid && recorder.CurrentValue - probeBefore >= 100000;
            GC.KeepAlive(probe);
            Check(measurable && allocated == 0 && sum != 0,
                $"{Sets} changes notifying 4 bindings allocate no managed memory ({allocated} bytes on attempt {attempts}; the counter moves for 1000 arrays of 100 bytes {measurable})");
        }

        static async UniTask PostWithBeforeDispatch()
        {
            Debug.Log($"{Tag} -- PostWithBeforeDispatch (expect 2 [Events] errors)");
            var bus = new EventBus("ObservableTest");
            var state = new ObservableValue<int>(0, "Test.State");
            var log = new List<string>();
            state.Bind(v => log.Add("bound " + v), CancellationToken.None);
            bus.Subscribe<Ping>(p => log.Add($"handler {p.Value} sees {state.Value}"));
            log.Clear();

            bus.Post(new Ping(1), () => state.Value = 1);
            bus.Post(new Ping(2));
            bus.Post(new Ping(3), () => state.Value = 3);
            bool notYet = log.Count == 0 && state.Value == 0;
            int frame = Time.frameCount;
            await SmokeTest.WaitUntil(Tag, () => log.Count >= 5, 3f);
            Check(notYet && string.Join(" | ", log) == "bound 1 | handler 1 sees 1 | handler 2 sees 1 | bound 3 | handler 3 sees 3" && Time.frameCount > frame,
                $"Post with beforeDispatch: nothing runs until a later frame; then the state changes right before its event, in Post order ({string.Join(" | ", log)})");

            log.Clear();
            bus.Post(new Ping(4), () => throw new InvalidOperationException("expected test exception from a beforeDispatch"));
            await SmokeTest.WaitUntil(Tag, () => log.Count >= 1, 3f);
            Check(log.Count == 1 && log[0] == "handler 4 sees 3", "a beforeDispatch that throws is logged and the event is still dispatched");

            log.Clear();
            int published = bus.PublishCount<Ping>();
            bus.PostIf(new Ping(5), () =>
            {
                state.Value = 5;
                return false; // 过时的结果：收尾照做，事件作废
            });
            bus.PostIf(new Ping(6), () => true);
            await SmokeTest.WaitUntil(Tag, () => log.Count >= 2, 3f);
            await UniTask.NextFrame();
            Check(string.Join(" | ", log) == "bound 5 | handler 6 sees 5" && bus.PublishCount<Ping>() == published + 1,
                $"PostIf: when beforeDispatch returns false its work still runs but the event is dropped (not dispatched, not counted); true dispatches as usual ({string.Join(" | ", log)})");

            // PostIf 的 beforeDispatch 抛异常：和 Post 一样只打 [Events] 错误、照样分发
            log.Clear();
            published = bus.PublishCount<Ping>();
            bus.PostIf(new Ping(7), () => throw new InvalidOperationException("expected test exception from a PostIf beforeDispatch"));
            await SmokeTest.WaitUntil(Tag, () => log.Count >= 1, 3f);
            Check(log.Count == 1 && log[0] == "handler 7 sees 5" && bus.PublishCount<Ping>() == published + 1,
                $"a PostIf beforeDispatch that throws is logged and the event is still dispatched, like Post ({string.Join(" | ", log)})");
        }
    }
}
