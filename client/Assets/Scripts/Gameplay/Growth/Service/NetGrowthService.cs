using System;
using System.Collections.Generic;
using JunoFramework.Core.Diagnostics;
using JunoFramework.Core.Events;
using JunoFramework.Game.Contracts;
using JunoFramework.Game.Login;
using JunoFramework.Protocol.Growth;
using JunoFramework.Protocol.Net;
using Proto = JunoFramework.Protocol.Growth;

namespace JunoFramework.Gameplay.Growth.Service
{
    /// <summary>
    /// 成长服务的实现：请求经连接发给游戏服务器，回复和推送翻译成事件。
    /// 成长服务（IGrowthService）的真实现（挪进游戏层）：请求通过 IProtocolConnection（GameConnection 实现）发给服务器
    /// （断线时排着、重连后按原编号重发，不会丢、不会处理两次），服务器的回复和推送翻译成事件 Post 到 EventBus（GrowthChangedEvent / GrowthRequestFailedEvent）。
    /// - 当前数值 Growth、忙不忙 Busy 是可观察的数据，和结果事件同一时刻变：PostIf 的 beforeDispatch 里先改数值、再清"忙"，然后分发事件。
    ///   Busy 按"发出去、结果还没分发"的请求数算（买经验包、领奖；开局要编号不算）；回复到了就从 _pending 里拿掉（只管对号），忙不忙等分发时才变。
    /// - **结果只在发请求的那一次登录里生效**：发请求时记下 IProtocolConnection.SessionEpoch（推送是收到时记），
    ///   分发前对不上（这期间回过登录界面：退出登录、切账号、被踢）就作废——只清"忙"，不改数值、不发事件（不会在登录界面弹"升级了""请求失败"）。
    /// - 登录成功、服务器推的全量同步：向 PlayerDataFeed 登记成长那一份（GrowthData，按模块分发），在进入游戏 / 同步事件分发之前那一刻
    ///   直接改好数值（同步另外发一个 GrowthChangedEvent，原因 Sync：放 AfterAll，所有模块都改完再发）。当前玩家离开游戏时（PlayerSession.End → Ended → GameplayServices.PlayerLeft）数值回到 null。
    /// - 对局编号：StartGameplay 拿到后按玩法记着，ClaimGameplayReward 时带上（用过就扔）。还没拿到时不带，服务器用这个玩法最近开的那一局；
    ///   这时开局的回复晚到，编号已经被这次领奖用掉了，不再记着（不然下一次领奖会带上用过的编号被拒）。
    /// - 推送：开发指令改数值（cause Dev）、别的模块发的金币（cause Grant，每日签到这类）。
    /// - 请求没处理成（RequestError：服务器出错、连接结束）按 ServerError 报（没登录报 NotLoggedIn）。
    /// 日志打 [Growth]。仅限主线程。
    /// </summary>
    public sealed class NetGrowthService : IGrowthService
    {
        readonly IProtocolConnection _connection;
        readonly EventBus _events;
        readonly Dictionary<uint, Sent> _pending = new Dictionary<uint, Sent>(); // 发出去、回复还没到的（对号用；带发出时的会话）
        readonly Dictionary<uint, string> _starting = new Dictionary<uint, string>(); // 开局请求编号 → 玩法 id（领奖时还没回来的标成 null：那一局已经用掉了）
        readonly Dictionary<string, string> _matches = new Dictionary<string, string>(StringComparer.Ordinal);
        readonly ObservableValue<GrowthState> _growth = new ObservableValue<GrowthState>(null, "Growth.Growth");
        readonly ObservableValue<bool> _busy = new ObservableValue<bool>(false, "Growth.Busy");
        int _unsettled; // 发出去、结果还没分发的请求数（忙不忙按它算）
        string _playerId = "";

        /// <param name="playerData">同一个连接上登录服务交出来的玩家数据（GameServices.PlayerData；测试自己建连接时传自己的）。</param>
        public NetGrowthService(IProtocolConnection connection, EventBus events, IPlayerDataFeed playerData)
        {
            _connection = connection ?? throw new ArgumentNullException(nameof(connection));
            _events = events ?? throw new ArgumentNullException(nameof(events));
            if (playerData == null) throw new ArgumentNullException(nameof(playerData));
            // 先登记玩家数据（会抛异常的放前面）、再挂连接的处理函数：登记失败时不留一个半挂在连接上的服务
            playerData.Subscribe<GrowthData>(OnGrowthData);
            connection.On<GrowthReply>(OnGrowthReply);
            connection.On<StartGameplayReply>(OnStartReply);
            connection.On<RequestError>(OnRequestError);
        }

