using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace FitsCalibrator.Core.Fits;

/// <summary>Output compression choices (issues #30/#31).</summary>
public enum FzType { None, Rice1, Gzip1, Gzip2 }

/// <summary>How quantized floats are dithered (FITS Tile Compression Convention §4.2).</summary>
public enum FzDither { SubtractiveDither2, SubtractiveDither1, NoDither }

/// <summary>Settings for writing a compressed calibrated frame.</summary>
public sealed record FzOptions
{
    public FzType Type { get; init; } = FzType.Rice1;
    /// <summary>Quantize level q: pixel values are rounded to steps of (tile noise ÷ q).
    /// 0 = lossless (no quantization; GZIP_1/GZIP_2 only).</summary>
    public double QuantizeLevel { get; init; } = 16;
    public FzDither Dither { get; init; } = FzDither.SubtractiveDither2;

    public bool Lossless => QuantizeLevel <= 0;

    public static string Name(FzType t) => t switch
    {
        FzType.Rice1 => "RICE_1",
        FzType.Gzip1 => "GZIP_1",
        FzType.Gzip2 => "GZIP_2",
        _ => "None",
    };

    public static string Name(FzDither d) => d switch
    {
        FzDither.SubtractiveDither1 => "SUBTRACTIVE_DITHER_1",
        FzDither.NoDither => "NO_DITHER",
        _ => "SUBTRACTIVE_DITHER_2",
    };

    public string Describe() => Lossless
        ? $"{Name(Type)}, lossless"
        : $"{Name(Type)}, quantize {QuantizeLevel.ToString("0.##", CultureInfo.InvariantCulture)}, {Name(Dither)}";
}

/// <summary>
/// The tile-compression layout of one compressed-image HDU (a BINTABLE with ZIMAGE = T), and a
/// decoder that reads any range of image rows from it. Follows the FITS Tile Compression Convention
/// as implemented by CFITSIO (imcompress.c, ricecomp.c, quantize.c — public domain, NASA GSFC).
/// The decoding is ported from VariLab 2.0.0's FitsCompressionService (verified pixel-for-pixel
/// against astropy, including VariLab #125/#126 and TransitLab #84 fixes); this version adds row-range
/// reading, ZBLANK nulls, and a correct GZIP_COMPRESSED_DATA fallback for quantized floats.
/// RICE_1, GZIP_1 and GZIP_2 are supported; HCOMPRESS_1 and PLIO_1 are deliberately not.
/// </summary>
public sealed class TileCompression
{
    public string CmpType { get; private init; } = "";
    public int ZBitpix { get; private init; }
    public int Width { get; private init; }
    public int Height { get; private init; }
    public int TileW { get; private init; }
    public int TileH { get; private init; }
    public string Quantiz { get; private init; } = "";

    private int _blockSize, _riceBytePix, _ditherSeed;
    private double? _zscaleKey, _zzeroKey;
    private int? _zblankKey;
    private long _tableStart, _heapStart;
    private int _rowWidth, _numRows;
    private int _compOff = -1, _gzipOff = -1, _zscaleOff = -1, _zzeroOff = -1, _zblankOff = -1;
    private char _compType = 'P', _gzipType = 'P';
    private byte[]? _table;
    private readonly object _gate = new();

    /// <summary>ZNAXIS = 2, or more axes that are all 1 long. A cube (ZNAXIS3 &gt; 1) is not a 2-D
    /// image: reading only its first plane would calibrate the wrong pixels without a word.</summary>
    public bool Is2D { get; private init; }

    public bool IsSupported => CmpType is "RICE_1" or "RICE_ONE" or "GZIP_1" or "GZIP_2";
    public bool IsFloat => ZBitpix < 0;
    /// <summary>Quantized floats carry ZSCALE/ZZERO (a column or a keyword) — that, not ZQUANTIZ, is
    /// how CFITSIO tells: astropy writes lossless float tiles with ZQUANTIZ = 'NO_DITHER' and no
    /// ZSCALE at all.</summary>
    public bool IsQuantized => IsFloat && (_zscaleOff >= 0 || _zscaleKey is not null);

    /// <summary>The message for a compression type FITS Calibrator does not read.</summary>
    public string UnsupportedMessage(string fileName) =>
        $"{fileName} is compressed with {(CmpType.Length > 0 ? CmpType : "an unknown method")}, which FITS Calibrator does not read. " +
        "Supported: RICE_1, GZIP_1 and GZIP_2 (NINA's RICE, GZIP1 and GZIP2).";

