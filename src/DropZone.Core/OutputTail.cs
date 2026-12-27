using System.Globalization;
using System.Text;

namespace DropZone.Core;

/// <summary>
/// Keeps the last part of a stream of bytes and forgets the rest, so output may be endless. It
/// holds bytes rather than text because the encoding is only known line by line: PowerShell and
/// cmd write the console code page, node and most others UTF-8.
/// </summary>
sealed class OutputTail
{
    public const int Capacity = 64 * 1024;
    const string Dropped = "… (earlier output dropped)\n";

    static readonly Encoding Utf8 = new UTF8Encoding(false, throwOnInvalidBytes: true);

    /// <summary>Some cultures have no console code page of their own; any one-byte encoding will do then.</summary>
    static readonly Encoding Console =
        CodePagesEncodingProvider.Instance.GetEncoding(CultureInfo.CurrentCulture.TextInfo.OEMCodePage) ?? Encoding.Latin1;

    readonly byte[] _buffer = new byte[2 * Capacity];
    readonly Lock _gate = new();
    int _length;
    bool _dropped;

    public void Append(ReadOnlySpan<byte> chunk)
    {
        lock (_gate)
        {
            if (chunk.Length > Capacity)
            {
                chunk = chunk[^Capacity..];
                _dropped = true;
            }

            if (_length + chunk.Length > _buffer.Length)
            {
                var kept = _buffer.AsSpan(_length - Capacity, Capacity);
                kept.CopyTo(_buffer);
                _length = Capacity;
                _dropped = true;
            }

            chunk.CopyTo(_buffer.AsSpan(_length));
            _length += chunk.Length;
        }
    }

    public override string ToString()
    {
        lock (_gate)
        {
            var kept = _buffer.AsSpan(0, _length);
            var dropped = _dropped || _length > Capacity;
            if (_length > Capacity) kept = kept[^Capacity..];

            // The cut fell somewhere inside a line. That line goes, unless it is all there is.
            if (dropped)
            {
                if (kept.TrimEnd("\r\n"u8).IndexOf((byte)'\n') is >= 0 and var newline) kept = kept[(newline + 1)..];
                else
                    for (var i = 0; i < 3 && (kept[0] & 0xC0) == 0x80; i++) kept = kept[1..]; // rest of a UTF-8 character
            }

            var text = new StringBuilder(dropped ? Dropped : "");
            while (kept.Length > 0)
            {
                var end = kept.IndexOf((byte)'\n') is >= 0 and var i ? i + 1 : kept.Length;
                text.Append(Decode(kept[..end]));
                kept = kept[end..];
            }

            return text.Replace("\r\n", "\n").ToString();
        }
    }

    static string Decode(ReadOnlySpan<byte> line)
    {
        try { return Utf8.GetString(line); }
        catch (DecoderFallbackException) { return Console.GetString(line); }
    }
}
