namespace HodlSim;

public sealed class Deck<T>
{
    private readonly Random _rng;
    private readonly List<T> _cards;

    public Deck(IEnumerable<T> cards, Random rng)
    {
        _rng = rng;
        _cards = cards.ToList();
        Shuffle();
    }

    public int Count => _cards.Count;

    public void Shuffle()
    {
        for (int i = _cards.Count - 1; i > 0; i--)
        {
            int j = _rng.Next(i + 1);
            (_cards[i], _cards[j]) = (_cards[j], _cards[i]);
        }
    }

    public T Draw()
    {
        if (_cards.Count == 0) throw new InvalidOperationException("Deck empty");
        var top = _cards[^1];
        _cards.RemoveAt(_cards.Count - 1);
        return top;
    }

    public void PutBackAndShuffle(T card)
    {
        _cards.Add(card);
        Shuffle();
    }
}
