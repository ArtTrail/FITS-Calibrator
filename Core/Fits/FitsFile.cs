using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace FitsCalibrator.Core.Fits;

/// <summary>The array type astropy hands back for an HDU's pixels once BZERO/BSCALE are applied.
/// The calibration engine follows numpy's type-promotion rules on these so its arithmetic matches
/// the Python (ccdproc) versions of FITS Calibrator exactly — see CalibrationEngine.</summary>
public enum PixelType { UInt8, Int16, UInt16, Int32, UInt32, Float32, Float64 }

/// <summary>One header-and-data unit. Header cards are kept as the raw 80-character records from the
/// file (END excluded), so a calibrated file carries the original header text unchanged.</summary>
public sealed class FitsHdu
{
    public int Index { get; init; }
    public long HeaderOffset { get; init; }
    public long DataOffset { get; init; }
    public long DataBytes { get; init; }
    public List<string> Cards { get; init; } = new();

    public int Bitpix { get; init; }
    public int Naxis { get; init; }
    public long[] Axes { get; init; } = Array.Empty<long>();
    public double Bzero { get; init; }
    public double Bscale { get; init; } = 1.0;
    public bool IsCompressed { get; init; }
    /// <summary>Issues #30/#31: the tile-compression layout when this HDU is a compressed image
    /// (.fz). Its Bitpix/Axes/Cards are then the IMAGE's (ZBITPIX, ZNAXISn, translated header), while
    /// DataOffset/DataBytes still describe the compressed table on disk.</summary>
    public TileCompression? Tiles { get; init; }

    public int Width => Axes.Length > 0 ? (int)Axes[0] : 0;
    public int Height => Axes.Length > 1 ? (int)Axes[1] : 0;

    /// <summary>A plain (uncompressed) 2-D image with pixels — what astropy reports as
    /// <c>hdu.data.ndim == 2</c>.</summary>
    public bool IsImage2D => IsCompressed
        ? Tiles is { IsSupported: true, Is2D: true } && Naxis == 2 && Width > 0 && Height > 0
        : Naxis == 2 && Width > 0 && Height > 0 && Bitpix != 0
                             && (Index == 0 || string.Equals(GetString("XTENSION")?.Trim(), "IMAGE", StringComparison.OrdinalIgnoreCase));

    public PixelType PixelType => Bitpix switch
    {
        8 => Bscale == 1.0 && Bzero == 0.0 ? PixelType.UInt8 : PixelType.Float32,
        16 => Bscale == 1.0 && Bzero == 32768.0 ? PixelType.UInt16
            : Bscale == 1.0 && Bzero == 0.0 ? PixelType.Int16 : PixelType.Float32,
        32 => Bscale == 1.0 && Bzero == 2147483648.0 ? PixelType.UInt32
            : Bscale == 1.0 && Bzero == 0.0 ? PixelType.Int32 : PixelType.Float64,
        -32 => PixelType.Float32,
        _ => PixelType.Float64,
    };

    public string? GetString(string keyword) => FitsCard.FindValue(Cards, keyword)?.AsString();
    public FitsValue? GetValue(string keyword) => FitsCard.FindValue(Cards, keyword);
    public double? GetDouble(string keyword) => FitsCard.FindValue(Cards, keyword)?.AsDouble();
}

/// <summary>A parsed header value, keeping enough type information to reproduce Python's
/// <c>str(header[key])</c> (used in master-frame file names).</summary>
public sealed record FitsValue(string Raw, bool IsString, bool IsLogical, bool IsInteger)
{
    public string AsString() => IsString ? Raw : Raw.Trim();

    public double? AsDouble()
    {
        var s = Raw.Trim();
        if (IsLogical) return null;
        s = s.Replace('D', 'E').Replace('d', 'e');
        return double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : null;
    }

    /// <summary>Python <c>str()</c> of the value as astropy would return it: strings as-is,
    /// integers without a decimal point, floats in Python's shortest repr ("-10.0", "1.5"),
    /// logicals "True"/"False".</summary>
    public string ToPythonStr()
    {
        if (IsString) return Raw;
        if (IsLogical) return Raw.Trim() == "T" ? "True" : "False";
        if (IsInteger)
            return long.TryParse(Raw.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var l)
                ? l.ToString(CultureInfo.InvariantCulture) : Raw.Trim();
        var d = AsDouble();
        return d is null ? Raw.Trim() : PyFloat.Repr(d.Value);
    }
}

