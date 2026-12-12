using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FitsCalibrator.Core.Fits;

namespace FitsCalibrator.Core.Calibration;

public enum MasterKind { Bias, Dark, Flat }

/// <summary>A master calibration frame held in memory.
/// <para><see cref="IsFloat32"/> records whether the frame's values are float32 (a master read from
/// a BITPIX −32 file). The arithmetic follows numpy's type rules exactly as the Python versions did
/// through ccdproc: a float32 light combined with a float32 master is computed in float32, and
/// anything else (an integer master, or a master median-combined in this session, which is float64)
/// is computed in float64.</para></summary>
public sealed class MasterFrame
{
    public required string Source { get; init; }
    public required int Width { get; init; }
    public required int Height { get; init; }
    public required double[] Data { get; init; }
    public bool IsFloat32 { get; init; }
    /// <summary>Pixels where every input value was sigma-clipped (combine output only).</summary>
    public bool[]? Mask { get; init; }
    public List<string> Cards { get; init; } = new();
    /// <summary>True when the frame came from memory-native data (a fresh combine) rather than a
    /// big-endian FITS file — this changes how numpy sums it (see <see cref="NumpyMath.Mean"/>).</summary>
    public bool NativeOrder { get; init; }

    private double? _flatMean;
    private double[]? _flatNormed;
    private readonly object _gate = new();

    public static MasterFrame Load(string path)
    {
        var data = FitsFile.ReadImageDouble(path, out var hdu);
        return new MasterFrame
        {
            Source = path,
            Width = hdu.Width,
            Height = hdu.Height,
            Data = data,
            IsFloat32 = hdu.PixelType == PixelType.Float32,
            Cards = hdu.Cards,
            // astropy hands back scaled integer data as native arrays, unscaled data big-endian.
            NativeOrder = hdu.Bzero != 0.0 || hdu.Bscale != 1.0,
        };
    }

    /// <summary>ccdproc.flat_correct's normalised flat: flat / flat.data.mean() (the mean ignores the
    /// mask); masked pixels are set to 1.0.</summary>
    public double[] FlatNormed(out double mean)
    {
        lock (_gate)
        {
            if (_flatNormed is null)
            {
                double m = NumpyMath.Mean(Data, IsFloat32, NativeOrder);
                var n = new double[Data.Length];
                bool f32 = IsFloat32;
                Parallel.For(0, Height, y =>
                {
                    int o = y * Width;
                    for (int x = 0; x < Width; x++)
                    {
                        int i = o + x;
                        n[i] = Mask is not null && Mask[i] ? 1.0
                             : f32 ? (float)(Data[i] / m) : Data[i] / m;
                    }
                });
                _flatMean = m;
                _flatNormed = n;
            }
            mean = _flatMean!.Value;
            return _flatNormed;
        }
    }
}

/// <summary>numpy-compatible reductions, so means match the Python versions bit for bit.</summary>
public static class NumpyMath
{
    private const int PwBlock = 128;
    private const int BufferSize = 8192;

    /// <summary><c>ndarray.mean()</c> over the whole array. numpy sums with pairwise summation in the
    /// array's own precision; a non-native (big-endian, straight from a FITS file) array goes
    /// through numpy's 8192-element buffers, each buffer pairwise-summed into the running total.</summary>
    public static double Mean(double[] data, bool float32, bool nativeOrder)
    {
        if (data.Length == 0) return double.NaN;
        if (float32)
        {
            float acc = 0f;
            if (nativeOrder) acc += PairwiseF(data, 0, data.Length);
            else
                for (int i = 0; i < data.Length; i += BufferSize)
                    acc += PairwiseF(data, i, Math.Min(BufferSize, data.Length - i));
            return (float)(acc / (double)data.Length);
        }
        else
        {
            double acc = 0.0;
            if (nativeOrder) acc += PairwiseD(data, 0, data.Length);
            else
                for (int i = 0; i < data.Length; i += BufferSize)
                    acc += PairwiseD(data, i, Math.Min(BufferSize, data.Length - i));
            return acc / data.Length;
        }
    }

