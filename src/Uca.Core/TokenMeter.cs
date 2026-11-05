using System.Buffers.Binary;

namespace Uca.Core;

/// <summary>What one tool result costs the model's context, for the journal (estimates, never the text itself).</summary>
public static class TokenMeter
{
    /// <summary>Text tokens, with the per-script ratios of <see cref="Tokens"/>.</summary>
    public static int Out(ReadOnlySpan<char> text) => Tokens.Estimate(text);

    /// <summary>Image tokens as the API bills them: about one per 750 pixels.</summary>
    public static int Image(int width, int height) =>
        width <= 0 || height <= 0 ? 0 : (int)Math.Ceiling((long)width * height / 750.0);

    /// <summary>Image tokens of an encoded PNG or JPEG; 0 if its size cannot be read from the header.</summary>
    public static int Image(ReadOnlySpan<byte> encoded) => ImageSize(encoded) is var (w, h) ? Image(w, h) : 0;

    /// <summary>Pixel size from a PNG IHDR or a JPEG SOFn header; null for anything else or a truncated header.</summary>
    public static (int Width, int Height)? ImageSize(ReadOnlySpan<byte> b)
    {
        // PNG: 8-byte signature, then the IHDR chunk (length, "IHDR", width, height; big-endian).
        if (b.Length >= 24 && b[..8].SequenceEqual((ReadOnlySpan<byte>)[0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A])
            && b[12..16].SequenceEqual("IHDR"u8))
            return Positive(BinaryPrimitives.ReadInt32BigEndian(b[16..]), BinaryPrimitives.ReadInt32BigEndian(b[20..]));
        if (b.Length < 4 || b[0] != 0xFF || b[1] != 0xD8) return null;
        // JPEG: walk the marker segments to the first start-of-frame (C0..CF except DHT C4, JPG C8, DAC CC).
        int i = 2;
        while (i + 4 <= b.Length)
        {
            if (b[i] != 0xFF) return null;
            byte m = b[i + 1];
            if (m == 0xFF) { i++; continue; } // fill byte
            if (m is 0xD8 or 0x01 or (>= 0xD0 and <= 0xD7)) { i += 2; continue; } // markers without a length
            int len = BinaryPrimitives.ReadUInt16BigEndian(b[(i + 2)..]);
            if (m is >= 0xC0 and <= 0xCF and not 0xC4 and not 0xC8 and not 0xCC)
                return i + 9 <= b.Length
                    ? Positive(BinaryPrimitives.ReadUInt16BigEndian(b[(i + 7)..]), BinaryPrimitives.ReadUInt16BigEndian(b[(i + 5)..]))
                    : null;
            if (m == 0xDA || len < 2) return null; // scan data before any frame header: not a JPEG we can size
            i += 2 + len;
        }
        return null;
    }

    static (int, int)? Positive(int w, int h) => w > 0 && h > 0 ? (w, h) : null;
}

/// <summary>
/// The "think gap" of one MCP session: how long the model took between the end of one call and the start of the
/// next. Calls of one session may overlap (read-only tools run in parallel): an overlapping call has a gap of 0.
/// </summary>
public sealed class GapMeter
{
    readonly Lock _lock = new();
    long _lastEnd = long.MinValue;
    int _inFlight;

    /// <summary>Gap before a call starting at <paramref name="now"/> (ms ticks); null for the session's first call.</summary>
    public long? Begin(long now)
    {
        lock (_lock)
        {
            bool first = _lastEnd == long.MinValue && _inFlight == 0;
            long gap = _inFlight > 0 || _lastEnd == long.MinValue ? 0 : Math.Max(0, now - _lastEnd);
            _inFlight++;
            return first ? null : gap;
        }
    }

    /// <summary>Every <see cref="Begin"/> is paired with one End.</summary>
    public void End(long now)
    {
        lock (_lock)
        {
            if (_inFlight > 0) _inFlight--;
            if (now > _lastEnd) _lastEnd = now;
        }
    }
}