/// <summary>Python float repr (shortest round-trip, ".0" on integral values, "e-05" exponents).</summary>
public static class PyFloat
{
    public static string Repr(double v)
    {
        if (double.IsNaN(v)) return "nan";
        if (double.IsPositiveInfinity(v)) return "inf";
        if (double.IsNegativeInfinity(v)) return "-inf";
        if (v == 0) return double.IsNegative(v) ? "-0.0" : "0.0";

        // Shortest round-trip digits ("R"), laid out the way Python's repr does: fixed notation
        // when the decimal exponent is in [-4, 16), scientific otherwise.
        string shortest = v.ToString("R", CultureInfo.InvariantCulture);
        bool neg = shortest.StartsWith('-');
        string s = neg ? shortest[1..] : shortest;
        int ePos = s.IndexOfAny(new[] { 'E', 'e' });
        string mant = ePos >= 0 ? s[..ePos] : s;
        int expPart = ePos >= 0 ? int.Parse(s[(ePos + 1)..], CultureInfo.InvariantCulture) : 0;
        int dot = mant.IndexOf('.');
        string intPart = dot >= 0 ? mant[..dot] : mant;
        string all = intPart + (dot >= 0 ? mant[(dot + 1)..] : "");
        int firstNonZero = 0;
        while (firstNonZero < all.Length && all[firstNonZero] == '0') firstNonZero++;
        int exp10 = intPart.Length - 1 - firstNonZero + expPart;
        string digits = all[firstNonZero..].TrimEnd('0');
        if (digits.Length == 0) digits = "0";

        string body;
        if (exp10 < -4 || exp10 >= 16) body = Sci(digits, exp10);
        else if (exp10 >= 0)
            body = digits.Length <= exp10 + 1
                ? digits + new string('0', exp10 + 1 - digits.Length) + ".0"
                : digits[..(exp10 + 1)] + "." + digits[(exp10 + 1)..];
        else body = "0." + new string('0', -exp10 - 1) + digits;
        return neg ? "-" + body : body;

        static string Sci(string digits, int exp10)
        {
            string m = digits.Length == 1 ? digits : digits[0] + "." + digits[1..];
            return m + "e" + (exp10 < 0 ? "-" : "+") + Math.Abs(exp10).ToString("00", CultureInfo.InvariantCulture);
        }
    }
}

/// <summary>Helpers for raw 80-character header cards.</summary>
public static class FitsCard
{
    public static string Keyword(string card) => card.Length >= 8 ? card[..8].TrimEnd() : card.TrimEnd();

    public static bool HasValue(string card) => card.Length >= 10 && card[8] == '=' && card[9] == ' ';

    /// <summary>Finds a keyword's value (first occurrence), joining CONTINUE cards for long strings.</summary>
    public static FitsValue? FindValue(IReadOnlyList<string> cards, string keyword)
    {
        keyword = keyword.ToUpperInvariant();
        for (int i = 0; i < cards.Count; i++)
        {
            var c = cards[i];
            if (!HasValue(c) || Keyword(c) != keyword) continue;
            var v = ParseValue(c[10..]);
            if (v is null) return null;
            if (v.IsString)
            {
                var text = v.Raw;
                int j = i + 1;
                while (text.EndsWith('&') && j < cards.Count && Keyword(cards[j]) == "CONTINUE")
                {
                    var cont = ParseValue(cards[j][8..]);
                    if (cont is null || !cont.IsString) break;
                    text = text[..^1] + cont.Raw;
                    j++;
                }
                return v with { Raw = text };
            }
            return v;
        }
        return null;
    }

    /// <summary>Parses the value field (everything after "= ").</summary>
    public static FitsValue? ParseValue(string field)
    {
        var s = field.TrimStart();
        if (s.Length == 0) return null;
        if (s[0] == '\'')
        {
            var sb = new StringBuilder();
            int i = 1;
            while (i < s.Length)
            {
                if (s[i] == '\'')
                {
                    if (i + 1 < s.Length && s[i + 1] == '\'') { sb.Append('\''); i += 2; continue; }
                    break;
                }
                sb.Append(s[i]); i++;
            }
            // FITS: trailing spaces in a string value are not significant; leading ones are.
            return new FitsValue(sb.ToString().TrimEnd(), true, false, false);
        }
        int slash = s.IndexOf('/');
        var token = (slash >= 0 ? s[..slash] : s).Trim();
        if (token.Length == 0) return null;
        if (token is "T" or "F") return new FitsValue(token, false, true, false);
        bool isInt = token.All(ch => char.IsDigit(ch) || ch == '+' || ch == '-');
        return new FitsValue(token, false, false, isInt);
    }

