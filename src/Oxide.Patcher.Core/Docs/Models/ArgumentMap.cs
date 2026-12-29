using System.Collections;

namespace Oxide.Patcher.Docs.Models;

/// <summary>
/// An insertion ordered map of argument names to readable type names. The order is the order a plugin receives the arguments in, so it is part of the output.
/// </summary>
internal sealed class ArgumentMap : IReadOnlyDictionary<string, string>
{
    private readonly List<KeyValuePair<string, string>> _items = [];
    private readonly Dictionary<string, int> _positions = new(StringComparer.Ordinal);

    public int Count => _items.Count;

    public IEnumerable<string> Keys => _items.Select(item => item.Key);

    public IEnumerable<string> Values => _items.Select(item => item.Value);

    public string this[string key] => _items[_positions[key]].Value;

    /// <summary>
    /// The name of the last argument added, or null when there is none.
    /// </summary>
    public string? LastKey => _items.Count == 0 ? null : _items[^1].Key;

    public bool ContainsKey(string key) => _positions.ContainsKey(key);

    public bool TryGetValue(string key, out string value)
    {
        if (_positions.TryGetValue(key, out var position))
        {
            value = _items[position].Value;

            return true;
        }

        value = string.Empty;

        return false;
    }

    /// <summary>
    /// Adds an argument; a name already used gets the suffix 2, 3 and so on.
    /// </summary>
    /// <param name="name">The wanted name.</param>
    /// <param name="type">The readable type.</param>
    public void AddUnique(string name, string type)
    {
        var unique = name;
        for (var suffix = 2; _positions.ContainsKey(unique); suffix++)
        {
            unique = name + suffix.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        _positions[unique] = _items.Count;
        _items.Add(new KeyValuePair<string, string>(unique, type));
    }

    /// <summary>
    /// Sets an argument: a new name is added at the end, a known one keeps its position and gets the new type.
    /// </summary>
    /// <param name="name">The name.</param>
    /// <param name="type">The readable type.</param>
    public void Set(string name, string type)
    {
        if (_positions.TryGetValue(name, out var position))
        {
            _items[position] = new KeyValuePair<string, string>(name, type);

            return;
        }

        _positions[name] = _items.Count;
        _items.Add(new KeyValuePair<string, string>(name, type));
    }

    /// <summary>
    /// Replaces the type of the last argument, for when a <c>box</c> or a <c>call</c> changes what was loaded.
    /// </summary>
    /// <param name="type">The readable type.</param>
    public void RetypeLast(string type)
    {
        if (_items.Count > 0)
        {
            _items[^1] = new KeyValuePair<string, string>(_items[^1].Key, type);
        }
    }

    /// <summary>
    /// Removes the last argument.
    /// </summary>
    public void RemoveLast()
    {
        if (_items.Count > 0)
        {
            _positions.Remove(_items[^1].Key);
            _items.RemoveAt(_items.Count - 1);
        }
    }

    public void Clear()
    {
        _items.Clear();
        _positions.Clear();
    }

    public IEnumerator<KeyValuePair<string, string>> GetEnumerator() => _items.GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}
