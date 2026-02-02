using System.Text.Json;

namespace HodlSim;

public abstract record GameEvent(string Type, long T);
public sealed record EvInfo(string Msg, long T) : GameEvent("Info", T);

public sealed record EvWindowOpened(string WindowId, string Kind, string SourceId, string TargetId, string CardId, long ExpiresAt, long T)
    : GameEvent("WindowOpened", T);
public sealed record EvDefensePlayed(string WindowId, string TargetId, string DefenseId, long T) : GameEvent("DefensePlayed", T);
public sealed record EvDefenseSkipped(string WindowId, string TargetId, long T) : GameEvent("DefenseSkipped", T);
public sealed record EvResolved(string WindowId, string CardId, long T) : GameEvent("Resolved", T);

public sealed class PlayerState
{
    public string Id { get; }
    public string Nick { get; }
    public List<CardInstance> Hand { get; } = new();
    public List<CardInstance> Portfolio { get; } = new(); // реализованные карты
    public int BlockNextAttacks { get; set; } = 0;
    public bool IgnoreAttacksThisTurn { get; set; } = false;
    public bool IgnoreCurrentEventForSelf { get; set; } = false;
    public int NoDrawNextTurn { get; set; } = 0;
    public int SkipNextTurn { get; set; } = 0;

    // Модификаторы
    public double ProfitMul { get; set; } = 1.0;
    public double LossMul { get; set; } = 1.0;
    public double FinalProfitMul { get; set; } = 1.0;
    public double PortfolioProfitMul { get; set; } = 1.0;

    public PlayerState(string id, string nick) { Id = id; Nick = nick; }

    public int RawProfitSum() => Portfolio.Where(c => c.Def.Value > 0 && !c.Def.Tags.Contains("modifier")).Sum(c => c.Def.Value);
    public int RawLossSum() => Portfolio.Where(c => c.Def.Value < 0 && !c.Def.Tags.Contains("modifier")).Sum(c => c.Def.Value);

    public int FinalScore()
    {
        double profit = RawProfitSum();
        double loss = RawLossSum();
        profit *= ProfitMul;
        profit *= PortfolioProfitMul;
        loss *= LossMul;
        double total = (profit + loss) * FinalProfitMul;
        return (int)Math.Round(total, MidpointRounding.AwayFromZero);
    }
}

internal sealed record PendingWindow(
    string WindowId,
    string Kind,      // "attack" / "event"
    string SourceId,
    string TargetId,
    CardDef Card,
    long ExpiresAt
);

public sealed class HodlGame
{
    private readonly Random _rng;
    private readonly Dictionary<string, PlayerState> _players = new();
    private readonly List<string> _order = new();

    private readonly Deck<CardDef> _mainDeck;
    private readonly Deck<CardDef> _eventDeck;

    private PendingWindow? _pending = null;

    private int _round = 0;
    private int _turnIndex = 0;
    private bool _finalRound = false;

    private int _playsThisTurn = 0;
    private bool _prevPlayerPlayedLoss = false;

    // Для событий: очередь “по игрокам”, каждому своё окно 15 сек (в консоли проще так)
    private Queue<string>? _eventTargets = null;
    private CardDef? _currentRoundEvent = null;

    public List<GameEvent> Log { get; } = new();

    public string CurrentPlayerId => _order[_turnIndex];
    public int Round => _round;
    public bool FinalRound => _finalRound;

    // Симулируем время в миллисекундах
    public long Now { get; private set; } = 0;

    public IReadOnlyDictionary<string, PlayerState> Players => _players;

    public HodlGame(IEnumerable<(string id, string nick)> players, IEnumerable<CardDef> allCards, int seed)
    {
        _rng = new Random(seed);

        foreach (var (id, nick) in players)
        {
            _players[id] = new PlayerState(id, nick);
            _order.Add(id);
        }

        // собираем две колоды
        var main = new List<CardDef>();
        var events = new List<CardDef>();

        foreach (var c in allCards)
        {
            for (int i = 0; i < Math.Max(0, c.Quantity); i++)
            {
                if (c.Type == CardType.Event) events.Add(c);
                else main.Add(c);
            }
        }

        _mainDeck = new Deck<CardDef>(main, _rng);
        _eventDeck = new Deck<CardDef>(events, _rng);
    }