    private static float PairwiseF(double[] a, int start, int n)
    {
        if (n < 8)
        {
            float res = 0f;
            for (int i = 0; i < n; i++) res += (float)a[start + i];
            return res;
        }
        if (n <= PwBlock)
        {
            Span<float> r = stackalloc float[8];
            for (int j = 0; j < 8; j++) r[j] = (float)a[start + j];
            int i;
            for (i = 8; i < n - (n % 8); i += 8)
                for (int j = 0; j < 8; j++) r[j] += (float)a[start + i + j];
            float res = ((r[0] + r[1]) + (r[2] + r[3])) + ((r[4] + r[5]) + (r[6] + r[7]));
            for (; i < n; i++) res += (float)a[start + i];
            return res;
        }
        int n2 = n / 2;
        n2 -= n2 % 8;
        return PairwiseF(a, start, n2) + PairwiseF(a, start + n2, n - n2);
    }

    private static double PairwiseD(double[] a, int start, int n)
    {
        if (n < 8)
        {
            double res = 0.0;
            for (int i = 0; i < n; i++) res += a[start + i];
            return res;
        }
        if (n <= PwBlock)
        {
            Span<double> r = stackalloc double[8];
            for (int j = 0; j < 8; j++) r[j] = a[start + j];
            int i;
            for (i = 8; i < n - (n % 8); i += 8)
                for (int j = 0; j < 8; j++) r[j] += a[start + i + j];
            double res = ((r[0] + r[1]) + (r[2] + r[3])) + ((r[4] + r[5]) + (r[6] + r[7]));
            for (; i < n; i++) res += a[start + i];
            return res;
        }
        int n2 = n / 2;
        n2 -= n2 % 8;
        return PairwiseD(a, start, n2) + PairwiseD(a, start + n2, n - n2);
    }
}

/// <summary>A dark scaled to another exposure: B + (D − B)·k with k = (t − t_B) / (t_D − t_B).</summary>
public sealed class ScaledDark
{
    public required MasterFrame Bias { get; init; }
    public required MasterFrame Dark { get; init; }
    public required double DarkExposure { get; init; }
    public required double BiasExposure { get; init; }
    public required double TargetExposure { get; init; }

    public double Scale => (TargetExposure - BiasExposure) / (DarkExposure - BiasExposure);

    public double[] Build()
    {
        double k = Scale;
        var b = Bias.Data; var d = Dark.Data;
        var r = new double[d.Length];
        Parallel.For(0, Dark.Height, y =>
        {
            int o = y * Dark.Width;
            for (int x = 0; x < Dark.Width; x++) { int i = o + x; r[i] = b[i] + (d[i] - b[i]) * k; }
        });
        return r;
    }
}

public sealed class CalibrationException : Exception
{
    public CalibrationException(string message) : base(message) { }
}

/// <summary>The calibration maths, ported from the ccdproc calls the Python versions made.</summary>
public static class CalibrationEngine
{
    public const int StripRows = 64;

