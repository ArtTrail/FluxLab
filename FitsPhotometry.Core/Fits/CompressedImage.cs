using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;

namespace FitsPhotometry.Core.Fits;

/// <summary>
/// Decoder for tile-compressed FITS images (the ".fz" convention: image stored in a BINTABLE with
/// ZIMAGE=T). #33 (3.0.0) brought it in line with VariLab 2.0.0's FitsCompressionService, the
/// reference decoder for all ArtTrail apps:
///  * RICE_1, GZIP_1 and GZIP_2 (byte-shuffled GZIP; best lossless type for ASI183 raws).
///  * Integer frames (BITPIX 8/16/32, BZERO/BSCALE) and float frames, quantized
///    (ZQUANTIZ NO_DITHER / SUBTRACTIVE_DITHER_1 / SUBTRACTIVE_DITHER_2 incl. its exact-zero marker)
///    or lossless GZIP floats. CFITSIO's rule: a float tile is quantized when ZSCALE/ZZERO exist
///    (column OR keyword), whatever ZQUANTIZ says.
///  * ZBLANK (column, keyword, or BLANK for floats) -> NaN; any tile size; the
///    GZIP_COMPRESSED_DATA fallback column CFITSIO uses for tiles it couldn't compress normally.
///  * HCOMPRESS_1 and PLIO_1 are deliberately NOT supported (decided 2026-12-19 for all ArtTrail
///    apps); they throw <see cref="NotSupportedException"/> with a plain message instead of
///    opening as an empty frame.
/// Fixes carried over from VariLab/TransitLab: quantized float tiles are 32-bit integers whatever
/// the float BITPIX (VariLab #125 -- GZIP floats decoded as all zeros); GZIP_2 unshuffle (#126);
/// RICE 16-bit sign extension and DITHER_2 subtraction in double precision (TransitLab #84).
///
/// Rice decode ported from CFITSIO ricecomp.c. Dither table and seed convention match astropy
/// (iseed = (tileIndex + ZDITHER0 - 1) mod 10000, ZDITHER0 default 0). Verified pixel-exact against
/// astropy on real ASI2600 (RICE_1 integer) and KELT-8b (RICE_1 SUBTRACTIVE_DITHER) frames, plus
/// every supported type in <c>CompressedImageTests</c>.
/// </summary>
public static class CompressedImage
{
    private const int N_RANDOM = 10000;
    private const int ZeroValue = -2147483646;   // SUBTRACTIVE_DITHER_2 marker for a true 0.0 pixel

    /// <summary>The types FluxLab reads.</summary>
    public static bool IsSupportedType(string cmpType) =>
        cmpType is "RICE_1" or "RICE_ONE" or "GZIP_1" or "GZIP_2";

    /// <summary>Plain message for a compression type FluxLab doesn't read.</summary>
    public static string UnsupportedMessage(string cmpType)
    {
        string name = cmpType switch
        {
            "HCOMPRESS_1" => "HCOMPRESS",
            "PLIO_1" => "PLIO",
            "" => "(unnamed)",
            _ => cmpType,
        };
        return $"{name} compression is not supported. FluxLab reads tile-compressed FITS in RICE_1, GZIP_1 and GZIP_2 "
             + "(N.I.N.A.'s RICE, GZIP1 and GZIP2). Re-save the frame with one of those, or uncompressed.";
    }

    /// <summary>User-facing label for a compression type. RICE_1 is labelled as NASA's preferred
    /// type, per #33.</summary>
    public static string Describe(string cmpType) => cmpType switch
    {
        "RICE_1" or "RICE_ONE" => "RICE_1 (NASA-preferred: HEASARC's recommended standard, fpack default)",
        "GZIP_1" => "GZIP_1",
        "GZIP_2" => "GZIP_2 (byte-shuffled GZIP)",
        _ => cmpType,
    };