    /// <summary>The layout of a BINTABLE HDU holding a compressed image, or null if it isn't one.</summary>
    public static TileCompression? TryParse(IReadOnlyList<string> cards, long dataOffset)
    {
        if (FitsCard.FindValue(cards, "ZIMAGE")?.Raw.Trim() != "T") return null;
        if (!string.Equals(FitsCard.FindValue(cards, "XTENSION")?.AsString(), "BINTABLE", StringComparison.OrdinalIgnoreCase)) return null;

        int I(string k, int def) => FitsCard.FindValue(cards, k)?.AsDouble() is double d ? (int)d : def;
        double? D(string k) => FitsCard.FindValue(cards, k)?.AsDouble();

        int zbitpix = I("ZBITPIX", 0);
        int width = I("ZNAXIS1", 0), height = I("ZNAXIS", 0) >= 2 ? I("ZNAXIS2", 1) : 1;
        string cmp = (FitsCard.FindValue(cards, "ZCMPTYPE")?.AsString() ?? "").Trim().ToUpperInvariant();
        int znaxis = I("ZNAXIS", 0);
        bool is2D = znaxis >= 2;
        for (int k = 3; k <= znaxis; k++) if (I($"ZNAXIS{k}", 0) != 1) is2D = false;
        var t = new TileCompression
        {
            Is2D = is2D,
            CmpType = cmp,
            ZBitpix = zbitpix,
            Width = width,
            Height = height,
            TileW = I("ZTILE1", width),
            TileH = I("ZTILE2", 1),
            Quantiz = (FitsCard.FindValue(cards, "ZQUANTIZ")?.AsString() ?? "").Trim().ToUpperInvariant(),
        };
        t._ditherSeed = I("ZDITHER0", 1);
        t._blockSize = 32;
        t._riceBytePix = zbitpix == 0 ? 4 : Math.Max(1, Math.Min(4, Math.Abs(zbitpix) / 8));
        for (int n = 1; ; n++)
        {
            var name = FitsCard.FindValue(cards, $"ZNAME{n}")?.AsString();
            if (name is null) break;
            if (FitsCard.FindValue(cards, $"ZVAL{n}")?.AsDouble() is not double v) continue;
            if (name.Trim().Equals("BLOCKSIZE", StringComparison.OrdinalIgnoreCase)) t._blockSize = (int)v;
            else if (name.Trim().Equals("BYTEPIX", StringComparison.OrdinalIgnoreCase)) t._riceBytePix = (int)v;
        }
        // For integer images, the image's own BZERO/BSCALE are ordinary keywords applied after
        // decompression (FitsHdu.Bzero/Bscale); ZSCALE/ZZERO are the float quantization constants.
        t._zscaleKey = D("ZSCALE");
        t._zzeroKey = D("ZZERO");
        t._zblankKey = D("ZBLANK") is double zb ? (int)zb : null;
        if (t.IsFloat && t._zblankKey is null && D("BLANK") is double b) t._zblankKey = (int)b;

        t._rowWidth = I("NAXIS1", 0);
        t._numRows = I("NAXIS2", 0);
        t._tableStart = dataOffset;
        long theap = FitsCard.FindValue(cards, "THEAP")?.AsDouble() is double th ? (long)th : (long)t._rowWidth * t._numRows;
        t._heapStart = dataOffset + theap;

        int tfields = I("TFIELDS", 0), off = 0;
        for (int f = 1; f <= tfields; f++)
        {
            string name = (FitsCard.FindValue(cards, $"TTYPE{f}")?.AsString() ?? "").Trim().ToUpperInvariant();
            var (type, width1) = ParseTform((FitsCard.FindValue(cards, $"TFORM{f}")?.AsString() ?? "").Trim());
            switch (name)
            {
                case "COMPRESSED_DATA": t._compOff = off; t._compType = type; break;
                case "GZIP_COMPRESSED_DATA": t._gzipOff = off; t._gzipType = type; break;
                case "ZSCALE": t._zscaleOff = off; break;
                case "ZZERO": t._zzeroOff = off; break;
                case "ZBLANK": t._zblankOff = off; break;
            }
            off += width1;
        }
        return t;
    }

    private static (char Type, int ByteWidth) ParseTform(string tform)
    {
        int i = 0;
        while (i < tform.Length && char.IsDigit(tform[i])) i++;
        int repeat = i > 0 ? int.Parse(tform[..i], CultureInfo.InvariantCulture) : 1;
        char type = i < tform.Length ? char.ToUpperInvariant(tform[i]) : 'B';
        if (type == 'P') return (type, 8);
        if (type == 'Q') return (type, 16);
        int unit = type switch { 'L' or 'A' or 'B' or 'X' => 1, 'I' => 2, 'J' or 'E' => 4, 'K' or 'D' or 'C' => 8, 'M' => 16, _ => 1 };
        return (type, unit * repeat);
    }

    private byte[] Table(FileStream fs)
    {
        lock (_gate)
        {
            if (_table is not null) return _table;
            var t = new byte[(long)_rowWidth * _numRows];
            fs.Seek(_tableStart, SeekOrigin.Begin);
            fs.ReadExactly(t);
            return _table = t;
        }
    }

    /// <summary>Reads image rows [y0, y0+rows) into <paramref name="dest"/> as physical values:
    /// integer images scaled with the image's BZERO/BSCALE (like an uncompressed frame), quantized
    /// floats restored as float32 values (what astropy returns), nulls as NaN.</summary>
    public void ReadRows(FileStream fs, FitsHdu hdu, int y0, int rows, Span<double> dest)
    {
        if (!IsSupported) throw new InvalidDataException(UnsupportedMessage(Path.GetFileName(fs.Name)));
        var table = Table(fs);
        int w = Width;
        int tilesX = (w + TileW - 1) / TileW;
        int ty0 = y0 / TileH, ty1 = (y0 + rows - 1) / TileH;
        double bz = hdu.Bzero, bs = hdu.Bscale;
        bool scaled = bz != 0.0 || bs != 1.0;
        for (int ty = ty0; ty <= ty1; ty++)
            for (int tx = 0; tx < tilesX; tx++)
            {
                int tileRow = ty * tilesX + tx + 1;          // 1-based BINTABLE row
                int x0 = tx * TileW, ty0px = ty * TileH;
                int tw = Math.Min(TileW, w - x0), th = Math.Min(TileH, Height - ty0px);
                var vals = DecodeTile(fs, table, tileRow, tw * th);
                for (int ry = 0; ry < th; ry++)
                {
                    int y = ty0px + ry;
                    if (y < y0 || y >= y0 + rows) continue;
                    int o = (y - y0) * w + x0;
                    for (int rx = 0; rx < tw; rx++)
                    {
                        double v = vals[ry * tw + rx];
                        if (!IsFloat && scaled) v = bz + bs * v;
                        else if (IsFloat && scaled && !IsQuantized) v = ZBitpix == -32 ? (float)(bz + bs * v) : bz + bs * v;
                        dest[o + rx] = v;
                    }
                }
            }
    }

    // ── Tile decode ───────────────────────────────────────────────────────────