        public IReadOnlyObservableValue<GrowthState> Growth => _growth;

        public IReadOnlyObservableValue<bool> Busy => _busy;

        /// <summary>这个玩法现在有没有拿到对局编号（测试用）。</summary>
        public bool HasMatch(string gameplayId) => gameplayId != null && _matches.ContainsKey(gameplayId);

        public int BuyExpPack(string packId) => Send(GrowthRequest.BuyExpPack, new Proto.BuyExpPack { PackId = packId ?? "" }, $"buy exp pack '{packId}'");

        public int StartGameplay(string gameplayId)
        {
            if (gameplayId != null) _matches.Remove(gameplayId);
            uint id = _connection.Send(new Proto.StartGameplay { GameplayId = gameplayId ?? "" });
            _starting[id] = gameplayId ?? "";
            GameLog.Info($"[Growth] Request #{id} sent (start gameplay '{gameplayId}').");
            return (int)id;
        }

        public int ClaimGameplayReward(string gameplayId, int score)
        {
            string matchId = null;
            if (gameplayId != null && _matches.TryGetValue(gameplayId, out matchId)) _matches.Remove(gameplayId);
            if (matchId == null && gameplayId != null)
            {
                var consumed = new List<uint>();
                foreach (var starting in _starting)
                    if (starting.Value == gameplayId) consumed.Add(starting.Key);
                foreach (uint id in consumed) _starting[id] = null;
            }
            return Send(GrowthRequest.ClaimGameplayReward, new ClaimReward { GameplayId = gameplayId ?? "", MatchId = matchId ?? "", Score = score },
                $"claim reward for '{gameplayId}', score {score}{(matchId == null ? ", no match id" : "")}");
        }

        /// <summary>当前玩家离开游戏（GameplayServices.PlayerLeft，PlayerSession.Ended 时）：数值回到 null。</summary>
        internal void PlayerLeft()
        {
            _growth.Value = null;
            _matches.Clear();
        }

        public static GrowthState ToGrowthState(GrowthData growth) => growth == null ? new GrowthState(0, 0, 0) : new GrowthState(growth.Level, growth.Exp, growth.Gold);

        int Send(GrowthRequest kind, Google.Protobuf.IMessage request, string what)
        {
            uint id = _connection.Send(request);
            _pending[id] = new Sent(kind, _connection.SessionEpoch);
            _unsettled++;
            _busy.Value = true;
            GameLog.Info($"[Growth] Request #{id} sent ({what}).");
            return (int)id;
        }

        /// <summary>一个请求的结果分发了（结果事件的 beforeDispatch 里调）：没有别的请求在等时变回不忙。</summary>
        void Settle()
        {
            if (_unsettled > 0) _unsettled--;
            if (_unsettled == 0) _busy.Value = false;
        }

        /// <summary>登录、全量同步带下来的成长那份（这次没带时是 null，当成 0 级 0 经验 0 金币）。</summary>
        void OnGrowthData(GrowthData data, PlayerDataContext context)
        {
            _playerId = context.PlayerId.ToString();
            var state = ToGrowthState(data);
            if (context.Source == PlayerDataSource.Login)
            {
                _matches.Clear();
                _growth.Value = state;
                GameLog.Info($"[Growth] Entered the game: {state}.");
                return;
            }
            // 全量同步：以它为准（不是一次"变化"，变化量都是 0）
            _growth.Value = state;
            var changed = new GrowthChangedEvent(_playerId, state, GrowthRequest.Sync, 0, 0, 0, 0, context.SyncReason);
            GameLog.Info($"[Growth] Full sync from the server ({context.SyncReason}): {state}.");
            context.AfterAll(() => _events.Publish(changed)); // 所有模块都改完再发：订阅者看到的是这次同步后的全部数据
        }

        /// <summary>这个结果所属的会话还在（没回过登录界面）；不在了打一行日志。</summary>
        bool IsCurrent(int epoch, uint requestId, GrowthRequest kind)
        {
            if (epoch == _connection.SessionEpoch) return true;
            GameLog.Info($"[Growth] Request #{requestId} ({kind}): its login session has ended (back to the login screen); the result is dropped.");
            return false;
        }