    // The shared subtractive-dither random table (CFITSIO fits_init_randoms / astropy unquantize.c):
    // Park-Miller MINSTD, seed=1, value[i] = seed/m after each step. Built once, lazily.
    private static float[]? _randVal;
    private static float[] RandVal
    {
        get
        {
            if (_randVal is not null) return _randVal;
            const double a = 16807.0, m = 2147483647.0;
            var r = new float[N_RANDOM];
            double seed = 1;
            for (int i = 0; i < N_RANDOM; i++)
            {
                double temp = a * seed;
                seed = temp - m * (int)(temp / m);
                r[i] = (float)(seed / m);
            }
            return _randVal = r;
        }
    }

    // nonzero_count[b] = number of bits to represent b (position of its highest set bit); [0]=0.
    private static readonly int[] NonzeroCount = BuildNonzeroCount();
    private static int[] BuildNonzeroCount()
    {
        var t = new int[256];
        for (int b = 1; b < 256; b++) { int k = 0, v = b; while (v > 0) { k++; v >>= 1; } t[b] = k; }
        return t;
    }

    private readonly record struct Column(string Name, char Kind, int Offset);

    /// <summary>Reads and decodes a compressed-image BINTABLE whose header has already been parsed.
    /// The stream must be positioned at the first byte of the table's data. <paramref name="cards"/>
    /// maps trimmed keyword -> raw 80-char card. Returns null for a malformed table; throws
    /// <see cref="NotSupportedException"/> for HCOMPRESS / PLIO / other unsupported types.</summary>
    public static FitsImage.Loaded? TryDecode(Stream fs, IReadOnlyDictionary<string, string> cards, long dataBytes)
    {
        string cmp = CardStr(cards, "ZCMPTYPE").ToUpperInvariant();
        if (cmp.Length == 0) cmp = "RICE_1";
        if (cmp == "RICE_ONE") cmp = "RICE_1";
        if (!IsSupportedType(cmp)) throw new NotSupportedException(UnsupportedMessage(cmp));

        string quant = CardStr(cards, "ZQUANTIZ").ToUpperInvariant();
        bool dither  = quant.StartsWith("SUBTRACTIVE_DITHER");
        bool dither2 = quant == "SUBTRACTIVE_DITHER_2";
        long zdither0 = cards.ContainsKey("ZDITHER0") ? CardLong(cards, "ZDITHER0") : 0;   // astropy default

        int zbitpix = CardInt(cards, "ZBITPIX");
        int znaxis  = CardInt(cards, "ZNAXIS");
        int znx = CardInt(cards, "ZNAXIS1");
        int zny = CardInt(cards, "ZNAXIS2");
        // Accept a 3-D cube with one plane (some writers emit NAXIS3 = 1).
        if (znaxis < 2 || (znaxis > 2 && CardInt(cards, "ZNAXIS3") > 1)) return null;
        int ztx = cards.ContainsKey("ZTILE1") ? CardInt(cards, "ZTILE1") : znx;
        int zty = cards.ContainsKey("ZTILE2") ? CardInt(cards, "ZTILE2") : 1;
        if (znx <= 0 || zny <= 0 || ztx <= 0 || zty <= 0) return null;
        if (zbitpix is not (8 or 16 or 32 or -32 or -64)) return null;

        bool isFloat = zbitpix < 0;
        int blocksize = 32;
        int riceBytePix = Math.Min(4, Math.Abs(zbitpix) / 8);
        for (int n = 1; cards.ContainsKey($"ZNAME{n}"); n++)
        {
            string nm = CardStr(cards, $"ZNAME{n}").ToUpperInvariant();
            if (nm == "BLOCKSIZE") blocksize = CardInt(cards, $"ZVAL{n}");
            else if (nm == "BYTEPIX") riceBytePix = CardInt(cards, $"ZVAL{n}");
        }
        if (blocksize <= 0 || riceBytePix is not (1 or 2 or 4)) return null;

        double? zscaleKey = cards.ContainsKey("ZSCALE") ? CardDouble(cards, "ZSCALE") : null;
        double? zzeroKey  = cards.ContainsKey("ZZERO")  ? CardDouble(cards, "ZZERO")  : null;
        long? zblankKey = cards.ContainsKey("ZBLANK") ? CardLong(cards, "ZBLANK")
                        : isFloat && cards.ContainsKey("BLANK") ? CardLong(cards, "BLANK") : null;
        double bzero  = cards.ContainsKey("BZERO")  ? CardDouble(cards, "BZERO")  : 0.0;
        double bscale = cards.ContainsKey("BSCALE") ? CardDouble(cards, "BSCALE") : 1.0;

        // Table geometry and columns.
        int naxis1 = CardInt(cards, "NAXIS1");   // bytes per row
        int naxis2 = CardInt(cards, "NAXIS2");   // number of rows (= number of tiles)
        long theap = cards.ContainsKey("THEAP") ? CardLong(cards, "THEAP") : (long)naxis1 * naxis2;
        int tfields = CardInt(cards, "TFIELDS");
        var cols = new Dictionary<string, Column>(StringComparer.OrdinalIgnoreCase);
        int off = 0;
        for (int n = 1; n <= tfields; n++)
        {
            (int width, char kind) = TformWidth(CardStr(cards, $"TFORM{n}"));
            cols[CardStr(cards, $"TTYPE{n}")] = new Column(CardStr(cards, $"TTYPE{n}"), kind, off);
            off += width;
        }
        Column? comp = cols.TryGetValue("COMPRESSED_DATA", out var c1) && c1.Kind is 'P' or 'Q' ? c1 : null;
        Column? gzipComp = cols.TryGetValue("GZIP_COMPRESSED_DATA", out var c2) && c2.Kind is 'P' or 'Q' ? c2 : null;
        Column? zscaleCol = cols.TryGetValue("ZSCALE", out var c3) ? c3 : null;
        Column? zzeroCol  = cols.TryGetValue("ZZERO", out var c4) ? c4 : null;
        Column? zblankCol = cols.TryGetValue("ZBLANK", out var c5) ? c5 : null;
        if (comp is null && gzipComp is null) return null;

        bool quantized = isFloat && (zscaleCol is not null || zscaleKey is not null);
        if (isFloat && !quantized && cmp == "RICE_1") return null;   // Rice only codes integers

        var seg = new byte[dataBytes];
        if (!ReadFully(fs, seg)) return null;

        int tilesX = (znx + ztx - 1) / ztx;
        int tilesY = (zny + zty - 1) / zty;
        if ((long)tilesX * tilesY > naxis2) return null;   // more tiles than table rows: malformed

        var pixels = new float[(long)znx * zny];
        for (int ty = 0; ty < tilesY; ty++)
        {
            int y0 = ty * zty, th = Math.Min(zty, zny - y0);
            for (int tx = 0; tx < tilesX; tx++)
            {
                int x0 = tx * ztx, tw = Math.Min(ztx, znx - x0), npix = tw * th;
                long tileIdx = (long)ty * tilesX + tx;      // tiles ordered X-fastest
                long rowStart = tileIdx * naxis1;

                double scale = bscale, zero = bzero;
                if (quantized) { scale = zscaleKey ?? 1.0; zero = zzeroKey ?? 0.0; }
                if (zscaleCol is { } zs) scale = ReadF64BE(seg, (int)(rowStart + zs.Offset));
                if (zzeroCol is { } zz) zero = ReadF64BE(seg, (int)(rowStart + zz.Offset));
                long? zblank = zblankCol is { } zb ? ReadI32BE(seg, (int)(rowStart + zb.Offset)) : zblankKey;

                var tile = DecodeTile(seg, rowStart, theap, comp, gzipComp, cmp, npix, zbitpix, isFloat, quantized,
                                      riceBytePix, blocksize, scale, zero, zblank, dither, dither2, tileIdx + zdither0);
                if (tile is null) return null;
                for (int ry = 0; ry < th; ry++)
                    Array.Copy(tile, ry * tw, pixels, (long)(y0 + ry) * znx + x0, tw);
            }
        }
        return new FitsImage.Loaded(pixels, znx, zny);
    }