    private const int ZeroValue = -2147483646;   // SUBTRACTIVE_DITHER_2: an exact 0.0 pixel

    private double[] DecodeTile(FileStream fs, byte[] table, int row, int tileLen)
    {
        int rb = (row - 1) * _rowWidth;
        double scale = _zscaleOff >= 0 ? ReadDoubleBE(table, rb + _zscaleOff) : _zscaleKey ?? 1.0;
        double zero = _zzeroOff >= 0 ? ReadDoubleBE(table, rb + _zzeroOff) : _zzeroKey ?? 0.0;
        int? zblank = _zblankOff >= 0 ? BinaryPrimitives.ReadInt32BigEndian(table.AsSpan(rb + _zblankOff, 4)) : _zblankKey;

        byte[]? comp = null;
        if (_compOff >= 0)
        {
            var (count, offset) = Descriptor(table, rb + _compOff, _compType);
            if (count > 0) comp = ReadHeap(fs, offset, count);
        }
        if (comp is null && _gzipOff >= 0)
        {
            // A tile CFITSIO could not compress the normal way: its native pixels, gzipped as-is
            // (raw big-endian floats for a float image even when the others are quantized).
            var (count, offset) = Descriptor(table, rb + _gzipOff, _gzipType);
            if (count > 0)
            {
                var raw = Gunzip(ReadHeap(fs, offset, count));
                return IsFloat ? BytesToFloats(raw, ZBitpix, tileLen) : ToDouble(BytesToInts(raw, ZBitpix, tileLen));
            }
        }
        if (comp is null) return new double[tileLen];     // an empty tile: all zero

        int[] ints;
        if (CmpType is "RICE_1" or "RICE_ONE")
            ints = RiceDecompress(comp, tileLen, _blockSize, _riceBytePix);
        else
        {
            var raw = Gunzip(comp);
            int elem = IsFloat && !IsQuantized ? Math.Abs(ZBitpix) / 8 : Math.Abs(IntBitpix) / 8;
            if (CmpType == "GZIP_2") raw = Unshuffle(raw, elem, tileLen);
            if (IsFloat && !IsQuantized) return BytesToFloats(raw, ZBitpix, tileLen);
            ints = BytesToInts(raw, IntBitpix, tileLen);
        }

        if (!IsFloat) return ToDouble(ints);
        return Unquantize(ints, scale, zero, row, zblank);
    }

    /// <summary>Quantized floats are stored as 32-bit integers whatever the float BITPIX (VariLab #125).</summary>
    private int IntBitpix => IsFloat ? 32 : ZBitpix;

    private double[] Unquantize(int[] input, double scale, double zero, int row, int? zblank)
    {
        bool dither = Quantiz.StartsWith("SUBTRACTIVE_DITHER", StringComparison.Ordinal);
        bool dither2 = Quantiz == "SUBTRACTIVE_DITHER_2";
        var rv = FzRandom.Values;
        int iseed = (int)(((long)row + _ditherSeed - 2) % FzRandom.N);
        if (iseed < 0) iseed += FzRandom.N;
        int next = (int)(rv[iseed] * 500);
        var output = new double[input.Length];
        bool f32 = ZBitpix == -32;
        for (int i = 0; i < input.Length; i++)
        {
            int v = input[i];
            double d;
            if (zblank is int nb && v == nb) d = double.NaN;
            else if (dither2 && v == ZeroValue) d = 0.0;
            else if (dither) d = ((double)v - rv[next] + 0.5) * scale + zero;
            else d = v * scale + zero;
            output[i] = f32 && !double.IsNaN(d) ? (float)d : d;
            if (dither)
            {
                next++;
                if (next == FzRandom.N)
                {
                    iseed++;
                    if (iseed == FzRandom.N) iseed = 0;
                    next = (int)(rv[iseed] * 500);
                }
            }
        }
        return output;
    }

    private static double[] ToDouble(int[] a)
    {
        var d = new double[a.Length];
        for (int i = 0; i < a.Length; i++) d[i] = a[i];
        return d;
    }

    private static readonly int[] NonzeroCount = BuildNonzeroCount();

    private static int[] BuildNonzeroCount()
    {
        var t = new int[256];
        for (int i = 1; i < 256; i++) { int bits = 0, v = i; while (v > 0) { bits++; v >>= 1; } t[i] = bits; }
        return t;
    }

    /// <summary>CFITSIO fits_rdecomp / _short / _byte, sign-extending 16-bit values as CFITSIO does.</summary>
    internal static int[] RiceDecompress(byte[] c, int nx, int nblock, int pixelBytes)
    {
        (int fsbits, int fsmax) = pixelBytes switch { 1 => (3, 6), 2 => (4, 14), _ => (5, 25) };
        int bbits = 1 << fsbits;
        uint outMask = pixelBytes switch { 1 => 0xFFu, 2 => 0xFFFFu, _ => 0xFFFFFFFFu };
        var array = new uint[nx];
        if (nx == 0) return Array.Empty<int>();

        int p = 0;
        uint lastpix = 0;
        for (int k = 0; k < pixelBytes; k++) lastpix = (lastpix << 8) | c[p++];
        uint b = c[p++];
        int nbits = 8, i = 0;
        while (i < nx)
        {
            nbits -= fsbits;
            while (nbits < 0) { b = (b << 8) | c[p++]; nbits += 8; }
            int fs = (int)(b >> nbits) - 1;
            b &= (uint)((1 << nbits) - 1);
            int imax = Math.Min(i + nblock, nx);
            if (fs < 0)
            {
                for (; i < imax; i++) array[i] = lastpix;
            }
            else if (fs == fsmax)
            {
                for (; i < imax; i++)
                {
                    int k = bbits - nbits;
                    uint diff = k >= 32 ? 0 : b << k;
                    for (k -= 8; k >= 0; k -= 8) { b = c[p++]; diff |= b << k; }
                    if (nbits > 0) { b = c[p++]; diff |= b >> (-k); b &= (uint)((1 << nbits) - 1); }
                    else b = 0;
                    diff = (diff & 1) == 0 ? diff >> 1 : ~(diff >> 1);
                    array[i] = (diff + lastpix) & outMask;
                    lastpix = array[i];
                }
            }
            else
            {
                for (; i < imax; i++)
                {
                    while (b == 0) { nbits += 8; b = c[p++]; }
                    int nzero = nbits - NonzeroCount[b];
                    nbits -= nzero + 1;
                    b ^= (uint)(1 << nbits);
                    nbits -= fs;
                    while (nbits < 0) { b = (b << 8) | c[p++]; nbits += 8; }
                    uint diff = ((uint)nzero << fs) | (b >> nbits);
                    b &= (uint)((1 << nbits) - 1);
                    diff = (diff & 1) == 0 ? diff >> 1 : ~(diff >> 1);
                    array[i] = (diff + lastpix) & outMask;
                    lastpix = array[i];
                }
            }
        }
        var result = new int[nx];
        if (pixelBytes == 2) for (int j = 0; j < nx; j++) result[j] = unchecked((short)array[j]);
        else for (int j = 0; j < nx; j++) result[j] = unchecked((int)array[j]);
        return result;
    }