    // ── Card formatting (fixed format, FITS standard §4.2) ─────────────────────────────────

    public static string Pad(string s) => s.Length >= 80 ? s[..80] : s.PadRight(80);

    public static string Logical(string key, bool value, string? comment = null) =>
        Pad(key.PadRight(8) + "= " + (value ? "T" : "F").PadLeft(20) + Comment(comment));

    public static string Integer(string key, long value, string? comment = null) =>
        Pad(key.PadRight(8) + "= " + value.ToString(CultureInfo.InvariantCulture).PadLeft(20) + Comment(comment));

    /// <summary>A float formatted the way astropy writes one (<c>f"{v:.16G}"</c>, ".0" added to
    /// integral values), right-justified to column 30.</summary>
    public static string Real(string key, double value, string? comment = null) =>
        Pad(key.PadRight(8) + "= " + FormatReal(value).PadLeft(20) + Comment(comment));

    public static string FormatReal(double value)
    {
        string s = value.ToString("G16", CultureInfo.InvariantCulture);
        if (!s.Contains('.') && !s.Contains('E')) s += ".0";
        else if (s.Contains('E') && !s.Contains('.'))
        {
            int e = s.IndexOf('E');
            s = s[..e] + ".0" + s[e..];
        }
        return s;
    }

    /// <summary>A string card (value at column 11, at least 8 characters inside the quotes, as
    /// FITS requires); long values continue on CONTINUE cards with the '&amp;' convention, like
    /// astropy does.</summary>
    public static IEnumerable<string> String(string key, string value, string? comment = null)
    {
        var escaped = value.Replace("'", "''");
        string prefix = key.PadRight(8) + "= ";
        string single = prefix + Quote(escaped) + Comment(comment);
        if (escaped.Length <= 68 && single.Length <= 80)
        {
            yield return Pad(single);
            yield break;
        }
        // Split into chunks of at most 67 characters + '&'.
        var chunks = SplitLong(escaped, 67);
        for (int i = 0; i < chunks.Count; i++)
        {
            bool last = i == chunks.Count - 1;
            string text = chunks[i] + (last ? "" : "&");
            string line = (i == 0 ? prefix : "CONTINUE  ") + "'" + text + "'";
            yield return Pad(line);
        }
    }

    /// <summary>A HIERARCH card, e.g. <c>HIERARCH SUBTRACT_DARK = 'subdark ' / ...</c>.</summary>
    public static string HierarchString(string key, string value, string? comment = null) =>
        Pad("HIERARCH " + key + " = '" + value.Replace("'", "''").PadRight(8) + "'" + Comment(comment));

    public static string History(string text) => Pad("HISTORY " + text);

    // astropy: the quoted string is at least 8 characters inside the quotes and the whole
    // value field is left-justified in 20 columns.
    private static string Quote(string escaped) => ("'" + escaped.PadRight(8) + "'").PadRight(20);

    private static string Comment(string? comment) => string.IsNullOrEmpty(comment) ? "" : " / " + comment;

    private static List<string> SplitLong(string s, int max)
    {
        var parts = new List<string>();
        int pos = 0;
        while (pos < s.Length)
        {
            int len = Math.Min(max, s.Length - pos);
            if (pos + len < s.Length)
            {
                // Prefer breaking after a space, never inside a doubled quote.
                int brk = s.LastIndexOf(' ', pos + len - 1, len);
                if (brk > pos) len = brk - pos + 1;
                if (s[pos + len - 1] == '\'' && pos + len < s.Length && s[pos + len] == '\'') len--;
            }
            parts.Add(s.Substring(pos, len));
            pos += len;
        }
        return parts;
    }
}

/// <summary>Minimal, dependency-free FITS reader/writer for what FITS Calibrator needs: list a file's
/// HDUs, read an image's pixels (whole or by rows), write a float32 single-HDU image, and edit a
/// primary header in place.</summary>
public static class FitsFile
{
    public const int Block = 2880;

    public static List<FitsHdu> ReadHdus(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        return ReadHdus(fs);
    }