    private static float[]? DecodeTile(byte[] seg, long rowStart, long theap, Column? comp, Column? gzipComp,
        string cmp, int npix, int zbitpix, bool isFloat, bool quantized, int riceBytePix, int blocksize,
        double scale, double zero, long? zblank, bool dither, bool dither2, long ditherRow)
    {
        byte[]? bytes = null;
        bool fallback = false;
        if (comp is { } cc && HeapSlice(seg, rowStart, cc, theap) is { } b1) bytes = b1;
        else if (gzipComp is { } gc && HeapSlice(seg, rowStart, gc, theap) is { } b2) { bytes = Gunzip(b2); fallback = true; }
        if (bytes is null) return new float[npix];   // degenerate tile: no data in either column

        int[]? ints = null;
        if (fallback)
        {
            // A tile CFITSIO couldn't compress normally: native pixels, big-endian. For a float image
            // that is always raw floats, even when the other tiles are quantized.
            if (isFloat) return BytesToFloats(bytes, zbitpix, npix);
            ints = BytesToInts(bytes, zbitpix, npix);
        }
        else if (cmp == "RICE_1")
        {
            ints = RiceDecompress(bytes, npix, blocksize, riceBytePix);
        }
        else // GZIP_1 / GZIP_2
        {
            var raw = Gunzip(bytes);
            int intBitpix = isFloat ? 32 : zbitpix;                       // VariLab #125
            if (cmp == "GZIP_2")
                raw = Unshuffle(raw, (isFloat && !quantized ? Math.Abs(zbitpix) : Math.Abs(intBitpix)) / 8, npix);
            if (isFloat && !quantized) return BytesToFloats(raw, zbitpix, npix);   // lossless float
            ints = BytesToInts(raw, intBitpix, npix);
        }
        if (ints is null) return null;

        var outv = new float[npix];
        if (!isFloat)
        {
            for (int i = 0; i < npix; i++)
                outv[i] = zblank is long nb && ints[i] == nb ? float.NaN : (float)(zero + scale * ints[i]);
            return outv;
        }

        // Un-quantize (CFITSIO unquantize_i4r4 / astropy): iseed = (row - 1) mod N with
        // row = tileIndex + ZDITHER0; out = (q - rand[nextrand] + 0.5) * scale + zero, in double.
        var rv = RandVal;
        int iseed = (int)(((ditherRow - 1) % N_RANDOM + N_RANDOM) % N_RANDOM);
        int nextrand = (int)(rv[iseed] * 500);
        for (int i = 0; i < npix; i++)
        {
            int q = ints[i];
            if (zblank is long nb && q == nb) outv[i] = float.NaN;
            else if (dither2 && q == ZeroValue) outv[i] = 0f;
            else if (dither) outv[i] = (float)(((double)q - rv[nextrand] + 0.5) * scale + zero);
            else outv[i] = (float)(q * scale + zero);                     // NO_DITHER
            if (!dither) continue;
            nextrand++;
            if (nextrand == N_RANDOM) { iseed++; if (iseed == N_RANDOM) iseed = 0; nextrand = (int)(rv[iseed] * 500); }
        }
        return outv;
    }