    private static (int Count, long Offset) Descriptor(byte[] t, int o, char type) => type == 'Q'
        ? ((int)BinaryPrimitives.ReadInt64BigEndian(t.AsSpan(o, 8)), BinaryPrimitives.ReadInt64BigEndian(t.AsSpan(o + 8, 8)))
        : (BinaryPrimitives.ReadInt32BigEndian(t.AsSpan(o, 4)), BinaryPrimitives.ReadInt32BigEndian(t.AsSpan(o + 4, 4)));

    private static double ReadDoubleBE(byte[] t, int o) => BinaryPrimitives.ReadDoubleBigEndian(t.AsSpan(o, 8));

    private byte[] ReadHeap(FileStream fs, long offset, int count)
    {
        var buf = new byte[count];
        fs.Seek(_heapStart + offset, SeekOrigin.Begin);
        fs.ReadExactly(buf);
        return buf;
    }

    internal static byte[] Gunzip(byte[] compressed)
    {
        using var src = new MemoryStream(compressed);
        using var gz = new GZipStream(src, CompressionMode.Decompress);
        using var dst = new MemoryStream();
        gz.CopyTo(dst);
        return dst.ToArray();
    }

    internal static byte[] Unshuffle(byte[] raw, int elemBytes, int count)
    {
        if (elemBytes <= 1) return raw;
        var o = new byte[raw.Length];
        int n = Math.Min(count, raw.Length / elemBytes);
        for (int b = 0; b < elemBytes; b++)
            for (int i = 0; i < n; i++)
                o[i * elemBytes + b] = raw[b * n + i];
        return o;
    }

    private static int[] BytesToInts(byte[] raw, int bitpix, int count)
    {
        var r = new int[count];
        int bpp = Math.Abs(bitpix) / 8;
        for (int i = 0; i < count; i++)
        {
            int o = i * bpp;
            r[i] = bitpix switch
            {
                8 => raw[o],
                16 => (short)((raw[o] << 8) | raw[o + 1]),
                32 => (raw[o] << 24) | (raw[o + 1] << 16) | (raw[o + 2] << 8) | raw[o + 3],
                _ => 0,
            };
        }
        return r;
    }

    private static double[] BytesToFloats(byte[] raw, int bitpix, int count)
    {
        var r = new double[count];
        for (int i = 0; i < count; i++)
            r[i] = bitpix == -64
                ? BinaryPrimitives.ReadDoubleBigEndian(raw.AsSpan(i * 8, 8))
                : BinaryPrimitives.ReadSingleBigEndian(raw.AsSpan(i * 4, 4));
        return r;
    }

    // ── Header translation ─────────────────────────────────────────────────────

    private static readonly HashSet<string> TableOnly = new(StringComparer.Ordinal)
    {
        "XTENSION", "BITPIX", "NAXIS", "PCOUNT", "GCOUNT", "TFIELDS", "THEAP", "EXTNAME", "EXTVER",
        "ZIMAGE", "ZCMPTYPE", "ZBITPIX", "ZNAXIS", "ZQUANTIZ", "ZDITHER0", "ZSIMPLE", "ZEXTEND", "ZTENSION",
        "ZPCOUNT", "ZGCOUNT", "ZHECKSUM", "ZDATASUM", "ZBLANK", "ZSCALE", "ZZERO", "ZBLOCKED", "ZMASKCMP",
        "CHECKSUM", "DATASUM", "END",
    };

    private static bool IsTableCard(string card, bool isFloat)
    {
        var kw = FitsCard.Keyword(card);
        if (TableOnly.Contains(kw)) return true;
        if (isFloat && kw is "BLANK") return true;
        foreach (var p in new[] { "TTYPE", "TFORM", "TUNIT", "TDIM", "TSCAL", "TZERO", "TNULL", "TDISP", "ZNAXIS", "ZTILE", "ZNAME", "ZVAL", "NAXIS" })
            if (kw.StartsWith(p, StringComparison.Ordinal) && kw.Length > p.Length && kw[p.Length..].All(char.IsDigit)) return true;
        return false;
    }

