using System.Text;

namespace HermesOvms.Setup;

internal sealed class BoundedUiLogBuffer
{
    private readonly Queue<string> _entries = new();
    private readonly int _maxCharacters;
    private int _characterCount;
    private bool _dirty = true;
    private string _cachedText = string.Empty;

    internal BoundedUiLogBuffer(int maxCharacters)
    {
        if (maxCharacters <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxCharacters), "Maximum characters must be positive.");
        }

        _maxCharacters = maxCharacters;
    }

    internal int EntryCount => _entries.Count;

    internal int CharacterCount => _characterCount;

    internal void Append(string entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        _entries.Enqueue(entry);
        _characterCount += entry.Length;
        TrimToLimit();
        _dirty = true;
    }

    internal void AppendRange(IEnumerable<string> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        foreach (var entry in entries)
        {
            Append(entry);
        }
    }

    internal string GetText()
    {
        if (!_dirty)
        {
            return _cachedText;
        }

        var builder = new StringBuilder(_characterCount);
        foreach (var entry in _entries)
        {
            builder.Append(entry);
        }

        _cachedText = builder.ToString();
        _dirty = false;
        return _cachedText;
    }

    private void TrimToLimit()
    {
        while (_characterCount > _maxCharacters && _entries.Count > 0)
        {
            _characterCount -= _entries.Dequeue().Length;
        }

        if (_entries.Count == 0)
        {
            _characterCount = 0;
        }
    }
}
