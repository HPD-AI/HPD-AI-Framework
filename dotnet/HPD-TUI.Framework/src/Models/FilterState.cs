namespace HPD.TUI.Models;

public sealed class FilterState<T>
{
    private string _query = string.Empty;
    private Func<CollectionItem<T>, string, bool>? _predicate;
    private Func<CollectionItem<T>, string, int>? _score;

    internal Action? Changed { get; set; }

    public string Query
    {
        get => _query;
        set
        {
            value ??= string.Empty;
            if (_query == value) return;
            _query = value;
            Changed?.Invoke();
        }
    }

    public Func<CollectionItem<T>, string, bool>? Predicate
    {
        get => _predicate;
        set { _predicate = value; Changed?.Invoke(); }
    }

    public Func<CollectionItem<T>, string, int>? Score
    {
        get => _score;
        set { _score = value; Changed?.Invoke(); }
    }

    public bool Matches(CollectionItem<T> item)
    {
        ArgumentNullException.ThrowIfNull(item);

        if (string.IsNullOrWhiteSpace(_query))
        {
            return true;
        }

        if (Predicate is { } predicate)
        {
            return predicate(item, _query);
        }

        return ContainsQuery(item.Title)
            || ContainsQuery(item.Description)
            || ContainsQuery(item.Category)
            || ContainsQuery(item.Footer);
    }

    private bool ContainsQuery(string? text)
    {
        return !string.IsNullOrEmpty(text)
            && text.Contains(_query, StringComparison.OrdinalIgnoreCase);
    }
}