    public void StartGame(int startingHand = 4)
    {
        foreach (var pid in _order)
            for (int i = 0; i < startingHand; i++)
                DrawToHand(pid);

        StartNewRound();
        StartTurn();
    }

    public void AdvanceTime(long ms)
    {
        Now += ms;
        Tick();
    }

    public void Tick()
    {
        if (_pending != null && Now >= _pending.ExpiresAt)
        {
            ResolvePending();
        }
    }

    // ---------- Ход/Раунд ----------
    private void StartNewRound()
    {
        _round++;
        Log.Add(new EvInfo($"=== Round {_round} start ===", Now));

        // сброс “ignore event”
        foreach (var p in _players.Values)
            p.IgnoreCurrentEventForSelf = false;

        // тянем событие
        var ev = _eventDeck.Draw();
        _eventDeck.PutBackAndShuffle(ev);

        _currentRoundEvent = ev;
        _eventTargets = new Queue<string>(_order);

        Log.Add(new EvInfo($"Round event: {ev.Name}", Now));

        // открываем первое окно события (у каждого игрока 15 сек)
        OpenNextEventWindow();
    }

    private void OpenNextEventWindow()
    {
        if (_eventTargets == null || _currentRoundEvent == null) return;

        if (_eventTargets.Count == 0)
        {
            _eventTargets = null;
            _currentRoundEvent = null;
            Log.Add(new EvInfo($"=== Round {_round} event resolved for all ===", Now));
            return;
        }

        var pid = _eventTargets.Dequeue();
        OpenWindow("event", "SYSTEM", pid, _currentRoundEvent);
    }

    private void StartTurn()
    {
        _playsThisTurn = 0;
        _prevPlayerPlayedLoss = false;
        foreach (var p in _players.Values) p.IgnoreAttacksThisTurn = false;

        var pid = CurrentPlayerId;
        var pl = _players[pid];
        Log.Add(new EvInfo($"Turn: {pl.Nick}", Now));

        if (pl.SkipNextTurn > 0)
        {
            pl.SkipNextTurn--;
            Log.Add(new EvInfo($"{pl.Nick} skips turn.", Now));
            EndTurn();
            return;
        }

        // обязательный добор (если не запрещён)
        if (pl.NoDrawNextTurn > 0)
        {
            pl.NoDrawNextTurn--;
            Log.Add(new EvInfo($"{pl.Nick} cannot draw this turn (credit crunch).", Now));
        }
        else
        {
            var drawn = DrawToHand(pid);
            Log.Add(new EvInfo($"{pl.Nick} draws: {drawn.Def.Name}", Now));

            // авто-розыгрыш убытка
            if (drawn.Def.Value < 0)
            {
                // обязателен “реализовать” (в портфель)
                RealizePortfolio(pid, drawn);
                Log.Add(new EvInfo($"{pl.Nick} auto-realizes LOSS: {drawn.Def.Name} ({drawn.Def.Value})", Now));
                _playsThisTurn++;
            }
        }
    }

    private void EndTurn()
    {
        // Если main deck пуст — включаем финальный раунд
        if (_mainDeck.Count == 0) _finalRound = true;

        _turnIndex = (_turnIndex + 1) % _order.Count;

        // конец игры: финальный раунд и мы вернулись к первому игроку
        if (_finalRound && _turnIndex == 0)
        {
            Log.Add(new EvInfo("=== Game End (final round complete) ===", Now));
            return;
        }

        // новый раунд = каждый сходил по разу
        if (_turnIndex == 0)
            StartNewRound();

        StartTurn();
    }

    // ---------- Действия игрока (на ходу) ----------
    public bool CanPlayNormalCard(string playerId)
        => _pending == null && playerId == CurrentPlayerId && _playsThisTurn < 4;

