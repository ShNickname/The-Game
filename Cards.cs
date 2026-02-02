using System.Text.Json.Serialization;

namespace HodlSim;

public enum CardType { Portfolio, Attack, Defense, Event }
public enum Targeting { None, Self, SingleOpponent, AnyPlayer, AllPlayers }

public sealed record EffectDef
{
    [JsonPropertyName("op")] public string Op { get; init; } = "";
    [JsonPropertyName("count")] public int Count { get; init; } = 0;
    [JsonPropertyName("delta")] public int Delta { get; init; } = 0;
    [JsonPropertyName("key")] public string Key { get; init; } = "";
    [JsonPropertyName("turns")] public int Turns { get; init; } = 0;
    [JsonPropertyName("scope")] public string Scope { get; init; } = "Self";
    [JsonPropertyName("mode")] public string Mode { get; init; } = "";
    [JsonPropertyName("chooser")] public string Chooser { get; init; } = "";
    [JsonPropertyName("valueFloat")] public double ValueFloat { get; init; } = 0.0;
}

public sealed record CardDef
{
    [JsonPropertyName("id")] public string Id { get; init; } = "";
    [JsonPropertyName("name")] public string Name { get; init; } = "";
    [JsonPropertyName("type")] public CardType Type { get; init; }
    [JsonPropertyName("value")] public int Value { get; init; } = 0;
    [JsonPropertyName("quantity")] public int Quantity { get; init; } = 1;
    [JsonPropertyName("targeting")] public Targeting Targeting { get; init; } = Targeting.Self;
    [JsonPropertyName("tags")] public string[] Tags { get; init; } = Array.Empty<string>();
    [JsonPropertyName("effects")] public EffectDef[] Effects { get; init; } = Array.Empty<EffectDef>();
}

public sealed record CardInstance(string InstanceId, CardDef Def);

public sealed record CardsRoot
{
    [JsonPropertyName("cards")] public CardDef[] Cards { get; init; } = Array.Empty<CardDef>();
}
