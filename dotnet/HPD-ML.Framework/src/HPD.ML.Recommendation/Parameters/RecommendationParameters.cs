namespace HPD.ML.Recommendation;

using System.Numerics.Tensors;
using HPD.ML.Abstractions;

/// <summary>
/// What a recommender learned: a few numbers, the factors, for every user and every item. The better they go together, the
/// higher the score. It also holds the pairs of the training data, so that a user is not given what they have already.
/// All methods may be called by several threads at once.
/// </summary>
public abstract class RecommendationParameters : ILearnedParameters
{
    private readonly float[] _userFactors, _itemFactors;
    private readonly int[] _seenStarts, _seenItems;
    private readonly double[] _itemLengths;

    private protected RecommendationParameters(
        IdList users, IdList items, int factorCount, float[] userFactors, float[] itemFactors, int[] seenStarts, int[] seenItems)
    {
        if (factorCount < 1)
            throw new ArgumentOutOfRangeException(nameof(factorCount), factorCount, "There must be at least one factor.");
        Check(userFactors, (long)users.Count * factorCount, nameof(userFactors));
        Check(itemFactors, (long)items.Count * factorCount, nameof(itemFactors));
        if (seenStarts.Length != users.Count + 1 || seenStarts[0] != 0 || seenStarts[^1] != seenItems.Length)
            throw new ArgumentException("There must be a start for each user, and then the count of all pairs.", nameof(seenStarts));
        for (int user = 0; user < users.Count; user++)
            if (seenStarts[user] > seenStarts[user + 1])
                throw new ArgumentException("The starts must not go down.", nameof(seenStarts));
        for (int user = 0; user < users.Count; user++)
            for (int i = seenStarts[user]; i < seenStarts[user + 1]; i++)
                if (seenItems[i] >= items.Count || seenItems[i] < 0 || (i > seenStarts[user] && seenItems[i] <= seenItems[i - 1]))
                    throw new ArgumentException("The items of a user must be places in the list of items that go up.", nameof(seenItems));

        (Users, Items, FactorCount) = (users, items, factorCount);
        (_userFactors, _itemFactors, _seenStarts, _seenItems) = (userFactors, itemFactors, seenStarts, seenItems);
        _itemLengths = new double[items.Count];
        for (int item = 0; item < _itemLengths.Length; item++)
            _itemLengths[item] = Length(ItemFactorsOf(item));
    }

    private protected static void Check(float[] numbers, long count, string name)
    {
        if (numbers.Length != count)
            throw new ArgumentException($"There are {numbers.Length} numbers, but {count} are needed.", name);
        if (!TensorPrimitives.IsFiniteAll<float>(numbers))
            throw new ArgumentException("A number is NaN or infinite.", name);
    }

    /// <summary>The users of the training data.</summary>
    public IdList Users { get; }

    /// <summary>The items of the training data.</summary>
    public IdList Items { get; }

    /// <summary>The numbers that were learned for each user and each item.</summary>
    public int FactorCount { get; }

    /// <summary>The factors of all users, one after another in the order of <see cref="Users"/>.</summary>
    public ReadOnlySpan<float> UserFactors => _userFactors;

    /// <summary>The factors of all items, one after another in the order of <see cref="Items"/>.</summary>
    public ReadOnlySpan<float> ItemFactors => _itemFactors;

    /// <summary>For each user, where their items start in <see cref="SeenItems"/>, and then the count of all.</summary>
    public ReadOnlySpan<int> SeenStarts => _seenStarts;

    /// <summary>The items that each user has in the training data, as places in <see cref="Items"/>, each once and in order.</summary>
    public ReadOnlySpan<int> SeenItems => _seenItems;

    /// <summary>True if the user is in the training data. For any other, scores do not depend on who it is.</summary>
    public bool KnowsUser(object user) => Users.IndexOf(user) >= 0;

    /// <summary>True if the item is in the training data.</summary>
    public bool KnowsItem(object item) => Items.IndexOf(item) >= 0;

    /// <summary>
    /// The best items for a user, the highest score first. Of equal ones, the item that comes first in the training data
    /// is first. A user who is not in the training data gets the items that most people like, because a new user is no
    /// mistake; <see cref="KnowsUser"/> tells.
    /// </summary>
    /// <param name="user">The user as in the training data: text or a whole number.</param>
    /// <param name="count">The most items to give. There are fewer if no more are left.</param>
    /// <param name="includeSeen">True to also give the items that the user has in the training data.</param>
    public IReadOnlyList<RecommendedItem> Recommend(object user, int count = 10, bool includeSeen = false)
        => RecommendAt(Users.IndexOf(user), count, includeSeen);

