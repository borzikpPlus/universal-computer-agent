namespace Uca.Core;

/// <summary>
/// CRC32 over the pixels inside a box of a captured frame, per tile, so a later read re-OCRs only the bands whose
/// pixels changed. Hashes say nothing about the text, so they may be kept where the text itself may not.
/// </summary>
public static class TileHash
{
    public const int Tile = 64;

    static readonly uint[] Table = MakeTable();

    static uint[] MakeTable()
    {
        var t = new uint[256];
        for (uint n = 0; n < 256; n++)
        {
            uint c = n;
            for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            t[n] = c;
        }
        return t;
    }

    /// <summary>IEEE CRC32 (the zip/PNG one) of a byte run.</summary>
    public static uint Crc32(ReadOnlySpan<byte> data, uint crc = 0)
    {
        crc = ~crc;
        foreach (var b in data) crc = Table[(crc ^ b) & 0xFF] ^ (crc >> 8);
        return ~crc;
    }

    /// <summary>CRC32 of the box's rows only (box in frame pixels, clipped to the frame); bytes outside it never count.</summary>
    public static uint Of(ReadOnlySpan<byte> px, int width, int height, int stride, int bpp, Rect box)
    {
        var r = box.Intersect(new Rect(0, 0, width, height));
        uint crc = 0;
        for (int y = r.Y; y < r.Bottom; y++) crc = Crc32(px.Slice(y * stride + r.X * bpp, r.W * bpp), crc);
        return crc;
    }

    /// <summary>
    /// Hashes of the frame's tiles, row-major; edge tiles are the partial remainder. With <paramref name="only"/>, just
    /// the tiles touching those boxes are hashed; the rest stay 0, so they never count as changed.
    /// </summary>
    public static uint[] Grid(ReadOnlySpan<byte> px, int width, int height, int stride, int bpp, IReadOnlyList<Rect>? only = null, int tile = Tile)
    {
        int cols = (width + tile - 1) / tile, rows = (height + tile - 1) / tile;
        var h = new uint[cols * rows];
        for (int j = 0; j < rows; j++)
        for (int i = 0; i < cols; i++)
        {
            var t = new Rect(i * tile, j * tile, tile, tile);
            if (only is null || only.Any(r => !r.Intersect(t).IsEmpty)) h[j * cols + i] = Of(px, width, height, stride, bpp, t);
        }
        return h;
    }

    /// <summary>
    /// Bands to re-read, in frame pixels: consecutive tile rows with a changed tile, spanning their changed columns.
    /// No previous grid (or another frame size) means the whole frame.
    /// </summary>
    public static List<Rect> ChangedBands(uint[]? previous, uint[] current, int width, int height, int tile = Tile)
    {
        int cols = (width + tile - 1) / tile, rows = (height + tile - 1) / tile;
        var frame = new Rect(0, 0, width, height);
        if (previous is null || previous.Length != current.Length || current.Length != cols * rows) return frame.IsEmpty ? [] : [frame];
        var bands = new List<Rect>();
        int start = -1, lo = int.MaxValue, hi = -1;
        for (int j = 0; j <= rows; j++)
        {
            int rlo = int.MaxValue, rhi = -1;
            if (j < rows)
                for (int i = 0; i < cols; i++)
                    if (previous[j * cols + i] != current[j * cols + i]) { rlo = Math.Min(rlo, i); rhi = i; }
            if (rhi >= 0)
            {
                if (start < 0) start = j;
                lo = Math.Min(lo, rlo);
                hi = Math.Max(hi, rhi);
                continue;
            }
            if (start < 0) continue;
            bands.Add(new Rect(lo * tile, start * tile, (hi - lo + 1) * tile, (j - start) * tile).Intersect(frame));
            (start, lo, hi) = (-1, int.MaxValue, -1);
        }
        return bands;
    }
}