    public void PlayCard(string playerId, string instanceId, string? targetId = null)
    {
        if (!CanPlayNormalCard(playerId)) throw new InvalidOperationException("Cannot play now");

        var pl = _players[playerId];
        var card = pl.Hand.FirstOrDefault(c => c.InstanceId == instanceId)
            ?? throw new InvalidOperationException("Card not in hand");

        pl.Hand.Remove(card);

        if (card.Def.Type == CardType.Portfolio)
        {
            RealizePortfolio(playerId, card);
            _playsThisTurn++;
            return;
        }

        if (card.Def.Type == CardType.Defense)
        {
            ApplyDefense(playerId, card.Def);
            _playsThisTurn++;
            return;
        }

        if (card.Def.Type == CardType.Attack)
        {
            var tgt = ResolveTarget(playerId, card.Def, targetId);
            OpenWindow("attack", playerId, tgt, card.Def);
            _playsThisTurn++;
            return;
        }

        throw new InvalidOperationException("Events aren't played from hand");
    }

    // ---------- Окна защиты ----------
    public void PlayDefenseReaction(string defenderId, string defenseInstanceId)
    {
        if (_pending == null) throw new InvalidOperationException("No window");
        if (_pending.TargetId != defenderId) throw new InvalidOperationException("Not your window");

        var pl = _players[defenderId];
        var def = pl.Hand.FirstOrDefault(c => c.InstanceId == defenseInstanceId)
            ?? throw new InvalidOperationException("Defense not in hand");

        if (def.Def.Type != CardType.Defense) throw new InvalidOperationException("Not defense");

        if (_pending.Kind == "attack" && !def.Def.Tags.Contains("defense_attack"))
            throw new InvalidOperationException("Defense can't block attack");
        if (_pending.Kind == "event" && !def.Def.Tags.Contains("defense_event"))
            throw new InvalidOperationException("Defense can't block event");

        pl.Hand.Remove(def);
        ApplyDefense(defenderId, def.Def);

        Log.Add(new EvDefensePlayed(_pending.WindowId, defenderId, def.Def.Id, Now));

        // закрываем окно и продолжаем
        _pending = null;
        AfterWindowResolved();
    }

    public void SkipDefenseReaction(string defenderId)
    {
        if (_pending == null) throw new InvalidOperationException("No window");
        if (_pending.TargetId != defenderId) throw new InvalidOperationException("Not your window");

        Log.Add(new EvDefenseSkipped(_pending.WindowId, defenderId, Now));
        ResolvePending();
    }

    private void OpenWindow(string kind, string sourceId, string targetId, CardDef card)
    {
        // мгновенный “щит” для атак
        if (kind == "attack")
        {
            var t = _players[targetId];
            if (t.IgnoreAttacksThisTurn) { Log.Add(new EvInfo($"{t.Nick} ignores attack.", Now)); return; }
            if (t.BlockNextAttacks > 0) { t.BlockNextAttacks--; Log.Add(new EvInfo($"{t.Nick} blocks attack (shield).", Now)); return; }
        }

        var winId = Guid.NewGuid().ToString("N");
        var expires = Now + 15_000;
        _pending = new PendingWindow(winId, kind, sourceId, targetId, card, expires);
        Log.Add(new EvWindowOpened(winId, kind, sourceId, targetId, card.Id, expires, Now));
    }

    private void ResolvePending()
    {
        if (_pending == null) return;

        var w = _pending;
        _pending = null;

        var target = _players[w.TargetId];

        if (w.Kind == "event" && target.IgnoreCurrentEventForSelf)
        {
            Log.Add(new EvInfo($"{target.Nick} ignores event for self.", Now));
            Log.Add(new EvResolved(w.WindowId, w.Card.Id, Now));
            AfterWindowResolved();
            return;
        }

        if (w.Kind == "attack")
        {
            if (target.IgnoreAttacksThisTurn)
            {
                Log.Add(new EvInfo($"{target.Nick} ignores attack.", Now));
                Log.Add(new EvResolved(w.WindowId, w.Card.Id, Now));
                AfterWindowResolved();
                return;
            }
            if (target.BlockNextAttacks > 0)
            {
                target.BlockNextAttacks--;
                Log.Add(new EvInfo($"{target.Nick} blocks attack (shield).", Now));
                Log.Add(new EvResolved(w.WindowId, w.Card.Id, Now));
                AfterWindowResolved();
                return;
            }
        }

        ApplyEffects(w.SourceId, w.TargetId, w.Card);
        Log.Add(new EvResolved(w.WindowId, w.Card.Id, Now));
        AfterWindowResolved();
    }

