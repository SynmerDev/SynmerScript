namespace SynmerScript;

public readonly struct Optional<T> where T : struct
{
    public readonly bool HasValue;
    readonly T value;

    public Optional(T value)
    {
        HasValue = true;
        this.value = value;
    }

    // Leave false unmatched so reading an empty optional traps.
    public T Value => HasValue switch { true => value };

    public T ValueOr(T fallback) => HasValue ? value : fallback;

    public bool TryGetValue(out T result)
    {
        result = value;
        return HasValue;
    }
}