    public static List<FitsHdu> ReadHdus(FileStream fs)
    {
        var hdus = new List<FitsHdu>();
        long pos = 0;
        var block = new byte[Block];
        int index = 0;
        while (pos + Block <= fs.Length)
        {
            fs.Seek(pos, SeekOrigin.Begin);
            var cards = new List<string>();
            bool end = false;
            long headerStart = pos;
            while (!end)
            {
                int read = fs.Read(block, 0, Block);
                if (read < Block) throw new InvalidDataException("Truncated FITS header.");
                pos += Block;
                for (int i = 0; i < Block; i += 80)
                {
                    var card = Encoding.ASCII.GetString(block, i, 80);
                    if (FitsCard.Keyword(card) == "END" && !FitsCard.HasValue(card)) { end = true; break; }
                    cards.Add(card);
                }
            }
            if (index == 0 && (cards.Count == 0 || FitsCard.Keyword(cards[0]) != "SIMPLE"))
                throw new InvalidDataException("Not a FITS file (no SIMPLE card).");

            int bitpix = (int)(FitsCard.FindValue(cards, "BITPIX")?.AsDouble() ?? 0);
            int naxis = (int)(FitsCard.FindValue(cards, "NAXIS")?.AsDouble() ?? 0);
            var axes = new long[naxis];
            long elements = naxis > 0 ? 1 : 0;
            for (int n = 0; n < naxis; n++)
            {
                axes[n] = (long)(FitsCard.FindValue(cards, $"NAXIS{n + 1}")?.AsDouble() ?? 0);
                elements *= axes[n];
            }
            long pcount = (long)(FitsCard.FindValue(cards, "PCOUNT")?.AsDouble() ?? 0);
            long gcount = (long)(FitsCard.FindValue(cards, "GCOUNT")?.AsDouble() ?? 1);
            long dataBytes = naxis == 0 ? 0 : Math.Abs(bitpix) / 8 * Math.Max(gcount, 1) * (pcount + elements);
            bool compressed = FitsCard.FindValue(cards, "ZIMAGE")?.Raw.Trim() == "T";
            var tiles = compressed ? TileCompression.TryParse(cards, pos) : null;
            if (tiles is not null)
            {
                // The image this compressed table stands for (what astropy calls a CompImageHDU).
                var img = tiles.ImageCards(cards);
                hdus.Add(new FitsHdu
                {
                    Index = index,
                    HeaderOffset = headerStart,
                    DataOffset = pos,
                    DataBytes = dataBytes,
                    Cards = img,
                    Bitpix = tiles.ZBitpix,
                    Naxis = 2,
                    Axes = new long[] { tiles.Width, tiles.Height },
                    Bzero = tiles.IsFloat ? 0.0 : FitsCard.FindValue(img, "BZERO")?.AsDouble() ?? 0.0,
                    Bscale = tiles.IsFloat ? 1.0 : FitsCard.FindValue(img, "BSCALE")?.AsDouble() ?? 1.0,
                    IsCompressed = true,
                    Tiles = tiles,
                });
                pos += (dataBytes + Block - 1) / Block * Block;
                index++;
                continue;
            }

            hdus.Add(new FitsHdu
            {
                Index = index,
                HeaderOffset = headerStart,
                DataOffset = pos,
                DataBytes = dataBytes,
                Cards = cards,
                Bitpix = bitpix,
                Naxis = naxis,
                Axes = axes,
                Bzero = FitsCard.FindValue(cards, "BZERO")?.AsDouble() ?? 0.0,
                Bscale = FitsCard.FindValue(cards, "BSCALE")?.AsDouble() ?? 1.0,
                IsCompressed = compressed,
            });
            pos += (dataBytes + Block - 1) / Block * Block;
            index++;
        }
        if (hdus.Count == 0) throw new InvalidDataException("Not a FITS file.");
        return hdus;
    }

    /// <summary>The image HDU FITS Calibrator works on: the first HDU holding a 2-D image (the
    /// same rule the Python versions used for light frames, and what astropy's CCDData.read falls
    /// back to when the primary HDU is empty).</summary>
    public static FitsHdu FindImageHdu(IReadOnlyList<FitsHdu> hdus, string fileName)
    {
        foreach (var h in hdus)
            if (h.IsImage2D) return h;
        var unsupported = hdus.FirstOrDefault(h => h.IsCompressed && h.Tiles is { IsSupported: false });
        if (unsupported is not null)
            throw new InvalidDataException(unsupported.Tiles!.UnsupportedMessage(fileName));
        throw new InvalidDataException($"{fileName} has no 2-D image data.");
    }