    /// <summary>Sigma-clipped median combine — ccdproc.combine(method="median", sigma_clip=True,
    /// low = high = σ, sigma_clip_func=np.ma.median, sigma_clip_dev_func=np.ma.std): one clipping pass
    /// about the median using the population standard deviation (about the mean), rejecting values
    /// strictly outside median ± σ·std, then the median of what remains. A pixel whose every value is
    /// rejected becomes NaN and is masked. The result is float64 and carries the first frame's
    /// header.</summary>
    public static MasterFrame Combine(IReadOnlyList<string> files, double sigma,
                                      Action<string>? warn, IProgress<double>? progress,
                                      CancellationToken ct,
                                      Func<FrameInfo, double[]?>? subtractFor = null,
                                      bool useMean = false)
    {
        var opened = new List<(string Path, FileStream Fs, FitsHdu Hdu)>();
        try
        {
            foreach (var f in files)
            {
                ct.ThrowIfCancellationRequested();
                FileStream? fs = null;
                try
                {
                    fs = new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1 << 16);
                    var hdus = FitsFile.ReadHdus(fs);
                    var hdu = FitsFile.FindImageHdu(hdus, Path.GetFileName(f));
                    opened.Add((f, fs, hdu));
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    fs?.Dispose();
                    warn?.Invoke($"  Skipping {Path.GetFileName(f)}: {ex.Message}");
                }
            }
            if (opened.Count == 0) throw new CalibrationException("Could not load any frames.");

            int w = opened[0].Hdu.Width, h = opened[0].Hdu.Height;
            foreach (var o in opened)
                if (o.Hdu.Width != w || o.Hdu.Height != h)
                    throw new CalibrationException(
                        $"Frames are not all the same size: {Path.GetFileName(opened[0].Path)} is {w}×{h} but " +
                        $"{Path.GetFileName(o.Path)} is {o.Hdu.Width}×{o.Hdu.Height}.");

            int n = opened.Count;
            // Optional per-frame calibration before combining (a dark-flat, or bias + scaled dark,
            // subtracted from each raw flat).
            var subs = new double[]?[n];
            if (subtractFor is not null)
                for (int k = 0; k < n; k++)
                    subs[k] = subtractFor(FrameInfo.FromCards(opened[k].Path, opened[k].Hdu.Cards, w, h));
            var result = new double[(long)w * h];
            var mask = new bool[result.Length];
            bool anyMasked = false;
            var strip = new double[n][];
            for (int k = 0; k < n; k++) strip[k] = new double[StripRows * w];

            for (int y0 = 0; y0 < h; y0 += StripRows)
            {
                ct.ThrowIfCancellationRequested();
                int rows = Math.Min(StripRows, h - y0);
                Parallel.For(0, n, new ParallelOptions { CancellationToken = ct, MaxDegreeOfParallelism = Math.Min(4, Environment.ProcessorCount) },
                    k =>
                    {
                        var dst = strip[k].AsSpan(0, rows * w);
                        FitsFile.ReadRows(opened[k].Fs, opened[k].Hdu, y0, rows, dst);
                        if (subs[k] is double[] s)
                        {
                            long b0 = (long)y0 * w;
                            for (int i = 0; i < dst.Length; i++) dst[i] -= s[b0 + i];
                        }
                    });

                int count = rows * w;
                long baseIdx = (long)y0 * w;
                bool stripMasked = false;
                Parallel.For(0, rows, new ParallelOptions { CancellationToken = ct }, () => new double[n * 2], (r, _, buf) =>
                {
                    var vals = buf.AsSpan(0, n);
                    var keep = buf.AsSpan(n, n);
                    int o = r * w;
                    for (int x = 0; x < w; x++)
                    {
                        int i = o + x;
                        for (int k = 0; k < n; k++) vals[k] = strip[k][i];
                        double v = ClippedMedian(vals, keep, sigma, useMean);
                        result[baseIdx + i] = v;
                        if (double.IsNaN(v)) { mask[baseIdx + i] = true; stripMasked = true; }
                    }
                    return buf;
                }, _ => { });
                if (stripMasked) anyMasked = true;
                progress?.Report((double)(y0 + rows) / h);
            }

            return new MasterFrame
            {
                Source = Path.GetDirectoryName(opened[0].Path) ?? "",
                Width = w,
                Height = h,
                Data = result,
                IsFloat32 = false,
                Mask = anyMasked ? mask : null,
                Cards = new List<string>(opened[0].Hdu.Cards),
                NativeOrder = true,
            };
        }
        finally
        {
            foreach (var o in opened) o.Fs.Dispose();
        }
    }

    /// <summary>One pixel of the sigma-clipped median (or, with <paramref name="useMean"/>, the mean of
    /// the values that survive the same clipping). <paramref name="vals"/> is overwritten. The mean keeps
    /// the detail between quantisation steps that a median throws away (e.g. a 12-bit camera written
    /// in 16-ADU steps, where the median of bias frames snaps to one step).</summary>
    internal static double ClippedMedian(Span<double> vals, Span<double> keep, double sigma, bool useMean = false)
    {
        int n = vals.Length;
        // numpy ma.std: mean = sum / n, var = sum((x − mean)²) / n — sums run frame by frame.
        double sum = 0;
        for (int k = 0; k < n; k++) sum += vals[k];
        double mean = sum * 1.0 / n;
        double ss = 0;
        for (int k = 0; k < n; k++) { double d = vals[k] - mean; ss += d * d; }
        double std = Math.Sqrt(ss / n);

        double center = Median(vals);           // sorts vals
        double lo = center - std * sigma;
        double hi = center + std * sigma;
        int m = 0;
        for (int k = 0; k < n; k++)
        {
            double v = vals[k];
            if (!(v < lo) && !(v > hi)) keep[m++] = v;   // already sorted
        }
        if (m == 0) return double.NaN;
        if (useMean)
        {
            double s = 0;
            for (int k = 0; k < m; k++) s += keep[k];
            return s / m;
        }
        return (m & 1) == 1 ? keep[m / 2] : (keep[m / 2 - 1] + keep[m / 2]) / 2.0;
    }

    private static double Median(Span<double> vals)
    {
        vals.Sort();
        int n = vals.Length;
        return (n & 1) == 1 ? vals[n / 2] : (vals[n / 2 - 1] + vals[n / 2]) / 2.0;
    }

    /// <summary>Calibrates one light frame the way the Python versions did:
    /// light (as float32) − bias, − dark (×1, exposures both 1 s), ÷ (flat / mean(flat)), in that
    /// order, with ccdproc's history keywords appended to the header. Returns float32 pixels and the
    /// header cards for the output file.</summary>
    public static (float[] Pixels, List<string> Cards, int Width, int Height) CalibrateLight(
        string lightPath, MasterFrame? bias, MasterFrame? dark, MasterFrame? flat,
        ScaledDark? scaled = null, string? darkFileNote = null, string? flatFileNote = null)
    {
        double[] cur;
        FitsHdu hdu;
        try
        {
            cur = FitsFile.ReadImageDouble(lightPath, out hdu);
        }
        catch (Exception ex)
        {
            throw new CalibrationException($"Cannot read {Path.GetFileName(lightPath)}: {ex.Message}");
        }
        int w = hdu.Width, h = hdu.Height;
        // light = CCDData(orig_data.astype(np.float32))
        for (int i = 0; i < cur.Length; i++) cur[i] = (float)cur[i];
        bool f32 = true;
        var extra = new List<string>();

        void Check(MasterFrame m, string kind)
        {
            if (m.Width != w || m.Height != h)
                throw new CalibrationException(
                    $"Calibration failed for {Path.GetFileName(lightPath)}: the master {kind} is {m.Width}×{m.Height} " +
                    $"but this frame is {w}×{h}.");
        }

        if (bias is not null)
        {
            Check(bias, "bias");
            Subtract(cur, bias.Data, w, h, f32 && bias.IsFloat32);
            f32 = f32 && bias.IsFloat32;
            extra.Add(FitsCard.HierarchString("SUBTRACT_BIAS", "subbias", "Shortened name for ccdproc command"));
            extra.AddRange(FitsCard.String("SUBBIAS", "ccd=<CCDData>, master=<CCDData>"));
        }
        if (scaled is not null)
        {
            // Scaled-dark technique (AAVSO guide pp. 57–59): light − [B + (D − B)·k]. The bias is part
            // of the scaled dark, so it is not subtracted separately. Computed in 64-bit floating point.
            Check(scaled.Bias, "bias");
            Check(scaled.Dark, "dark");
            var sd = scaled.Build();
            Parallel.For(0, h, y =>
            {
                int o = y * w;
                for (int x = 0; x < w; x++) { int i = o + x; cur[i] -= sd[i]; }
            });
            f32 = false;
            extra.AddRange(FitsCard.String("DARKFILE", Path.GetFileName(scaled.Dark.Source), "Master dark (scaled)"));
            extra.Add(FitsCard.Real("DARKEXP", scaled.DarkExposure, "[s] Master dark exposure"));
            extra.Add(FitsCard.Real("DARKSCAL", scaled.Scale, "Dark scale (t - t_bias) / (t_dark - t_bias)"));
            extra.AddRange(FitsCard.String("BIASFILE", Path.GetFileName(scaled.Bias.Source), "Master bias (scaled-dark reference)"));
        }
        else if (dark is not null)
        {
            Check(dark, "dark");
            Subtract(cur, dark.Data, w, h, f32 && dark.IsFloat32);
            f32 = f32 && dark.IsFloat32;
            extra.Add(FitsCard.HierarchString("SUBTRACT_DARK", "subdark", "Shortened name for ccdproc command"));
            extra.AddRange(FitsCard.String("SUBDARK",
                "ccd=<CCDData>, master=<CCDData>, dark_exposure=1.0 s, data_exposure=1.0 s, scale=True"));
            if (darkFileNote is not null)
                extra.AddRange(FitsCard.String("DARKFILE", darkFileNote, "Master dark picked from the dark library"));
        }
        if (flat is not null)
        {
            Check(flat, "flat");
            var normed = flat.FlatNormed(out _);
            bool both = f32 && flat.IsFloat32;
            Parallel.For(0, h, y =>
            {
                int o = y * w;
                for (int x = 0; x < w; x++)
                {
                    int i = o + x;
                    double v = cur[i] / normed[i];
                    cur[i] = both ? (float)v : v;
                }
            });
            f32 = both;
            extra.Add(FitsCard.HierarchString("FLAT_CORRECT", "flatcor", "Shortened name for ccdproc command"));
            extra.AddRange(FitsCard.String("FLATCOR", "ccd=<CCDData>, flat=<CCDData>"));
            if (flatFileNote is not null)
                extra.AddRange(FitsCard.String("FLATFILE", flatFileNote, "Master flat picked from the flat library"));
        }

        var px = new float[cur.Length];
        for (int i = 0; i < px.Length; i++) px[i] = (float)cur[i];
        var cards = FitsFile.BuildFloatHeader(hdu.Cards, w, h, extra);
        return (px, cards, w, h);
    }

    private static void Subtract(double[] cur, double[] m, int w, int h, bool float32)
    {
        Parallel.For(0, h, y =>
        {
            int o = y * w;
            for (int x = 0; x < w; x++)
            {
                int i = o + x;
                double v = cur[i] - m[i];
                cur[i] = float32 ? (float)v : v;
            }
        });
    }

    /// <summary>Python master-file naming:
    /// master_{type}_{DATE-OBS[:10]}_{FILTER}_{CCD-TEMP}_{EXPOSURE:.2f}_{GAIN}_{XBINxYBIN}.fits, built
    /// from the first frame's header, empty parts left out.</summary>
    public static string MasterFileName(string frameType, IReadOnlyList<string> cards)
    {
        string Str(string key) => FitsCard.FindValue(cards, key)?.ToPythonStr().Trim() ?? "";
        var dateRaw = FitsCard.FindValue(cards, "DATE-OBS")?.ToPythonStr() ?? "";
        string date = dateRaw.Length > 10 ? dateRaw[..10] : dateRaw;
        string filter = Str("FILTER");
        string temp = Str("CCD-TEMP");
        string exp = "";
        var expV = FitsCard.FindValue(cards, "EXPOSURE");
        if (expV is not null)
        {
            double? d = expV.IsString
                ? (double.TryParse(expV.Raw.Trim(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var p) ? p : null)
                : expV.AsDouble();
            if (d is not null) exp = d.Value.ToString("F2", System.Globalization.CultureInfo.InvariantCulture);
        }
        string gain = Str("GAIN");
        string xb = Str("XBINNING"), yb = Str("YBINNING");
        string bin = xb.Length > 0 && yb.Length > 0 ? $"{xb}x{yb}" : (xb.Length > 0 ? xb : yb);
        var parts = new[] { date, filter, temp, exp, gain, bin }.Where(p => p.Length > 0).ToList();
        string suffix = parts.Count > 0 ? "_" + string.Join("_", parts) : "";
        return $"master_{frameType}{suffix}.fits";
    }

    /// <summary>Saves a combined master as a float32 single-HDU file carrying the first frame's header
    /// (plus <paramref name="extra"/> cards, e.g. DFLATSUB on a dark-calibrated master flat).</summary>
    public static void SaveMaster(MasterFrame master, string path, IEnumerable<string>? extra = null)
    {
        var px = new float[master.Data.Length];
        for (int i = 0; i < px.Length; i++) px[i] = (float)master.Data[i];
        var cards = FitsFile.BuildFloatHeader(master.Cards, master.Width, master.Height, extra);
        FitsFile.WriteFloat32(path, cards, px);
    }
}