    /// <summary>The image header a compressed HDU stands for (what astropy shows as the
    /// CompImageHDU's header): regenerated SIMPLE/BITPIX/NAXIS cards, then every card that isn't
    /// part of the compression table, in order.</summary>
    public List<string> ImageCards(IReadOnlyList<string> tableCards)
    {
        var cards = new List<string>
        {
            FitsCard.Logical("SIMPLE", true, "conforms to FITS standard"),
            FitsCard.Integer("BITPIX", ZBitpix, "array data type"),
            FitsCard.Integer("NAXIS", 2, "number of array dimensions"),
            FitsCard.Integer("NAXIS1", Width),
            FitsCard.Integer("NAXIS2", Height),
        };
        foreach (var c in tableCards)
            if (!IsTableCard(c, IsFloat)) cards.Add(c);
        return cards;
    }
}

/// <summary>CFITSIO's dither random sequence (fits_init_randoms): 10 000 values from the
/// Park–Miller generator, shared by the quantizer and the decoder.</summary>
internal static class FzRandom
{
    public const int N = 10000;
    public static readonly float[] Values = Build();

    private static float[] Build()
    {
        var v = new float[N];
        double a = 16807.0, m = 2147483647.0, seed = 1.0;
        for (int i = 0; i < N; i++)
        {
            double temp = a * seed;
            seed = temp - m * (int)(temp / m);
            v[i] = (float)(seed / m);
        }
        return v;
    }
}

/// <summary>Writes a float32 image as a tile-compressed FITS file (.fz): an empty primary HDU and a
/// BINTABLE compressed-image extension, one tile per image row (fpack's default), every original
/// header card kept. Quantization follows CFITSIO's fits_quantize_float: the step is the tile's
/// background noise (the smallest of CFITSIO's 2nd/3rd/5th-order MAD estimates) ÷ q.</summary>
public static class FzWriter
{
    /// <summary><paramref name="InfinitePixels"/>: ±Infinity pixels, which a quantized file can't
    /// hold; they are stored as blank (ZBLANK) and read back as NaN.</summary>
    public sealed record Result(long Bytes, double MaxError, double MaxStepRatio, int InfinitePixels = 0);

    private const int NullValue = -2147483647;     // CFITSIO NULL_VALUE (ZBLANK) for NaN pixels
    private const int ZeroValue = -2147483646;     // SUBTRACTIVE_DITHER_2: exact 0.0
    private const double MaxLevels = 2.0e9;         // keep quantized values clear of the reserved ints

    /// <summary>Compresses <paramref name="data"/> into <paramref name="path"/> (through a .part
    /// file). <paramref name="imageCards"/> is the image header (structural cards are regenerated).
    /// The file is then read back with FITS Calibrator's own reader and checked pixel by pixel; a
    /// failed check throws and leaves nothing at <paramref name="path"/>.</summary>
    public static Result Write(string path, IReadOnlyList<string> imageCards, ReadOnlySpan<float> data,
                               int width, int height, FzOptions opt)
    {
        if (opt.Type == FzType.None) throw new ArgumentException("No compression type chosen.");
        if (opt.Lossless && opt.Type == FzType.Rice1)
            throw new ArgumentException("RICE_1 cannot store floating-point pixels losslessly; choose a quantize level, or GZIP.");

        bool quant = !opt.Lossless;
        int seed = DitherSeed(Path.GetFileName(path));
        int tiles = height;
        var comp = new byte[tiles][];
        var zscale = new double[tiles];
        var zzero = new double[tiles];
        var src = data.ToArray();

        Parallel.For(0, tiles, t =>
        {
            var row = new ReadOnlySpan<float>(src, t * width, width);
            if (!quant)
            {
                var bytes = new byte[width * 4];
                for (int i = 0; i < width; i++) BinaryPrimitives.WriteSingleBigEndian(bytes.AsSpan(i * 4, 4), row[i]);
                if (opt.Type == FzType.Gzip2) bytes = Shuffle(bytes, 4, width);
                comp[t] = Gzip(bytes);
                return;
            }
            var ints = Quantize(row, opt, t + 1, seed, out zscale[t], out zzero[t]);
            if (opt.Type == FzType.Rice1) comp[t] = RiceCompress(ints, 32);
            else
            {
                var bytes = new byte[width * 4];
                for (int i = 0; i < width; i++) BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(i * 4, 4), ints[i]);
                if (opt.Type == FzType.Gzip2) bytes = Shuffle(bytes, 4, width);
                comp[t] = Gzip(bytes);
            }
        });