    private void AfterWindowResolved()
    {
        // если это было событие — открываем окно следующему игроку по очереди события
        if (_eventTargets != null && _currentRoundEvent != null)
        {
            OpenNextEventWindow();
        }
        // если событий нет — просто продолжаем игру (ход уже идёт)
    }

    // ---------- Эффекты ----------
    private void RealizePortfolio(string playerId, CardInstance card)
    {
        var p = _players[playerId];
        p.Portfolio.Add(card);

        // Модификаторы применяем при выкладывании
        foreach (var ef in card.Def.Effects)
        {
            if (ef.Op == "set_modifier")
            {
                // пометим как модификатор
                if (!card.Def.Tags.Contains("modifier"))
                {
                    // ничего, просто логика в FinalScore() уже исключает modifier из суммы
                }

                if (ef.Key == "profit_mul") p.ProfitMul *= ef.ValueFloat;
                if (ef.Key == "loss_mul") p.LossMul *= ef.ValueFloat;
                if (ef.Key == "final_profit_mul") p.FinalProfitMul *= ef.ValueFloat;
                if (ef.Key == "portfolio_profit_mul") p.PortfolioProfitMul *= ef.ValueFloat;
            }

            if (ef.Op == "on_realize_request_discard")
            {
                // MVP: в консольном симуляторе делаем “previous chooses random discard”
                var prev = PreviousPlayerId(playerId);
                if (_players[playerId].Hand.Count > 0)
                {
                    int idx = _rng.Next(_players[playerId].Hand.Count);
                    var discarded = _players[playerId].Hand[idx];
                    _players[playerId].Hand.RemoveAt(idx);
                    Log.Add(new EvInfo($"Prev player ({_players[prev].Nick}) forces discard from { _players[playerId].Nick }: {discarded.Def.Name}", Now));
                }
            }
        }

        if (card.Def.Value < 0) _prevPlayerPlayedLoss = true;
    }

    private void ApplyDefense(string playerId, CardDef defense)
    {
        var p = _players[playerId];

        foreach (var ef in defense.Effects)
        {
            switch (ef.Op)
            {
                case "block_next_attack":
                    p.BlockNextAttacks += Math.Max(1, ef.Count);
                    break;
                case "ignore_current_event_for_self":
                    p.IgnoreCurrentEventForSelf = true;
                    break;
                case "ignore_attacks_this_turn":
                    p.IgnoreAttacksThisTurn = true;
                    break;
                case "remove_one_loss_card_from_portfolio":
                    RemoveOneLossCard(playerId);
                    break;
                case "conditional_if_prev_player_played_loss_then_draw":
                    if (_prevPlayerPlayedLoss)
                    {
                        for (int i = 0; i < ef.Count; i++) DrawToHand(playerId);
                        Log.Add(new EvInfo($"{_players[playerId].Nick} triggers Buy the Dip: draws {ef.Count}.", Now));
                    }
                    break;
            }
        }
    }