        void OnGrowthReply(GrowthReply reply, uint requestId)
        {
            GrowthRequest kind;
            int epoch;
            bool settles = false;
            if (requestId == 0)
            {
                kind = reply.Cause switch // 推送
                {
                    GrowthCause.Dev => GrowthRequest.Dev,
                    GrowthCause.Grant => GrowthRequest.Grant,
                    _ => GrowthRequest.Sync,
                };
                epoch = _connection.SessionEpoch;
            }
            else if (!_pending.TryGetValue(requestId, out var sent)) return;
            else
            {
                _pending.Remove(requestId);
                kind = sent.Kind;
                epoch = sent.Epoch;
                settles = true;
            }

            if (reply.Result == GrowthResult.Ok && reply.Growth != null)
            {
                var state = ToGrowthState(reply.Growth);
                var changed = new GrowthChangedEvent(_playerId, state, kind, (int)requestId, reply.GoldDelta, reply.ExpGained, reply.LevelsGained);
                GameLog.Info($"[Growth] {changed}.");
                _events.PostIf(changed, () =>
                {
                    bool current = IsCurrent(epoch, requestId, kind);
                    if (current) _growth.Value = state; // 先改数值、再清"忙"：解锁时看到的已经是新数值
                    if (settles) Settle();
                    return current;
                });
                return;
            }
            var reason = reply.Result switch
            {
                GrowthResult.NotLoggedIn => GrowthFailureReason.NotLoggedIn,
                GrowthResult.NotEnoughGold => GrowthFailureReason.NotEnoughGold,
                GrowthResult.MaxLevel => GrowthFailureReason.MaxLevel,
                _ => GrowthFailureReason.InvalidRequest,
            };
            GameLog.Info($"[Growth] Request #{requestId} ({kind}) failed: {reason}, {reply.Message}");
            var failed = new GrowthRequestFailedEvent(kind, (int)requestId, reason, reply.Message);
            _events.PostIf(failed, () =>
            {
                if (settles) Settle();
                return IsCurrent(epoch, requestId, kind);
            });
        }

        void OnStartReply(StartGameplayReply reply, uint requestId)
        {
            if (!_starting.TryGetValue(requestId, out string gameplayId)) return;
            _starting.Remove(requestId);
            if (gameplayId == null)
            {
                GameLog.Info($"[Growth] Request #{requestId}: match {reply.MatchId} arrived after its reward was claimed; not kept.");
                return;
            }
            if (reply.Result == GrowthResult.Ok && !string.IsNullOrEmpty(reply.MatchId))
            {
                _matches[gameplayId] = reply.MatchId;
                GameLog.Info($"[Growth] Request #{requestId}: match {reply.MatchId} for '{gameplayId}'.");
            }
            else
            {
                GameLog.Info($"[Growth] Request #{requestId}: no match for '{gameplayId}' ({reply.Result}, {reply.Message}); this round will not be rewarded.");
            }
        }

        void OnRequestError(RequestError error, uint requestId)
        {
            if (_starting.Remove(requestId))
            {
                GameLog.Info($"[Growth] Request #{requestId} (start gameplay) failed: {error.Code}; this round will not be rewarded.");
                return;
            }
            if (!_pending.TryGetValue(requestId, out var sent)) return;
            _pending.Remove(requestId);
            var kind = sent.Kind;
            var reason = error.Code == RequestErrorCode.NotLoggedIn ? GrowthFailureReason.NotLoggedIn : GrowthFailureReason.ServerError;
            GameLog.Info($"[Growth] Request #{requestId} ({kind}) failed: {reason} ({error.Code}: {error.Message})");
            // 回登录界面时断开连接，没回复的请求在这里按失败收尾：那一次登录已经结束，失败事件作废、只清"忙"。
            _events.PostIf(new GrowthRequestFailedEvent(kind, (int)requestId, reason, $"{error.Code}: {error.Message}"), () =>
            {
                Settle();
                return IsCurrent(sent.Epoch, requestId, kind);
            });
        }

        /// <summary>发出去的请求：哪一种、发出时是第几次会话。</summary>
        readonly struct Sent
        {
            public readonly GrowthRequest Kind;
            public readonly int Epoch;

            public Sent(GrowthRequest kind, int epoch)
            {
                Kind = kind;
                Epoch = epoch;
            }
        }
    }
}