    /// <summary>The heap bytes a variable-length descriptor points at, or null if empty / out of range.</summary>
    private static byte[]? HeapSlice(byte[] seg, long rowStart, Column col, long theap)
    {
        long nelem, hoff;
        int o = (int)(rowStart + col.Offset);
        if (col.Kind == 'P') { nelem = ReadI32BE(seg, o); hoff = ReadI32BE(seg, o + 4); }
        else { nelem = ReadI64BE(seg, o); hoff = ReadI64BE(seg, o + 8); }
        if (nelem <= 0) return null;
        long start = theap + hoff;
        if (start < 0 || start + nelem > seg.Length) return null;
        var b = new byte[nelem];
        Array.Copy(seg, start, b, 0, nelem);
        return b;
    }

    // ── RICE_1 (CFITSIO ricecomp.c: fits_rdecomp_byte / _short / fits_rdecomp) ──────────────────
    private static int[] RiceDecompress(byte[] c, int nx, int nblock, int pixelBytes)
    {
        (int fsbits, int fsmax) = pixelBytes switch { 1 => (3, 6), 2 => (4, 14), _ => (5, 25) };
        int bbits = 1 << fsbits;
        uint mask = pixelBytes switch { 1 => 0xFFu, 2 => 0xFFFFu, _ => 0xFFFFFFFFu };
        var result = new int[nx];
        if (nx == 0) return result;

        int p = 0;
        uint lastpix = 0;
        for (int k = 0; k < pixelBytes; k++) lastpix = (lastpix << 8) | c[p++];
        uint b = c[p++];
        int nbits = 8;
        for (int i = 0; i < nx;)
        {
            nbits -= fsbits;
            while (nbits < 0) { b = (b << 8) | c[p++]; nbits += 8; }
            int fs = (int)(b >> nbits) - 1;
            b &= (uint)((1 << nbits) - 1);
            int imax = Math.Min(i + nblock, nx);
            if (fs < 0)
            {
                for (; i < imax; i++) result[i] = Sign(lastpix, pixelBytes);
            }
            else if (fs == fsmax)
            {
                for (; i < imax; i++)
                {
                    int k = bbits - nbits;
                    uint diff = b << k;
                    for (k -= 8; k >= 0; k -= 8) { b = c[p++]; diff |= b << k; }
                    if (nbits > 0) { b = c[p++]; diff |= b >> (-k); b &= (uint)((1 << nbits) - 1); }
                    else b = 0;
                    diff = (diff & 1) == 0 ? diff >> 1 : ~(diff >> 1);
                    lastpix = (diff + lastpix) & mask;
                    result[i] = Sign(lastpix, pixelBytes);
                }
            }
            else
            {
                for (; i < imax; i++)
                {
                    while (b == 0) { nbits += 8; b = c[p++]; }
                    int nzero = nbits - NonzeroCount[(int)b];
                    nbits -= nzero + 1;
                    b ^= (uint)(1 << nbits);
                    nbits -= fs;
                    while (nbits < 0) { b = (b << 8) | c[p++]; nbits += 8; }
                    uint diff = ((uint)nzero << fs) | (b >> nbits);
                    b &= (uint)((1 << nbits) - 1);
                    diff = (diff & 1) == 0 ? diff >> 1 : ~(diff >> 1);
                    lastpix = (diff + lastpix) & mask;
                    result[i] = Sign(lastpix, pixelBytes);
                }
            }
        }
        return result;
    }