    private void ApplyEffects(string sourceId, string targetId, CardDef card)
    {
        foreach (var ef in card.Effects)
        {
            switch (ef.Op)
            {
                case "remove_all_portfolio_profits":
                    RemoveAllProfits(targetId);
                    break;

                case "remove_portfolio_profit_half":
                    RemoveHalfProfitsRandom(targetId);
                    break;

                case "remove_n_profit_cards":
                    RemoveNProfitCardsRandom(targetId, ef.Count);
                    break;

                case "remove_top_profit_card":
                    RemoveTopProfit(targetId);
                    break;

                case "discard_half_hand_random":
                    DiscardHalfHandRandom(targetId);
                    break;

                case "discard_from_hand_random":
                    DiscardRandomFromHand(targetId, ef.Count);
                    break;

                case "apply_score_delta_as_synthetic_portfolio":
                    AddSyntheticToPortfolio(targetId, ef.Delta, $"synthetic:{card.Id}:{ef.Delta}");
                    break;

                case "set_status":
                    if (ef.Key == "skip_next_turn")
                    {
                        _players[targetId].SkipNextTurn = Math.Max(_players[targetId].SkipNextTurn, ef.Turns);
                    }
                    if (ef.Key == "no_draw_next_turn")
                    {
                        _players[targetId].NoDrawNextTurn = Math.Max(_players[targetId].NoDrawNextTurn, ef.Turns);
                    }
                    break;

                case "draw_cards":
                    for (int i = 0; i < ef.Count; i++) DrawToHand(targetId);
                    break;

                case "steal_random_card_from_hand_then_discard":
                    StealRandomThenDiscard(sourceId, targetId);
                    break;

                case "swap_5_random_with_left_neighbor":
                    Swap5RandomWithLeftNeighborAll();
                    break;

                case "rebalance_hand_same_count":
                    RebalanceHandSameCountAll();
                    break;

                case "round_end_award_plus10_except_leader":
                    // обработаем в конце раунда (см. Program)
                    break;

                case "discard_from_hand_chosen_by_actor":
                    // MVP: делаем random вместо UI выбора
                    DiscardRandomFromHand(targetId, ef.Count);
                    break;
            }
        }
    }

    // ---------- утилиты колоды/зон ----------
    private CardInstance DrawToHand(string playerId)
    {
        var def = _mainDeck.Draw();
        var inst = new CardInstance(Guid.NewGuid().ToString("N"), def);
        _players[playerId].Hand.Add(inst);
        return inst;
    }

    private string ResolveTarget(string sourceId, CardDef card, string? targetId)
    {
        // self-target если невалидно/не задано
        if (card.Targeting == Targeting.Self || card.Targeting == Targeting.None) return sourceId;

        if (card.Targeting == Targeting.SingleOpponent)
        {
            if (!string.IsNullOrWhiteSpace(targetId) && targetId != sourceId && _players.ContainsKey(targetId))
                return targetId;

            // дефолт: любой другой игрок
            var others = _order.Where(x => x != sourceId).ToList();
            return others.Count == 0 ? sourceId : others[_rng.Next(others.Count)];
        }

        if (card.Targeting == Targeting.AnyPlayer)
        {
            if (!string.IsNullOrWhiteSpace(targetId) && _players.ContainsKey(targetId))
                return targetId;
            return _order[_rng.Next(_order.Count)];
        }

        // AllPlayers: цель не нужна, но окно откроем на каждого отдельно в боте/логике,
        // здесь оставим target=source как fallback
        return sourceId;
    }

    private string PreviousPlayerId(string playerId)
    {
        int idx = _order.IndexOf(playerId);
        int prev = (idx - 1 + _order.Count) % _order.Count;
        return _order[prev];
    }

    // ---------- операции над портфелем ----------
    private void AddSyntheticToPortfolio(string playerId, int delta, string id)
    {
        var def = new CardDef
        {
            Id = id, Name = id, Type = CardType.Portfolio, Value = delta, Quantity = 0,
            Targeting = Targeting.Self, Tags = new[] { "synthetic" }, Effects = Array.Empty<EffectDef>()
        };
        _players[playerId].Portfolio.Add(new CardInstance(Guid.NewGuid().ToString("N"), def));
    }

    private void RemoveAllProfits(string playerId)
        => _players[playerId].Portfolio.RemoveAll(c => c.Def.Value > 0 && !c.Def.Tags.Contains("modifier"));

    private void RemoveHalfProfitsRandom(string playerId)
    {
        var profits = _players[playerId].Portfolio.Where(c => c.Def.Value > 0 && !c.Def.Tags.Contains("modifier")).ToList();
        int remove = profits.Count / 2;
        for (int i = 0; i < remove && profits.Count > 0; i++)
        {
            int idx = _rng.Next(profits.Count);
            var pick = profits[idx];
            profits.RemoveAt(idx);
            _players[playerId].Portfolio.Remove(pick);
        }
    }