    /// <summary>Reads <paramref name="rows"/> image rows starting at <paramref name="y0"/> into
    /// <paramref name="dest"/> as physical values (BZERO + BSCALE·raw).</summary>
    public static void ReadRows(FileStream fs, FitsHdu hdu, int y0, int rows, Span<double> dest)
    {
        if (hdu.Tiles is not null)
        {
            hdu.Tiles.ReadRows(fs, hdu, y0, rows, dest);
            return;
        }
        int w = hdu.Width;
        int bpp = Math.Abs(hdu.Bitpix) / 8;
        long count = (long)w * rows;
        var buf = new byte[count * bpp];
        fs.Seek(hdu.DataOffset + (long)y0 * w * bpp, SeekOrigin.Begin);
        fs.ReadExactly(buf);
        Decode(buf, hdu, dest[..(int)count]);
    }

    public static double[] ReadImageDouble(string path, out FitsHdu hdu)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        var hdus = ReadHdus(fs);
        hdu = FindImageHdu(hdus, Path.GetFileName(path));
        var data = new double[(long)hdu.Width * hdu.Height];
        const int chunkRows = 256;
        for (int y = 0; y < hdu.Height; y += chunkRows)
        {
            int n = Math.Min(chunkRows, hdu.Height - y);
            ReadRows(fs, hdu, y, n, data.AsSpan(y * hdu.Width, n * hdu.Width));
        }
        return data;
    }

    private static void Decode(ReadOnlySpan<byte> buf, FitsHdu hdu, Span<double> dest)
    {
        double bz = hdu.Bzero, bs = hdu.Bscale;
        bool scaled = bz != 0.0 || bs != 1.0;
        switch (hdu.Bitpix)
        {
            case 8:
                for (int i = 0; i < dest.Length; i++) dest[i] = scaled ? bz + bs * buf[i] : buf[i];
                break;
            case 16:
                for (int i = 0; i < dest.Length; i++)
                {
                    short v = BinaryPrimitives.ReadInt16BigEndian(buf.Slice(i * 2, 2));
                    dest[i] = scaled ? bz + bs * v : v;
                }
                break;
            case 32:
                for (int i = 0; i < dest.Length; i++)
                {
                    int v = BinaryPrimitives.ReadInt32BigEndian(buf.Slice(i * 4, 4));
                    dest[i] = scaled ? bz + bs * v : v;
                }
                break;
            case -32:
                for (int i = 0; i < dest.Length; i++)
                {
                    float v = BinaryPrimitives.ReadSingleBigEndian(buf.Slice(i * 4, 4));
                    // astropy scales a float32 image in float32 when BZERO/BSCALE are present.
                    dest[i] = scaled ? (float)(bz + bs * v) : v;
                }
                break;
            case -64:
                for (int i = 0; i < dest.Length; i++)
                {
                    double v = BinaryPrimitives.ReadDoubleBigEndian(buf.Slice(i * 8, 8));
                    dest[i] = scaled ? bz + bs * v : v;
                }
                break;
            default:
                throw new InvalidDataException($"Unsupported BITPIX {hdu.Bitpix}.");
        }
    }

    // Structural keywords astropy regenerates when a header is written as a new primary HDU.
    private static readonly HashSet<string> Structural = new(StringComparer.Ordinal)
    {
        "SIMPLE", "XTENSION", "BITPIX", "NAXIS", "EXTEND", "PCOUNT", "GCOUNT",
        "BZERO", "BSCALE", "BLANK", "CHECKSUM", "DATASUM", "END",
    };

    private static bool IsStructural(string card)
    {
        var kw = FitsCard.Keyword(card);
        if (Structural.Contains(kw)) return true;
        return kw.StartsWith("NAXIS", StringComparison.Ordinal) && kw.Length > 5 && kw[5..].All(char.IsDigit);
    }

    /// <summary>Header cards for a new float32 primary HDU built from <paramref name="source"/>,
    /// laid out like astropy's <c>PrimaryHDU(data=float32, header=source)</c>: regenerated
    /// SIMPLE/BITPIX/NAXIS cards first (EXTEND kept when the source had it), then every other
    /// source card in its original order, then <paramref name="extra"/>.</summary>
    public static List<string> BuildFloatHeader(IReadOnlyList<string> source, int width, int height, IEnumerable<string>? extra)
    {
        var cards = new List<string>
        {
            FitsCard.Logical("SIMPLE", true, "conforms to FITS standard"),
            FitsCard.Integer("BITPIX", -32, "array data type"),
            FitsCard.Integer("NAXIS", 2, "number of array dimensions"),
            FitsCard.Integer("NAXIS1", width),
            FitsCard.Integer("NAXIS2", height),
        };
        // (astropy drops EXTEND when the file holds a single primary HDU, so it is not carried over.)
        foreach (var c in source)
            if (!IsStructural(c)) cards.Add(FitsCard.Pad(c));
        if (extra is not null) cards.AddRange(extra.Select(FitsCard.Pad));
        return cards;
    }

    private static byte[] HeaderBytes(IReadOnlyList<string> cards)
    {
        int n = cards.Count + 1;
        int blocks = (n * 80 + Block - 1) / Block;
        var bytes = new byte[blocks * Block];
        bytes.AsSpan().Fill((byte)' ');
        for (int i = 0; i < cards.Count; i++)
            Encoding.ASCII.GetBytes(FitsCard.Pad(cards[i]), bytes.AsSpan(i * 80, 80));
        Encoding.ASCII.GetBytes(FitsCard.Pad("END"), bytes.AsSpan(cards.Count * 80, 80));
        return bytes;
    }

    /// <summary>Writes a single-HDU float32 image (big-endian), via a temporary file that replaces
    /// the target only once the write has fully succeeded.</summary>
    public static void WriteFloat32(string path, IReadOnlyList<string> headerCards, ReadOnlySpan<float> data)
    {
        var tmp = path + ".part";
        using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20))
        {
            fs.Write(HeaderBytes(headerCards));
            const int chunk = 65536;
            var buf = new byte[chunk * 4];
            for (int i = 0; i < data.Length; i += chunk)
            {
                int n = Math.Min(chunk, data.Length - i);
                for (int k = 0; k < n; k++)
                    BinaryPrimitives.WriteSingleBigEndian(buf.AsSpan(k * 4, 4), data[i + k]);
                fs.Write(buf, 0, n * 4);
            }
            long dataBytes = (long)data.Length * 4;
            int pad = (int)((Block - dataBytes % Block) % Block);
            if (pad > 0) fs.Write(new byte[pad]);
        }
        File.Move(tmp, path, overwrite: true);
    }

    /// <summary>Edits the primary header in place. When the edited header still fits the same
    /// number of 2880-byte blocks only the header bytes are rewritten; otherwise the whole file is
    /// rewritten through a temporary file.</summary>
    public static void UpdatePrimaryHeader(string path, Action<List<string>> edit)
    {
        List<string> cards;
        long oldHeaderBytes;
        using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        {
            var hdus = ReadHdus(fs);
            if (hdus.Any(h => h.IsCompressed))
                throw new InvalidDataException($"{Path.GetFileName(path)} is a compressed (.fz) file; its header can't be edited in place.");
            cards = new List<string>(hdus[0].Cards);
            oldHeaderBytes = hdus[0].DataOffset;
        }
        edit(cards);
        var bytes = HeaderBytes(cards);
        if (bytes.Length == oldHeaderBytes)
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.None);
            fs.Write(bytes);
            return;
        }
        var tmp = path + ".part";
        using (var src = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
        using (var dst = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20))
        {
            dst.Write(bytes);
            src.Seek(oldHeaderBytes, SeekOrigin.Begin);
            src.CopyTo(dst);
        }
        File.Move(tmp, path, overwrite: true);
    }

    /// <summary>Sets a keyword's value in a card list, keeping its comment (and position) when it
    /// already exists, appending it otherwise — like astropy's <c>header[key] = value</c>.</summary>
    public static void SetReal(List<string> cards, string keyword, double value)
    {
        for (int i = 0; i < cards.Count; i++)
        {
            var c = cards[i];
            if (FitsCard.Keyword(c) != keyword || !FitsCard.HasValue(c)) continue;
            string? comment = null;
            var field = c[10..];
            // keep the existing comment, which follows the first '/' outside quotes
            bool inQ = false;
            for (int k = 0; k < field.Length; k++)
            {
                if (field[k] == '\'') inQ = !inQ;
                else if (field[k] == '/' && !inQ) { comment = field[(k + 1)..].Trim(); break; }
            }
            cards[i] = FitsCard.Real(keyword, value, comment);
            return;
        }
        cards.Add(FitsCard.Real(keyword, value));
    }
}
