namespace HodlSim;

public static class Bots
{
    // Бот-логика: если есть подходящая защита — 70% играет её, иначе skip.
    public static void HandleDefenseWindow(HodlGame game)
    {
        // мы не получаем pending напрямую — но можем отследить по последнему событию WindowOpened
        var last = game.Log.LastOrDefault();
        if (last is not EvWindowOpened w) return;

        var pid = w.TargetId;
        var pl = game.Players[pid];

        bool isAttack = w.Kind == "attack";
        bool isEvent = w.Kind == "event";

        var defenses = pl.Hand
            .Where(c => c.Def.Type == CardType.Defense)
            .Where(c => (isAttack && c.Def.Tags.Contains("defense_attack")) || (isEvent && c.Def.Tags.Contains("defense_event")))
            .ToList();

        if (defenses.Count == 0)
        {
            // через 1 сек нажмёт skip
            game.AdvanceTime(1000);
            game.SkipDefenseReaction(pid);
            return;
        }

        // 70% защищается
        if (Random.Shared.NextDouble() < 0.70)
        {
            var pick = defenses[Random.Shared.Next(defenses.Count)];
            game.AdvanceTime(1000);
            game.PlayDefenseReaction(pid, pick.InstanceId);
        }
        else
        {
            game.AdvanceTime(1000);
            game.SkipDefenseReaction(pid);
        }
    }

    // Ход: бот пытается сыграть до 4 карт:
    // приоритет: Portfolio (value>0), затем Portfolio (value<0) избегает (но может), затем Attack.
    public static void PlayTurn(HodlGame game)
    {
        var pid = game.CurrentPlayerId;
        var pl = game.Players[pid];

        // сыграть до 4 карт
        for (int i = 0; i < 4; i++)
        {
            if (!game.CanPlayNormalCard(pid)) break;
            if (pl.Hand.Count == 0) break;

            // 1) portfolio profit
            var bestProfit = pl.Hand
                .Where(c => c.Def.Type == CardType.Portfolio && c.Def.Value > 0)
                .OrderByDescending(c => c.Def.Value)
                .FirstOrDefault();

            if (bestProfit != null)
            {
                game.PlayCard(pid, bestProfit.InstanceId);
                continue;
            }

            // 2) атака
            var attack = pl.Hand.FirstOrDefault(c => c.Def.Type == CardType.Attack);
            if (attack != null)
            {
                // цель — лидера (чтобы было интересно)
                var leader = game.LeaderId();
                var target = leader == pid ? null : leader;
                game.PlayCard(pid, attack.InstanceId, target);
                return; // атака откроет окно, дальше решать защите
            }

            // 3) portfolio loss (иногда, если нет другого)
            var anyPortfolio = pl.Hand.FirstOrDefault(c => c.Def.Type == CardType.Portfolio);
            if (anyPortfolio != null)
            {
                game.PlayCard(pid, anyPortfolio.InstanceId);
                continue;
            }

            // 4) defense в свой ход — редко
            var def = pl.Hand.FirstOrDefault(c => c.Def.Type == CardType.Defense);
            if (def != null)
            {
                game.PlayCard(pid, def.InstanceId);
                continue;
            }

            break;
        }
    }
}