        // ── Header ──
        int maxLen = comp.Max(c => c.Length);
        long heap = comp.Sum(c => (long)c.Length);
        if (heap > int.MaxValue) throw new InvalidDataException("Compressed image is too large for 32-bit table descriptors.");
        int rowBytes = 8 + (quant ? 16 : 0);
        var ext = new List<string>
        {
            Str("XTENSION", "BINTABLE", "binary table extension"),
            FitsCard.Integer("BITPIX", 8, "8-bit bytes"),
            FitsCard.Integer("NAXIS", 2, "2-dimensional binary table"),
            FitsCard.Integer("NAXIS1", rowBytes, "width of table in bytes"),
            FitsCard.Integer("NAXIS2", tiles, "number of rows in table"),
            FitsCard.Integer("PCOUNT", heap, "size of special data area"),
            FitsCard.Integer("GCOUNT", 1, "one data group (required keyword)"),
            FitsCard.Integer("TFIELDS", quant ? 3 : 1, "number of fields in each row"),
            Str("TTYPE1", "COMPRESSED_DATA", "label for field   1"),
            Str("TFORM1", $"1PB({maxLen})", "data format of field: variable length array"),
        };
        if (quant)
        {
            ext.Add(Str("TTYPE2", "ZSCALE", "label for field   2"));
            ext.Add(Str("TFORM2", "1D", "data format of field: 8-byte DOUBLE"));
            ext.Add(Str("TTYPE3", "ZZERO", "label for field   3"));
            ext.Add(Str("TFORM3", "1D", "data format of field: 8-byte DOUBLE"));
        }
        ext.Add(FitsCard.Logical("ZIMAGE", true, "extension contains compressed image"));
        ext.Add(FitsCard.Integer("ZTILE1", width, "size of tiles to be compressed"));
        ext.Add(FitsCard.Integer("ZTILE2", 1, "size of tiles to be compressed"));
        ext.Add(Str("ZCMPTYPE", FzOptions.Name(opt.Type), "compression algorithm"));
        if (opt.Type == FzType.Rice1)
        {
            ext.Add(Str("ZNAME1", "BLOCKSIZE", "compression block size"));
            ext.Add(FitsCard.Integer("ZVAL1", 32, "pixels per block"));
            ext.Add(Str("ZNAME2", "BYTEPIX", "bytes per pixel (1, 2, 4, or 8)"));
            ext.Add(FitsCard.Integer("ZVAL2", 4, "bytes per pixel (1, 2, 4, or 8)"));
        }
        if (quant)
        {
            ext.Add(Str("ZQUANTIZ", FzOptions.Name(opt.Dither), "Pixel Quantization Algorithm"));
            if (opt.Dither != FzDither.NoDither)
                ext.Add(FitsCard.Integer("ZDITHER0", seed, "dithering offset when quantizing floats"));
        }
        else ext.Add(Str("ZQUANTIZ", "NONE", "Lossless compression without quantization"));
        ext.Add(FitsCard.Logical("ZSIMPLE", true, "file does conform to FITS standard"));
        ext.Add(FitsCard.Integer("ZBITPIX", -32, "data type of original image"));
        ext.Add(FitsCard.Integer("ZNAXIS", 2, "dimension of original image"));
        ext.Add(FitsCard.Integer("ZNAXIS1", width, "length of original image axis"));
        ext.Add(FitsCard.Integer("ZNAXIS2", height, "length of original image axis"));
        foreach (var c in imageCards)
            if (!IsImageStructural(c)) ext.Add(FitsCard.Pad(c));
        if (quant) ext.Add(FitsCard.Integer("ZBLANK", NullValue, "null value in the compressed integer array"));

        var primary = new List<string>
        {
            FitsCard.Logical("SIMPLE", true, "file does conform to FITS standard"),
            FitsCard.Integer("BITPIX", 8, "number of bits per data pixel"),
            FitsCard.Integer("NAXIS", 0, "number of data axes"),
            FitsCard.Logical("EXTEND", true, "FITS dataset may contain extensions"),
        };

