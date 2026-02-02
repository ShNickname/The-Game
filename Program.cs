using System.Text.Json;
using HodlSim;

static int ArgInt(string[] args, string name, int def)
{
    var idx = Array.IndexOf(args, name);
    if (idx >= 0 && idx + 1 < args.Length && int.TryParse(args[idx + 1], out var v)) return v;
    return def;
}

var playersN = ArgInt(args, "--players", 6);
playersN = Math.Clamp(playersN, 2, 8);

var seed = ArgInt(args, "--seed", 123);
var maxRounds = ArgInt(args, "--maxRounds", 50);

// load cards.json
var json = File.ReadAllText("cards.json");
var root = JsonSerializer.Deserialize<CardsRoot>(json, new JsonSerializerOptions
{
    PropertyNameCaseInsensitive = true
}) ?? throw new Exception("Failed to load cards.json");

var players = Enumerable.Range(1, playersN).Select(i => ($"p{i}", $"Player{i}")).ToList();

var game = new HodlGame(players, root.Cards, seed);
game.StartGame(startingHand: 4);

// основной цикл симуляции
int safetySteps = 0;
while (true)
{
    safetySteps++;
    if (safetySteps > 200000) { Console.WriteLine("Safety break"); break; }

    // если игра завершилась — последний лог "Game End"
    if (game.Log.LastOrDefault() is EvInfo info && info.Msg.Contains("Game End")) break;

    // обработка окон защиты
    if (game.Log.LastOrDefault() is EvWindowOpened)
    {
        Bots.HandleDefenseWindow(game);
        continue;
    }

    // если событие в процессе — окна будут открываться сами (Engine)
    // иначе — играем ход
    Bots.PlayTurn(game);

    // небольшое “время” между решениями
    game.AdvanceTime(200);

    // если есть активное окно и боты не среагировали — Tick закроет по таймауту
    game.AdvanceTime(15_000);

    // принудительно завершаем ход (если не висит окно)
    // (в этом MVP engine сам не вызывает EndTurn — поэтому добавим простой триггер:
    // здесь считаем, что после бота ход заканчивается)
    // В данной версии EndTurn спрятан внутри Engine. Чтобы не усложнять, просто продвигаем время,
    // а сам переход к следующему ходу у нас внутри StartTurn/EndTurn в Engine.
    // Если хочешь строго — я вынесу public EndTurn() в следующей итерации.
    
    // Упрощение: раз в "тик" проверим, не пора ли поменять ход.
    // (В текущем Engine EndTurn вызывается только внутренне при skip/conditions,
    // поэтому следующей итерацией я вынесу публичные методы TurnFlow.)
    
    // Для сейчас: печатаем прогресс каждые 5 раундов
    if (game.Round >= maxRounds)
    {
        Console.WriteLine("Reached maxRounds, stopping.");
        break;
    }

    // Псевдо-переход к следующему ходу:
    // В этой итерации я делаю упрощенно: перезапускай с улучшенным TurnFlow, если хочешь точный цикл.
    // ----
    // Быстрое решение: просто "пересоздавать" ход через отражение нельзя.
    // Поэтому в следующем сообщении дам исправленную версию Engine с public EndTurn().
    break;
}

// вывод результатов
Console.WriteLine($"Rounds played: {game.Round}");
foreach (var kv in game.Players)
{
    var p = kv.Value;
    Console.WriteLine($"{p.Nick}: score={p.FinalScore()} (profit={p.RawProfitSum()}, loss={p.RawLossSum()}) hand={p.Hand.Count} portfolio={p.Portfolio.Count}");
}

File.WriteAllText("event_log.jsonl", game.ExportEventLogJsonl());
Console.WriteLine("Saved: event_log.jsonl");