    /// <summary>Native type of the tile: 16-bit is signed (sign-extend, TransitLab #84), 8-bit is
    /// unsigned (FITS BITPIX 8), 32-bit is signed.</summary>
    private static int Sign(uint v, int pixelBytes) => pixelBytes switch
    {
        2 => unchecked((short)v),
        1 => (int)v,
        _ => unchecked((int)v),
    };

    // ── GZIP helpers ─────────────────────────────────────────────────────────────────────────────
    private static byte[] Gunzip(byte[] compressed)
    {
        using var src = new MemoryStream(compressed);
        using var gz = new GZipStream(src, CompressionMode.Decompress);
        using var dst = new MemoryStream();
        gz.CopyTo(dst);
        return dst.ToArray();
    }

    /// <summary>GZIP_2 stores all most-significant bytes first, then the next, ... (CFITSIO
    /// fits_unshuffle). Undo that before reading values (VariLab #126).</summary>
    private static byte[] Unshuffle(byte[] raw, int elemBytes, int count)
    {
        if (elemBytes <= 1) return raw;
        var outBytes = new byte[raw.Length];
        int n = Math.Min(count, raw.Length / elemBytes);
        for (int b = 0; b < elemBytes; b++)
            for (int i = 0; i < n; i++)
                outBytes[i * elemBytes + b] = raw[b * n + i];
        return outBytes;
    }