        // ── Write ──
        var tmp = path + ".part";
        try
        {
            using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20))
            {
                fs.Write(HeaderBytes(primary));
                fs.Write(HeaderBytes(ext));
                var rowBuf = new byte[rowBytes];
                long off = 0;
                for (int t = 0; t < tiles; t++)
                {
                    BinaryPrimitives.WriteInt32BigEndian(rowBuf.AsSpan(0, 4), comp[t].Length);
                    BinaryPrimitives.WriteInt32BigEndian(rowBuf.AsSpan(4, 4), (int)off);
                    if (quant)
                    {
                        BinaryPrimitives.WriteDoubleBigEndian(rowBuf.AsSpan(8, 8), zscale[t]);
                        BinaryPrimitives.WriteDoubleBigEndian(rowBuf.AsSpan(16, 8), zzero[t]);
                    }
                    fs.Write(rowBuf);
                    off += comp[t].Length;
                }
                foreach (var c in comp) fs.Write(c);
                long dataBytes = (long)rowBytes * tiles + heap;
                int pad = (int)((FitsFile.Block - dataBytes % FitsFile.Block) % FitsFile.Block);
                if (pad > 0) fs.Write(new byte[pad]);
            }

            var (maxErr, maxRatio, inf) = Verify(tmp, src, width, height, quant, zscale, opt);
            long size = new FileInfo(tmp).Length;
            File.Move(tmp, path, overwrite: true);
            return new Result(size, maxErr, maxRatio, inf);
        }
        catch
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            throw;
        }
    }

    /// <summary>Reads the written file back and checks every pixel: within half a quantization step
    /// (exact for lossless), NaNs still NaN, and (DITHER_2) exact zeros still exactly zero.</summary>
    private static (double MaxErr, double MaxRatio, int Infinite) Verify(string file, float[] src, int width, int height,
                                                           bool quant, double[] zscale, FzOptions opt)
    {
        double[] back;
        FitsHdu hdu;
        try { back = FitsFile.ReadImageDouble(file, out hdu); }
        catch (Exception ex) { throw new InvalidDataException($"the compressed file could not be read back ({ex.Message})"); }
        if (hdu.Width != width || hdu.Height != height)
            throw new InvalidDataException($"the compressed file reads back as {hdu.Width}×{hdu.Height}, not {width}×{height}");
        double maxErr = 0, maxRatio = 0;
        int infinite = 0;
        for (int y = 0; y < height; y++)
        {
            double step = quant ? zscale[y] : 0;
            for (int x = 0; x < width; x++)
            {
                int i = y * width + x;
                float a = src[i];
                double b = back[i];
                if (float.IsNaN(a))
                {
                    if (!double.IsNaN(b)) throw new InvalidDataException($"pixel ({x + 1},{y + 1}) was NaN and reads back as {b}");
                    continue;
                }
                if (quant && float.IsInfinity(a))
                {
                    // Quantized tiles store ±Infinity as blank, like NaN (see Quantize).
                    if (!double.IsNaN(b)) throw new InvalidDataException($"pixel ({x + 1},{y + 1}) was {a} and reads back as {b}, not blank");
                    infinite++;
                    continue;
                }
                if (double.IsNaN(b)) throw new InvalidDataException($"pixel ({x + 1},{y + 1}) was {a} and reads back as NaN");
                if (!quant)
                {
                    if ((float)b != a) throw new InvalidDataException($"pixel ({x + 1},{y + 1}) was {a} and reads back as {b} (lossless)");
                    continue;
                }
                if (a == 0f && opt.Dither == FzDither.SubtractiveDither2 && b != 0.0)
                    throw new InvalidDataException($"pixel ({x + 1},{y + 1}) was exactly 0 and reads back as {b}");
                double err = Math.Abs(b - a);
                // Half a step, plus float32 rounding of the restored value.
                double tol = 0.5 * step * (1 + 1e-6) + Math.Abs(a) * 1.2e-7 + 1e-30;
                if (err > tol)
                    throw new InvalidDataException($"pixel ({x + 1},{y + 1}) was {a} and reads back as {b}, more than half a quantization step ({step:G4}) away");
                if (err > maxErr) maxErr = err;
                if (step > 0 && err / step > maxRatio) maxRatio = err / step;
            }
        }
        return (maxErr, maxRatio, infinite);
    }

    private static string Str(string key, string value, string comment) => FitsCard.String(key, value, comment).First();

    private static bool IsImageStructural(string card)
    {
        var kw = FitsCard.Keyword(card);
        if (kw is "SIMPLE" or "XTENSION" or "BITPIX" or "NAXIS" or "EXTEND" or "PCOUNT" or "GCOUNT"
            or "BZERO" or "BSCALE" or "BLANK" or "CHECKSUM" or "DATASUM" or "END" or "EXTNAME") return true;
        return kw.StartsWith("NAXIS", StringComparison.Ordinal) && kw.Length > 5 && kw[5..].All(char.IsDigit);
    }

    private static byte[] HeaderBytes(IReadOnlyList<string> cards)
    {
        int n = cards.Count + 1;
        int blocks = (n * 80 + FitsFile.Block - 1) / FitsFile.Block;
        var bytes = new byte[blocks * FitsFile.Block];
        bytes.AsSpan().Fill((byte)' ');
        for (int i = 0; i < cards.Count; i++)
            Encoding.ASCII.GetBytes(FitsCard.Pad(cards[i]), bytes.AsSpan(i * 80, 80));
        Encoding.ASCII.GetBytes(FitsCard.Pad("END"), bytes.AsSpan(cards.Count * 80, 80));
        return bytes;
    }

    /// <summary>A stable ZDITHER0 in 1..10000 from the file name (CFITSIO picks one from the clock;
    /// any value works, a stable one makes re-runs byte-identical).</summary>
    private static int DitherSeed(string name)
    {
        uint h = 2166136261;
        foreach (char ch in name) { h ^= ch; h *= 16777619; }
        return (int)(h % 10000) + 1;
    }

    // ── Quantization (CFITSIO quantize.c: fits_quantize_float + FnNoise5_float) ──

    internal static int[] Quantize(ReadOnlySpan<float> f, FzOptions opt, int row, int ditherSeed,
                                   out double delta, out double zeropt)
    {
        int n = f.Length;
        Noise(f, out double noise2, out double noise3, out double noise5, out double minv, out double maxv, out int ngood);
        double stdev = noise3;
        if (noise2 != 0 && noise2 < stdev) stdev = noise2;
        if (noise5 != 0 && noise5 < stdev) stdev = noise5;
        delta = stdev / opt.QuantizeLevel;
        if (ngood == 0) { minv = 0; maxv = 0; }
        // CFITSIO stores a tile it can't quantize (zero noise, or too wide a range) losslessly in a
        // GZIP_COMPRESSED_DATA column; some readers mishandle that, so instead such a tile gets a
        // step small enough to be effectively exact, or just wide enough to fit the range.
        if (!(delta > 0)) delta = Math.Max(Math.Max(Math.Abs(minv), Math.Abs(maxv)), 1.0) * 1e-7;
        if ((maxv - minv) / delta > MaxLevels) delta = (maxv - minv) / MaxLevels;

        zeropt = minv;
        long iq = (long)(zeropt / delta + 0.5);       // CFITSIO: zero point a whole number of steps
        zeropt = iq * delta;

        var outp = new int[n];
        bool dither = opt.Dither != FzDither.NoDither;
        bool dither2 = opt.Dither == FzDither.SubtractiveDither2;
        var rv = FzRandom.Values;
        int iseed = (int)(((long)row + ditherSeed - 2) % FzRandom.N);
        int next = (int)(rv[iseed] * 500);
        for (int i = 0; i < n; i++)
        {
            float v = f[i];
            // CFITSIO's fits_quantize_float only blanks NaN (the null value); ±Infinity would make the
            // tile's range and step infinite. A calibrated light gets ±Infinity where the master flat
            // is 0 (a dead pixel), so those are blanked too: one such pixel must not stop the frame.
            if (!float.IsFinite(v)) outp[i] = NullValue;
            else if (dither2 && v == 0f) outp[i] = ZeroValue;
            else if (dither) outp[i] = Nint(((double)v - zeropt) / delta + rv[next] - 0.5);
            else outp[i] = Nint(((double)v - zeropt) / delta);
            if (dither)
            {
                next++;
                if (next == FzRandom.N)
                {
                    iseed++;
                    if (iseed == FzRandom.N) iseed = 0;
                    next = (int)(rv[iseed] * 500);
                }
            }
        }
        return outp;
    }

    private static int Nint(double x) => (int)(x >= 0 ? x + 0.5 : x - 0.5);

    /// <summary>CFITSIO FnNoise5_float for one row: MAD-based noise from 2nd, 3rd and 5th-order
    /// differences of pixels two apart, ignoring NaNs and flat (constant) stretches.</summary>
    private static void Noise(ReadOnlySpan<float> f, out double noise2, out double noise3, out double noise5,
                              out double minv, out double maxv, out int ngood)
    {
        noise2 = noise3 = noise5 = 0;
        minv = double.MaxValue; maxv = double.MinValue; ngood = 0;
        var good = new float[f.Length];
        foreach (var v in f)
        {
            if (!float.IsFinite(v)) continue;     // NaN and ±Infinity are blanked by Quantize
            good[ngood++] = v;
            if (v < minv) minv = v;
            if (v > maxv) maxv = v;
        }
        if (ngood < 9) { if (ngood == 0) { minv = maxv = 0; } return; }
        var d2 = new float[ngood];
        var d3 = new float[ngood];
        var d5 = new float[ngood];
        int n2 = 0, n3 = 0;
        for (int i = 8; i < ngood; i++)
        {
            float v1 = good[i - 8], v3 = good[i - 6], v4 = good[i - 5], v5 = good[i - 4],
                  v6 = good[i - 3], v7 = good[i - 2], v9 = good[i];
            if (!(v5 == v6 && v6 == v7)) d2[n2++] = Math.Abs(v5 - v7);
            if (!(v3 == v4 && v4 == v5 && v5 == v6 && v6 == v7))
            {
                d3[n3] = Math.Abs(2 * v5 - v3 - v7);
                d5[n3] = Math.Abs(6 * v5 - 4 * v3 - 4 * v7 + v1 + v9);
                n3++;
            }
        }
        if (n2 > 0) noise2 = 1.0483579 * Median(d2, n2);
        if (n3 > 0)
        {
            noise3 = 0.6052697 * Median(d3, n3);
            noise5 = 0.1772048 * Median(d5, n3);
        }
    }

    private static double Median(float[] a, int n)
    {
        Array.Sort(a, 0, n);
        return (n & 1) == 1 ? a[n / 2] : 0.5 * (a[n / 2 - 1] + a[n / 2]);
    }

    // ── RICE_1 (CFITSIO ricecomp.c fits_rcomp, 32-bit) ──

    internal static byte[] RiceCompress(int[] a, int nblock)
    {
        const int fsbits = 5, fsmax = 25, bbits = 32;
        int nx = a.Length;
        var o = new MemoryStream(nx * 2 + 16);
        uint bitbuf = 0;
        int bitsToGo = 8;

        void Put(uint bits, int n)
        {
            if (bitsToGo + n > 32)
            {
                bitbuf <<= bitsToGo;
                bitbuf |= (bits >> (n - bitsToGo)) & Mask(bitsToGo);
                o.WriteByte((byte)bitbuf);
                n -= bitsToGo;
                bitsToGo = 8;
            }
            bitbuf = n == 32 ? 0 : bitbuf << n;
            bitbuf |= bits & Mask(n);
            bitsToGo -= n;
            while (bitsToGo <= 0)
            {
                o.WriteByte((byte)(bitbuf >> (-bitsToGo)));
                bitsToGo += 8;
            }
        }

        Put(unchecked((uint)a[0]), 32);
        int lastpix = a[0];
        var diff = new uint[nblock];
        int thisblock = nblock;
        for (int i = 0; i < nx; i += nblock)
        {
            if (nx - i < nblock) thisblock = nx - i;
            double pixelsum = 0;
            for (int j = 0; j < thisblock; j++)
            {
                int nextpix = a[i + j];
                int pdiff = unchecked(nextpix - lastpix);
                diff[j] = unchecked((uint)(pdiff < 0 ? ~(pdiff << 1) : (pdiff << 1)));
                pixelsum += diff[j];
                lastpix = nextpix;
            }
            double dpsum = (pixelsum - (thisblock / 2) - 1) / thisblock;
            if (dpsum < 0) dpsum = 0.0;
            uint psum = ((uint)dpsum) >> 1;
            int fs;
            for (fs = 0; psum > 0; fs++) psum >>= 1;

            if (fs >= fsmax)
            {
                Put((uint)(fsmax + 1), fsbits);
                for (int j = 0; j < thisblock; j++) Put(diff[j], bbits);
            }
            else if (fs == 0 && pixelsum == 0)
            {
                Put(0, fsbits);
            }
            else
            {
                Put((uint)(fs + 1), fsbits);
                uint fsmask = (1u << fs) - 1;
                for (int j = 0; j < thisblock; j++)
                {
                    uint v = diff[j];
                    int top = (int)(v >> fs);
                    if (bitsToGo >= top + 1)
                    {
                        bitbuf <<= top + 1;
                        bitbuf |= 1;
                        bitsToGo -= top + 1;
                    }
                    else
                    {
                        bitbuf <<= bitsToGo;
                        o.WriteByte((byte)bitbuf);
                        for (top -= bitsToGo; top >= 8; top -= 8) o.WriteByte(0);
                        bitbuf = 1;
                        bitsToGo = 7 - top;
                    }
                    if (fs > 0)
                    {
                        bitbuf <<= fs;
                        bitbuf |= v & fsmask;
                        bitsToGo -= fs;
                        while (bitsToGo <= 0)
                        {
                            o.WriteByte((byte)(bitbuf >> (-bitsToGo)));
                            bitsToGo += 8;
                        }
                    }
                }
            }
        }
        if (bitsToGo < 8) o.WriteByte((byte)(bitbuf << bitsToGo));
        return o.ToArray();
    }

    private static uint Mask(int n) => n >= 32 ? 0xFFFFFFFFu : (1u << n) - 1;

    // ── GZIP ──

    internal static byte[] Gzip(byte[] raw)
    {
        using var dst = new MemoryStream(raw.Length / 2 + 64);
        using (var gz = new GZipStream(dst, CompressionLevel.Optimal, leaveOpen: true))
            gz.Write(raw);
        return dst.ToArray();
    }

    internal static byte[] Shuffle(byte[] raw, int elemBytes, int count)
    {
        var o = new byte[raw.Length];
        for (int b = 0; b < elemBytes; b++)
            for (int i = 0; i < count; i++)
                o[b * count + i] = raw[i * elemBytes + b];
        return o;
    }
}