    /// <summary>The best items for the user at a place, or for nobody known if it is -1.</summary>
    internal RecommendedItem[] RecommendAt(int place, int count, bool includeSeen)
    {
        var seen = place < 0 || includeSeen ? [] : _seenItems.AsSpan(_seenStarts[place].._seenStarts[place + 1]);

        var best = new BestItems(count);
        for (int item = 0, next = 0; item < Items.Count; item++)
        {
            if (next < seen.Length && seen[next] == item)
                next++;
            else
                best.Offer(item, Score(place, item));
        }
        return best.Take(Items);
    }

    /// <summary>
    /// The items that go to the same people as this one, the most alike first. The score is the cosine of the factors: 1
    /// for the same taste, 0 for no connection and below 0 for the opposite.
    /// </summary>
    /// <param name="item">The item as in the training data: text or a whole number.</param>
    /// <param name="count">The most items to give. There are fewer if no more are left.</param>
    /// <exception cref="ArgumentException">The item is not in the training data, so nothing is known about it.</exception>
    public IReadOnlyList<RecommendedItem> Similar(object item, int count = 10)
    {
        int place = Items.IndexOf(item);
        if (place < 0)
            throw new ArgumentException(
                $"The item '{item}' is not in the training data, so nothing is known about who likes it. Ask {nameof(KnowsItem)} first.", nameof(item));

        return SimilarAt(place, count);
    }

    /// <summary>The items most alike the one at a place.</summary>
    internal RecommendedItem[] SimilarAt(int place, int count)
    {

        // Made to length 1 first, so that no product can be too great for a float.
        var direction = new float[FactorCount];
        if (_itemLengths[place] > 0)
            for (int i = 0; i < direction.Length; i++)
                direction[i] = (float)(ItemFactorsOf(place)[i] / _itemLengths[place]);

        var best = new BestItems(count);
        for (int other = 0; other < Items.Count; other++)
            if (other != place)
                best.Offer(other, _itemLengths[other] > 0
                    ? (float)Math.Clamp(TensorPrimitives.Dot<float>(direction, ItemFactorsOf(other)) / _itemLengths[other], -1, 1)
                    : 0);
        return best.Take(Items);
    }

    /// <summary>The score of a pair of places. A place is -1 if the user or the item is unknown.</summary>
    internal abstract float Score(int user, int item);

    private protected float Fit(int user, int item) => TensorPrimitives.Dot(
        _userFactors.AsSpan(user * FactorCount, FactorCount), ItemFactorsOf(item));

    private ReadOnlySpan<float> ItemFactorsOf(int item) => _itemFactors.AsSpan(item * FactorCount, FactorCount);

    private static double Length(ReadOnlySpan<float> factors)
    {
        double sum = 0;
        foreach (double factor in factors)
            sum += factor * factor;
        return Math.Sqrt(sum);
    }

    /// <summary>Keeps the best of all items that are offered.</summary>
    private readonly struct BestItems
    {
        /// <summary>The worst one comes first: the lowest score, and of equal scores the last item.</summary>
        private static readonly Comparer<(float Score, int Item)> WorstFirst = Comparer<(float Score, int Item)>.Create(
            (a, b) => a.Score != b.Score ? a.Score.CompareTo(b.Score) : b.Item.CompareTo(a.Item));

        private readonly int _count;
        private readonly PriorityQueue<int, (float, int)> _best = new(WorstFirst);

        public BestItems(int count)
        {
            if (count < 1)
                throw new ArgumentOutOfRangeException(nameof(count), count, "Ask for at least 1 item.");
            _count = count;
        }

        public void Offer(int item, float score)
        {
            if (_best.Count < _count)
                _best.Enqueue(item, (score, item));
            // Items come in order, so one with the score of the worst is no better.
            else if (_best.TryPeek(out _, out var worst) && score > worst.Item1)
                _best.DequeueEnqueue(item, (score, item));
        }

        public RecommendedItem[] Take(IdList items)
        {
            var list = new RecommendedItem[_best.Count];
            for (int i = list.Length - 1; i >= 0; i--)
            {
                _best.TryDequeue(out int item, out var worst);
                list[i] = new(items[item], worst.Item1);
            }
            return list;
        }
    }
}
