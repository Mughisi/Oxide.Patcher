using System.Text;

namespace Oxide.Patcher.Serialization.Legacy;

/// <summary>
/// Turns byte offsets into 1-based line and column numbers (columns count characters).
/// </summary>
internal sealed class LegacyLineMap
{
    private readonly byte[] _text;
    private readonly List<int> _lineStarts = [0];

    public LegacyLineMap(ReadOnlySpan<byte> utf8)
    {
        _text = utf8.ToArray();
        for (var i = 0; i < _text.Length; i++)
        {
            if (_text[i] == (byte)'\n')
            {
                _lineStarts.Add(i + 1);
            }
        }
    }

    public (int Line, int Column) Locate(int offset)
    {
        offset = Math.Clamp(offset, 0, _text.Length);
        var index = _lineStarts.BinarySearch(offset);
        if (index < 0)
        {
            index = ~index - 1;
        }

        var start = _lineStarts[index];
        var column = Encoding.UTF8.GetCharCount(_text, start, offset - start) + 1;

        return (index + 1, column);
    }
}