    private void RemoveNProfitCardsRandom(string playerId, int n)
    {
        var profits = _players[playerId].Portfolio.Where(c => c.Def.Value > 0 && !c.Def.Tags.Contains("modifier")).ToList();
        for (int i = 0; i < n && profits.Count > 0; i++)
        {
            int idx = _rng.Next(profits.Count);
            var pick = profits[idx];
            profits.RemoveAt(idx);
            _players[playerId].Portfolio.Remove(pick);
        }
    }

    private void RemoveTopProfit(string playerId)
    {
        var top = _players[playerId].Portfolio
            .Where(c => c.Def.Value > 0 && !c.Def.Tags.Contains("modifier"))
            .OrderByDescending(c => c.Def.Value).FirstOrDefault();
        if (top != null) _players[playerId].Portfolio.Remove(top);
    }

    private void RemoveOneLossCard(string playerId)
    {
        var loss = _players[playerId].Portfolio
            .Where(c => c.Def.Value < 0 && !c.Def.Tags.Contains("modifier"))
            .OrderBy(c => c.Def.Value).FirstOrDefault();
        if (loss != null) _players[playerId].Portfolio.Remove(loss);
    }

    // ---------- операции над рукой ----------
    private void DiscardHalfHandRandom(string playerId)
    {
        var hand = _players[playerId].Hand;
        int remove = hand.Count / 2;
        for (int i = 0; i < remove && hand.Count > 0; i++)
        {
            int idx = _rng.Next(hand.Count);
            hand.RemoveAt(idx);
        }
    }

    private void DiscardRandomFromHand(string playerId, int n)
    {
        var hand = _players[playerId].Hand;
        for (int i = 0; i < n && hand.Count > 0; i++)
        {
            int idx = _rng.Next(hand.Count);
            hand.RemoveAt(idx);
        }
    }

    private void StealRandomThenDiscard(string sourceId, string targetId)
    {
        var hand = _players[targetId].Hand;
        if (hand.Count == 0) return;
        int idx = _rng.Next(hand.Count);
        var stolen = hand[idx];
        hand.RemoveAt(idx);
        Log.Add(new EvInfo($"Steal&Discard: { _players[sourceId].Nick } stole {stolen.Def.Name} from { _players[targetId].Nick } and discarded it.", Now));
    }

    // ---------- массовые события ----------
    private void Swap5RandomWithLeftNeighborAll()
    {
        // меняемся 5 случайными картами руки с соседом слева
        for (int i = 0; i < _order.Count; i++)
        {
            string a = _order[i];
            string b = _order[(i - 1 + _order.Count) % _order.Count]; // левый сосед
            if (a == b) continue;

            var handA = _players[a].Hand;
            var handB = _players[b].Hand;

            int takeA = Math.Min(5, handA.Count);
            int takeB = Math.Min(5, handB.Count);

            var pickedA = TakeRandom(handA, takeA);
            var pickedB = TakeRandom(handB, takeB);

            handA.AddRange(pickedB);
            handB.AddRange(pickedA);
        }
        Log.Add(new EvInfo("Liquidity transfusion: swapped random cards with left neighbor.", Now));
    }

    private void RebalanceHandSameCountAll()
    {
        foreach (var pid in _order)
        {
            int cnt = _players[pid].Hand.Count;
            _players[pid].Hand.Clear();
            for (int i = 0; i < cnt; i++)
                DrawToHand(pid);
        }
        Log.Add(new EvInfo("Rebalance: all hands discarded and redrawn to same count.", Now));
    }

    private List<CardInstance> TakeRandom(List<CardInstance> hand, int n)
    {
        var taken = new List<CardInstance>();
        for (int i = 0; i < n && hand.Count > 0; i++)
        {
            int idx = _rng.Next(hand.Count);
            taken.Add(hand[idx]);
            hand.RemoveAt(idx);
        }
        return taken;
    }

    // ---------- экспорт лога ----------
    public string ExportEventLogJsonl()
    {
        return string.Join(Environment.NewLine, Log.Select(e => JsonSerializer.Serialize(e)));
    }

    public string LeaderId()
    {
        return _order
            .Select(pid => (pid, score: _players[pid].FinalScore()))
            .OrderByDescending(x => x.score)
            .First().pid;
    }
}