    private static int[]? BytesToInts(byte[] raw, int bitpix, int count)
    {
        int bpp = Math.Abs(bitpix) / 8;
        if (raw.Length < (long)count * bpp) return null;
        var r = new int[count];
        for (int i = 0; i < count; i++)
        {
            int o = i * bpp;
            r[i] = bitpix switch
            {
                8 => raw[o],
                16 => (short)((raw[o] << 8) | raw[o + 1]),
                _ => (raw[o] << 24) | (raw[o + 1] << 16) | (raw[o + 2] << 8) | raw[o + 3],
            };
        }
        return r;
    }

    private static float[]? BytesToFloats(byte[] raw, int bitpix, int count)
    {
        int bpp = Math.Abs(bitpix) / 8;
        if (raw.Length < (long)count * bpp) return null;
        var r = new float[count];
        for (int i = 0; i < count; i++)
        {
            int o = i * bpp;
            r[i] = bitpix == -64
                ? (float)BitConverter.Int64BitsToDouble(ReadI64BE(raw, o))
                : BitConverter.Int32BitsToSingle((raw[o] << 24) | (raw[o + 1] << 16) | (raw[o + 2] << 8) | raw[o + 3]);
        }
        return r;
    }

    /// <summary>Byte width of one row cell for a TFORM, and (for a variable-length array) the
    /// descriptor kind 'P' (32-bit) or 'Q' (64-bit); otherwise '\0'.</summary>
    private static (int width, char kind) TformWidth(string tform)
    {
        int i = 0; while (i < tform.Length && char.IsDigit(tform[i])) i++;
        int repeat = i > 0 && int.TryParse(tform.AsSpan(0, i), out var r) ? r : 1;
        char type = i < tform.Length ? char.ToUpperInvariant(tform[i]) : '\0';
        return type switch
        {
            'P' => (8, 'P'),
            'Q' => (16, 'Q'),
            'L' or 'A' or 'B' or 'X' => (type == 'X' ? (repeat + 7) / 8 : repeat, '\0'),
            'I' => (2 * repeat, '\0'),
            'J' or 'E' => (4 * repeat, '\0'),
            'K' or 'D' or 'C' => (8 * repeat, '\0'),
            'M' => (16 * repeat, '\0'),
            _ => (0, '\0'),
        };
    }

    private static long ReadI32BE(byte[] a, int o)
        => (a[o] << 24) | (a[o + 1] << 16) | (a[o + 2] << 8) | a[o + 3];

    private static long ReadI64BE(byte[] a, int o)
    {
        long v = 0;
        for (int i = 0; i < 8; i++) v = (v << 8) | a[o + i];
        return v;
    }

    private static double ReadF64BE(byte[] a, int o) => BitConverter.Int64BitsToDouble(ReadI64BE(a, o));

    private static bool ReadFully(Stream fs, byte[] buffer)
    {
        int total = 0;
        while (total < buffer.Length)
        {
            int n = fs.Read(buffer, total, buffer.Length - total);
            if (n <= 0) return false;
            total += n;
        }
        return true;
    }

    private static string CardStr(IReadOnlyDictionary<string, string> cards, string key)
    {
        if (!cards.TryGetValue(key, out var card)) return "";
        var val = card.Length > 10 ? card[10..].Split('/')[0].Trim() : "";
        return val.Trim('\'').Trim();
    }
    private static int CardInt(IReadOnlyDictionary<string, string> cards, string key)
        => int.TryParse(CardStr(cards, key), out var v) ? v : 0;
    private static long CardLong(IReadOnlyDictionary<string, string> cards, string key)
        => long.TryParse(CardStr(cards, key), out var v) ? v
         : NumericParse.TryParse(CardStr(cards, key), out var d) ? (long)d : 0;
    private static double CardDouble(IReadOnlyDictionary<string, string> cards, string key)
        => NumericParse.TryParse(CardStr(cards, key), out var v) ? v : 0.0;
}
