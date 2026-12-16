using System.Buffers.Binary;
using System.Globalization;
using System.Text;

namespace pxdImageViewer;

/// <summary>One EXIF field, ready to show: its group (Image, Photo, GPS), a readable name and a readable value.</summary>
public sealed record ExifField(string Group, string Name, string Value);

/// <summary>
/// Reads every EXIF field a file carries, with no outside library (so the native build stays small): JPEG, TIFF and
/// TIFF-based camera RAW (DNG, CR2, NEF, ARW, ORF, RW2…), PNG, WebP, JPEG XL, and HEIC / AVIF / CR3 by finding the
/// EXIF block inside them. Damaged or hostile data gives fewer fields, never an exception.
/// </summary>
public static class Exif
{
    private const int MaxFields = 2000;

    public static IReadOnlyList<ExifField> Read(byte[] file)
    {
        try
        {
            var fields = new List<ExifField>();
            foreach (var tiff in FindTiff(file))
            {
                new Reader(file.AsMemory(tiff.Start, tiff.Length), fields).Run();
                if (fields.Count > 0 && !tiff.MoreMayFollow) break;
            }
            return Dedupe(fields);
        }
        catch
        {
            return [];
        }
    }

    // ---- Finding the TIFF-structured EXIF block ------------------------------------------------------------------

    private readonly record struct Block(int Start, int Length, bool MoreMayFollow = false);

    private static List<Block> FindTiff(ReadOnlySpan<byte> f)
    {
        var found = new List<Block>();
        if (f.Length < 12) return found;

        // JPEG: an APP1 segment "Exif\0\0" before the image data.
        if (f[0] == 0xFF && f[1] == 0xD8)
        {
            var p = 2;
            while (p + 4 <= f.Length && f[p] == 0xFF)
            {
                var marker = f[p + 1];
                if (marker == 0xFF) { p++; continue; }
                if (marker is 0xD9 or 0xDA) break;
                if (marker is >= 0xD0 and <= 0xD7 or 0x01) { p += 2; continue; }
                var len = BinaryPrimitives.ReadUInt16BigEndian(f[(p + 2)..]);
                if (len < 2 || p + 2 + len > f.Length) break;
                var body = f.Slice(p + 4, len - 2);
                if (marker == 0xE1 && body.Length > 14 && body[..6].SequenceEqual("Exif\0\0"u8) && IsTiff(body[6..]))
                {
                    found.Add(new Block(p + 4 + 6, len - 2 - 6));
                    return found;
                }
                p += 2 + len;
            }
            return found;
        }

        // TIFF and the camera RAW formats built on it: the whole file is the structure.
        if (IsTiff(f) || f[..4].SequenceEqual("IIRO"u8) || f[..4].SequenceEqual("IIRS"u8) || f[..4].SequenceEqual("IIU\0"u8))
        {
            found.Add(new Block(0, f.Length));
            return found;
        }

        // PNG: an eXIf chunk.
        if (f[..8].SequenceEqual(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }))
        {
            var p = 8;
            while (p + 12 <= f.Length)
            {
                var len = BinaryPrimitives.ReadUInt32BigEndian(f[p..]);
                if (len > int.MaxValue || p + 12 + (long)len > f.Length) break;
                var type = f.Slice(p + 4, 4);
                if (type.SequenceEqual("eXIf"u8)) return Add(found, f, p + 8, (int)len);
                if (type.SequenceEqual("IDAT"u8) || type.SequenceEqual("IEND"u8)) break;
                p += 12 + (int)len;
            }
            return found;
        }

        // WebP: a RIFF chunk "EXIF".
        if (f[..4].SequenceEqual("RIFF"u8) && f.Slice(8, 4).SequenceEqual("WEBP"u8))
        {
            var p = 12;
            while (p + 8 <= f.Length)
            {
                var len = BinaryPrimitives.ReadUInt32LittleEndian(f[(p + 4)..]);
                if (len > int.MaxValue || p + 8 + (long)len > f.Length) break;
                if (f.Slice(p, 4).SequenceEqual("EXIF"u8)) return Add(found, f, p + 8, (int)len);
                p += 8 + (int)len + (int)(len & 1);
            }
            return found;
        }

        // JPEG XL container: an "Exif" box, a 4-byte offset and then the TIFF data.
        if (f.Length > 16 && f.Slice(4, 8).SequenceEqual(new byte[] { 0x4A, 0x58, 0x4C, 0x20, 0x0D, 0x0A, 0x87, 0x0A }))
        {
            var p = 0;
            while (p + 8 <= f.Length)
            {
                long size = BinaryPrimitives.ReadUInt32BigEndian(f[p..]);
                var head = 8;
                if (size == 1 && p + 16 <= f.Length) { size = (long)BinaryPrimitives.ReadUInt64BigEndian(f[(p + 8)..]); head = 16; }
                else if (size == 0) size = f.Length - p;
                if (size < head || p + size > f.Length) break;
                if (f.Slice(p + 4, 4).SequenceEqual("Exif"u8) && size >= head + 4)
                {
                    var skip = (int)Math.Min(BinaryPrimitives.ReadUInt32BigEndian(f[(p + head)..]), (uint)(size - head - 4));
                    return Add(found, f, p + head + 4 + skip, (int)(size - head - 4 - skip));
                }
                p += (int)size;
            }
            return found;
        }

        // HEIC, AVIF, CR3 and other ISO-BMFF files keep EXIF as an item somewhere in the file, usually after "Exif\0\0".
        if (!f.Slice(4, 4).SequenceEqual("ftyp"u8)) return found;
        var limit = Math.Min(f.Length, 64 * 1024 * 1024);
        var span = f[..limit];
        var at = span.IndexOf("Exif\0\0"u8);
        while (at >= 0)
        {
            var s = at + 6;
            if (s + 8 <= limit && IsTiff(f[s..]))
            {
                found.Add(new Block(s, f.Length - s));
                return found;
            }
            var next = span[(at + 1)..].IndexOf("Exif\0\0"u8);
            at = next < 0 ? -1 : at + 1 + next;
        }

        // Canon CR3 and some HEIF writers: bare TIFF headers (CR3 has one per CMT box: image, photo, GPS…).
        foreach (var magic in new[] { "II*\0\x08\0\0\0"u8.ToArray(), "MM\0*\0\0\0\x08"u8.ToArray() })
        {
            var from = 0;
            while (found.Count < 8)
            {
                var i = span[from..].IndexOf(magic);
                if (i < 0) break;
                found.Add(new Block(from + i, f.Length - from - i, MoreMayFollow: true));
                from += i + 8;
            }
        }
        found.Sort((a, b) => a.Start.CompareTo(b.Start));
        return found;
    }

    private static List<Block> Add(List<Block> found, ReadOnlySpan<byte> f, int start, int len)
    {
        if (len > 6 && f.Slice(start, 6).SequenceEqual("Exif\0\0"u8)) { start += 6; len -= 6; }
        if (len >= 8 && IsTiff(f.Slice(start, len))) found.Add(new Block(start, len));
        return found;
    }

    private static bool IsTiff(ReadOnlySpan<byte> b) =>
        b.Length >= 8 && ((b[0] == 'I' && b[1] == 'I' && b[2] == 42 && b[3] == 0) || (b[0] == 'M' && b[1] == 'M' && b[2] == 0 && b[3] == 42));

    private static List<ExifField> Dedupe(List<ExifField> fields)
    {
        var seen = new HashSet<(string, string)>();
        var result = new List<ExifField>(fields.Count);
        foreach (var f in fields)
            if (seen.Add((f.Group, f.Name))) result.Add(f);
        return result;
    }

    // ---- Walking the IFDs --------------------------------------------------------------------------------------------

    private sealed class Reader(ReadOnlyMemory<byte> mem, List<ExifField> output)
    {
        private ReadOnlySpan<byte> d => mem.Span;
        private bool _le;
        private readonly HashSet<long> _visited = [];

        public void Run()
        {
            if (d.Length < 8) return;
            _le = d[0] == 'I';
            var ifd0 = U32(4);
            var entries = Ifd(ifd0, out _);
            Emit("Image", entries, ImageNames);

            foreach (var (pointer, group) in new[] { (0x8769, "Photo"), (0x8825, "GPS") })
            {
                var e = entries.FirstOrDefault(x => x.Tag == pointer);
                if (e is null) continue;
                var sub = Ifd(e.Offset(this), out _);
                if (group == "GPS") EmitGps(sub);
                else
                {
                    Emit("Photo", sub, ImageNames);
                    if (sub.FirstOrDefault(x => x.Tag == 0xA005) is { } interop)
                        Emit("Photo", Ifd(interop.Offset(this), out _), InteropNames);
                }
            }
        }

        private List<Entry> Ifd(long at, out long next)
        {
            next = 0;
            var list = new List<Entry>();
            if (at < 8 || at + 2 > d.Length || !_visited.Add(at)) return list;
            int count = U16((int)at);
            if (count > 1000 || at + 2 + count * 12L > d.Length) return list;
            for (var i = 0; i < count; i++)
            {
                var p = (int)at + 2 + i * 12;
                var e = new Entry(U16(p), U16(p + 2), U32(p + 4), p + 8);
                if (e.Type is >= 1 and <= 13) list.Add(e);
            }
            var np = (int)at + 2 + count * 12;
            if (np + 4 <= d.Length) next = U32(np);
            return list;
        }

        private void Emit(string group, List<Entry> entries, Dictionary<int, string> names)
        {
            foreach (var e in entries)
            {
                if (output.Count >= MaxFields) return;
                if (Hidden.Contains(e.Tag)) continue;
                var name = names.TryGetValue(e.Tag, out var n) ? n : $"Tag 0x{e.Tag:X4}";
                var value = Format(e, names == InteropNames ? -1 : e.Tag);
                if (!string.IsNullOrWhiteSpace(value)) output.Add(new ExifField(group, name, value));
            }
        }

        private void EmitGps(List<Entry> entries)
        {
            string? Ref(int tag) => entries.FirstOrDefault(x => x.Tag == tag) is { } e ? Ascii(e) : null;
            foreach (var e in entries)
            {
                if (output.Count >= MaxFields) return;
                string? value = e.Tag switch
                {
                    1 or 3 or 5 or 12 or 14 or 16 or 23 or 19 or 21 or 25 => null, // shown with their values
                    0 => string.Join('.', Bytes(e).ToArray()),
                    2 or 4 => Dms(e, Ref(e.Tag - 1)),
                    20 or 22 => Dms(e, Ref(e.Tag - 1)),
                    6 => Altitude(e, entries.FirstOrDefault(x => x.Tag == 5)),
                    7 => Time(e),
                    13 => $"{Num(Rationals(e).FirstOrDefault())} {Ref(12) switch { "K" => "km/h", "M" => "mph", "N" => "knots", _ => "" }}".Trim(),
                    15 or 17 or 24 => $"{Num(Rationals(e).FirstOrDefault())}°{(Ref(e.Tag - 1) switch { "T" => " true", "M" => " magnetic", _ => "" })}",
                    26 => $"{Num(Rationals(e).FirstOrDefault())} {Ref(25) switch { "K" => "km", "M" => "miles", "N" => "nautical miles", _ => "" }}".Trim(),
                    27 or 28 => Comment(e),
                    29 => Ascii(e).Replace(':', '-'),
                    30 => U16At(e) switch { 0 => "No correction", 1 => "Differential correction", var v => v.ToString(CultureInfo.InvariantCulture) },
                    _ => Format(e, -1),
                };
                if (string.IsNullOrWhiteSpace(value)) continue;
                var name = GpsNames.TryGetValue(e.Tag, out var n) ? n : $"Tag 0x{e.Tag:X4}";
                output.Add(new ExifField("GPS", name, value));
            }
        }

        // ---- Values ----

        public sealed record Entry(int Tag, int Type, long Count, int InlineAt)
        {
            public long Offset(Reader r) => r.Numbers(this).FirstOrDefault() is var v and > 0 ? (long)v : 0;
        }

        private static int Size(int type) => type switch { 1 or 2 or 6 or 7 => 1, 3 or 8 => 2, 4 or 9 or 11 or 13 => 4, _ => 8 };

        /// <summary>Where the value's bytes are, or an empty span when they point outside the data.</summary>
        private ReadOnlySpan<byte> Raw(Entry e)
        {
            var len = e.Count * Size(e.Type);
            if (len <= 0 || len > d.Length) return default;
            long at = len <= 4 ? e.InlineAt : U32(e.InlineAt);
            if (at < 0 || at + len > d.Length) return default;
            return d.Slice((int)at, (int)len);
        }

        private ReadOnlySpan<byte> Bytes(Entry e) => e.Type is 1 or 2 or 6 or 7 ? Raw(e) : default;

        private string Ascii(Entry e)
        {
            var b = Raw(e);
            var end = b.IndexOf((byte)0);
            if (end >= 0) b = b[..end];
            return Clean(Encoding.UTF8.GetString(b));
        }

        public List<double> Numbers(Entry e)
        {
            var b = Raw(e);
            var size = Size(e.Type);
            var list = new List<double>();
            for (var i = 0; i + size <= b.Length && list.Count < 4096; i += size)
            {
                var s = b[i..];
                list.Add(e.Type switch
                {
                    1 or 7 => s[0],
                    6 => (sbyte)s[0],
                    3 => R16(s),
                    8 => (short)R16(s),
                    4 or 13 => R32(s),
                    9 => (int)R32(s),
                    11 => BitConverter.Int32BitsToSingle((int)R32(s)),
                    12 => BitConverter.Int64BitsToDouble((long)(_le ? BinaryPrimitives.ReadUInt64LittleEndian(s) : BinaryPrimitives.ReadUInt64BigEndian(s))),
                    5 => R32(s[4..]) == 0 ? double.NaN : R32(s) / (double)R32(s[4..]),
                    10 => (int)R32(s[4..]) == 0 ? double.NaN : (int)R32(s) / (double)(int)R32(s[4..]),
                    _ => double.NaN,
                });
            }
            return list;
        }

        private List<(long Num, long Den)> Rationals(Entry e)
        {
            var list = new List<(long, long)>();
            if (e.Type is not (5 or 10)) return list;
            var b = Raw(e);
            for (var i = 0; i + 8 <= b.Length; i += 8)
                list.Add(e.Type == 5 ? (R32(b[i..]), R32(b[(i + 4)..])) : ((int)R32(b[i..]), (int)R32(b[(i + 4)..])));
            return list;
        }

        private int U16At(Entry e) => Numbers(e) is [var v, ..] && !double.IsNaN(v) ? (int)v : -1;

        private string Format(Entry e, int tag)
        {
            if (tag >= 0 && Special(e, tag) is { } special) return special;
            switch (e.Type)
            {
                case 2:
                    var s = Ascii(e);
                    return IsDate(s) ? s[..10].Replace(':', '-') + s[10..] : s;
                case 7:
                    return Undefined(e);
                case 1 when e.Count > 16:
                    return Undefined(e);
            }
            var nums = Numbers(e);
            if (nums.Count == 0) return "";
            if (nums.Count > 16) return $"({nums.Count} values)";
            if (e.Type is 5 or 10) return string.Join(", ", Rationals(e).Select(Num));
            return string.Join(", ", nums.Select(Num));
        }

        /// <summary>Named values and units for the fields people actually read.</summary>
        private string? Special(Entry e, int tag)
        {
            var v = U16At(e);
            var r = Rationals(e);
            double R0() => r.Count > 0 && r[0].Den != 0 ? r[0].Num / (double)r[0].Den : double.NaN;
            return tag switch
            {
                0x0112 => v switch
                {
                    1 => "Normal", 2 => "Mirrored", 3 => "Rotated 180°", 4 => "Mirrored, rotated 180°",
                    5 => "Mirrored, rotated 90° left", 6 => "Rotated 90° right", 7 => "Mirrored, rotated 90° right",
                    8 => "Rotated 90° left", _ => null,
                },
                0x0128 or 0xA210 => v switch { 1 => "None", 2 => "Inches", 3 => "Centimetres", _ => null },
                0x0103 => v switch { 1 => "Uncompressed", 5 => "LZW", 6 or 7 => "JPEG", 8 or 32946 => "Deflate", 32773 => "PackBits", 34892 => "Lossy JPEG", _ => null },
                0x0106 => v switch { 0 => "White is zero", 1 => "Black is zero", 2 => "RGB", 3 => "Palette", 5 => "CMYK", 6 => "YCbCr", 32803 => "Colour filter array", 34892 => "Linear raw", _ => null },
                0x0213 => v switch { 1 => "Centred", 2 => "Co-sited", _ => null },
                0x011C => v switch { 1 => "Chunky", 2 => "Planar", _ => null },
                0x829A => double.IsNaN(R0()) ? null : R0() >= 1 || R0() <= 0 ? $"{Num(R0())} s" : $"1/{Num(Math.Round(1 / R0(), 1))} s",
                0x829D => double.IsNaN(R0()) ? null : $"f/{R0():0.0#}",
                0x9201 => Numbers(e) is [var sv] && !double.IsNaN(sv) ? (sv > 0 ? $"1/{Math.Round(Math.Pow(2, sv)):0} s" : $"{Num(Math.Round(Math.Pow(2, -sv), 1))} s") : null,
                0x9202 or 0x9205 => Numbers(e) is [var av] && !double.IsNaN(av) ? $"f/{Math.Pow(2, av / 2):0.0#}" : null,
                0x9203 => Numbers(e) is [var bv] && !double.IsNaN(bv) ? $"{bv:0.##} EV" : null,
                0x9204 => Numbers(e) is [var ev] && !double.IsNaN(ev) ? $"{(ev > 0 ? "+" : "")}{ev:0.##} EV" : null,
                0x9206 => double.IsNaN(R0()) ? null : $"{Num(R0())} m",
                0x920A => double.IsNaN(R0()) ? null : $"{Num(R0())} mm",
                0xA405 => v > 0 ? $"{v} mm" : null,
                0xA432 => LensSpec(r),
                0x8822 => v switch
                {
                    0 => "Not defined", 1 => "Manual", 2 => "Program (auto)", 3 => "Aperture priority", 4 => "Shutter priority",
                    5 => "Creative (depth of field)", 6 => "Action (fast shutter)", 7 => "Portrait", 8 => "Landscape", _ => null,
                },
                0x9207 => v switch { 0 => "Unknown", 1 => "Average", 2 => "Centre-weighted average", 3 => "Spot", 4 => "Multi-spot", 5 => "Pattern", 6 => "Partial", 255 => "Other", _ => null },
                0x9208 => v switch
                {
                    0 => "Unknown", 1 => "Daylight", 2 => "Fluorescent", 3 => "Tungsten", 4 => "Flash", 9 => "Fine weather", 10 => "Cloudy",
                    11 => "Shade", 12 => "Daylight fluorescent", 13 => "Day white fluorescent", 14 => "Cool white fluorescent",
                    15 => "White fluorescent", 17 => "Standard light A", 18 => "Standard light B", 19 => "Standard light C",
                    20 => "D55", 21 => "D65", 22 => "D75", 23 => "D50", 24 => "ISO studio tungsten", 255 => "Other", _ => null,
                },
                0x9209 => v < 0 ? null : Flash(v),
                0xA001 => v switch { 1 => "sRGB", 2 => "Adobe RGB", 0xFFFF => "Uncalibrated", _ => null },
                0xA217 => v switch { 1 => "Not defined", 2 => "One-chip colour area", 3 => "Two-chip colour area", 4 => "Three-chip colour area", 5 => "Colour sequential area", 7 => "Trilinear", 8 => "Colour sequential linear", _ => null },
                0xA300 => Raw(e) is [var fs, ..] ? fs switch { 1 => "Film scanner", 2 => "Reflection print scanner", 3 => "Digital camera", _ => null } : null,
                0xA301 => Raw(e) is [1, ..] ? "Directly photographed" : null,
                0xA401 => v switch { 0 => "Normal", 1 => "Custom", _ => null },
                0xA402 => v switch { 0 => "Auto", 1 => "Manual", 2 => "Auto bracket", _ => null },
                0xA403 => v switch { 0 => "Auto", 1 => "Manual", _ => null },
                0xA404 => double.IsNaN(R0()) ? null : R0() == 0 ? "Not used" : $"{Num(R0())}×",
                0xA406 => v switch { 0 => "Standard", 1 => "Landscape", 2 => "Portrait", 3 => "Night", _ => null },
                0xA407 => v switch { 0 => "None", 1 => "Low gain up", 2 => "High gain up", 3 => "Low gain down", 4 => "High gain down", _ => null },
                0xA408 => v switch { 0 => "Normal", 1 => "Low", 2 => "High", _ => null },
                0xA409 => v switch { 0 => "Normal", 1 => "Low", 2 => "High", _ => null },
                0xA40A => v switch { 0 => "Normal", 1 => "Soft", 2 => "Hard", _ => null },
                0xA40C => v switch { 0 => "Unknown", 1 => "Macro", 2 => "Close", 3 => "Distant", _ => null },
                0x8830 => v switch { 1 => "Standard output sensitivity", 2 => "Recommended exposure index", 3 => "ISO speed", 4 => "SOS and REI", 5 => "SOS and ISO speed", 6 => "REI and ISO speed", 7 => "SOS, REI and ISO speed", _ => null },
                0x9101 => Components(Raw(e)),
                0x9286 => Comment(e),
                0x927C => Raw(e).Length is var mn and > 0 ? $"({mn:N0} bytes, maker-specific)" : null,
                0x8773 => Raw(e).Length is var icc and > 0 ? $"({icc:N0} bytes)" : null,
                0x9C9B or 0x9C9C or 0x9C9D or 0x9C9E or 0x9C9F => Clean(Encoding.Unicode.GetString(Raw(e)).TrimEnd('\0')),
                _ => null,
            };
        }

        private static string Flash(int v)
        {
            if ((v & 0x20) != 0) return "No flash function";
            var parts = new List<string> { (v & 1) != 0 ? "Fired" : "Did not fire" };
            switch ((v >> 3) & 3)
            {
                case 1: parts.Add("compulsory"); break;
                case 2: parts.Add("suppressed"); break;
                case 3: parts.Add("auto"); break;
            }
            if ((v & 0x40) != 0) parts.Add("red-eye reduction");
            if (((v >> 1) & 3) == 2) parts.Add("return not detected");
            if (((v >> 1) & 3) == 3) parts.Add("return detected");
            return string.Join(", ", parts);
        }

        private static string? LensSpec(List<(long Num, long Den)> r)
        {
            if (r.Count != 4) return null;
            double V(int i) => r[i].Den == 0 ? double.NaN : r[i].Num / (double)r[i].Den;
            var focal = V(0) == V(1) || double.IsNaN(V(1)) ? $"{Num(V(0))} mm" : $"{Num(V(0))}–{Num(V(1))} mm";
            var f = double.IsNaN(V(2)) ? "" : V(2) == V(3) || double.IsNaN(V(3)) ? $" f/{Num(V(2))}" : $" f/{Num(V(2))}–{Num(V(3))}";
            return double.IsNaN(V(0)) ? null : focal + f;
        }

        private static string? Components(ReadOnlySpan<byte> b)
        {
            if (b.Length == 0) return null;
            var sb = new StringBuilder();
            foreach (var c in b)
                sb.Append(c switch { 1 => "Y", 2 => "Cb", 3 => "Cr", 4 => "R", 5 => "G", 6 => "B", _ => "" });
            return sb.Length == 0 ? null : sb.ToString();
        }

        /// <summary>UserComment and GPS text fields: an 8-byte character-set header, then the text.</summary>
        private string? Comment(Entry e)
        {
            var b = Raw(e);
            if (b.Length < 8) return null;
            var head = b[..8];
            var text = b[8..];
            string s;
            if (head.StartsWith("UNICODE"u8))
                s = (_le ? Encoding.Unicode : Encoding.BigEndianUnicode).GetString(text[..(text.Length & ~1)]);
            else if (head.StartsWith("ASCII"u8) || head.IndexOfAnyExcept((byte)0) < 0)
                s = Encoding.UTF8.GetString(text);
            else
                return Undefined(e);
            s = Clean(s.Replace("\0", ""));
            return s.Length == 0 ? null : s;
        }

        private string Undefined(Entry e)
        {
            var b = Raw(e);
            if (b.Length == 0) return "";
            var trimmed = b.TrimEnd((byte)0);
            if (trimmed.Length > 0 && trimmed.IndexOfAnyExceptInRange((byte)0x20, (byte)0x7E) < 0)
                return Clean(Encoding.ASCII.GetString(trimmed)) is var t && t.Length <= 200 ? Version(t) : $"({b.Length:N0} bytes)";
            if (b.Length <= 16) return string.Join(" ", b.ToArray().Select(x => x.ToString("X2")));
            return $"({b.Length:N0} bytes)";
        }

        /// <summary>ExifVersion and FlashpixVersion are four digits: "0232" reads 2.32.</summary>
        private static string Version(string s) =>
            s.Length == 4 && s.All(char.IsAsciiDigit) ? $"{int.Parse(s[..2], CultureInfo.InvariantCulture)}.{s[2..]}" : s;

        private string? Dms(Entry e, string? hemisphere)
        {
            var r = Rationals(e);
            if (r.Count != 3 || r.Any(x => x.Den == 0)) return Format(e, -1);
            double V(int i) => r[i].Num / (double)r[i].Den;
            var deg = V(0) + V(1) / 60 + V(2) / 3600;
            var signed = hemisphere is "S" or "W" ? -deg : deg;
            var dmsD = Math.Floor(deg);
            var dmsM = Math.Floor((deg - dmsD) * 60);
            var dmsS = (deg - dmsD - dmsM / 60) * 3600;
            return $"{dmsD:0}° {dmsM:0}′ {dmsS:0.0#}″ {hemisphere}".TrimEnd() + $"  ({signed.ToString("0.######", CultureInfo.InvariantCulture)})";
        }

        private string? Altitude(Entry e, Entry? refEntry)
        {
            var r = Rationals(e);
            if (r.Count == 0 || r[0].Den == 0) return null;
            var below = refEntry is not null && Raw(refEntry) is [1, ..];
            return $"{Num(r[0].Num / (double)r[0].Den)} m {(below ? "below" : "above")} sea level";
        }

        private string? Time(Entry e)
        {
            var r = Rationals(e);
            if (r.Count != 3 || r.Any(x => x.Den == 0)) return null;
            double V(int i) => r[i].Num / (double)r[i].Den;
            return $"{V(0):00}:{V(1):00}:{Math.Floor(V(2)):00} UTC";
        }

        private static string Num((long Num, long Den) r) =>
            r.Den == 0 ? "–" : r.Den == 1 ? r.Num.ToString(CultureInfo.InvariantCulture) : Num(r.Num / (double)r.Den);

        private static string Num(double v) => double.IsNaN(v) ? "–" : v.ToString("0.####", CultureInfo.InvariantCulture);

        private static bool IsDate(string s) =>
            s.Length >= 19 && s[4] == ':' && s[7] == ':' && s[10] == ' ' && s[13] == ':' && s[16] == ':' && char.IsAsciiDigit(s[0]);

        private static string Clean(string s)
        {
            var sb = new StringBuilder(s.Length);
            foreach (var c in s.Trim()) sb.Append(char.IsControl(c) && c != '\n' ? ' ' : c);
            var t = sb.ToString().Trim();
            return t.Length > 500 ? t[..500] + "…" : t;
        }

        private int U16(int p) => R16(d[p..]);
        private long U32(int p) => R32(d[p..]);
        private ushort R16(ReadOnlySpan<byte> s) => _le ? BinaryPrimitives.ReadUInt16LittleEndian(s) : BinaryPrimitives.ReadUInt16BigEndian(s);
        private uint R32(ReadOnlySpan<byte> s) => _le ? BinaryPrimitives.ReadUInt32LittleEndian(s) : BinaryPrimitives.ReadUInt32BigEndian(s);
    }

    // ---- Names -------------------------------------------------------------------------------------------------------

    /// <summary>Pointers, strip/tile layout and embedded blobs: structure, not information.</summary>
    private static readonly HashSet<int> Hidden =
    [
        0x8769, 0x8825, 0xA005, 0x014A, 0x0111, 0x0117, 0x0144, 0x0145, 0x0201, 0x0202, 0x02BC, 0x83BB, 0x8649,
        0x0116, 0x0142, 0x0143, 0x00FE,
    ];

    private static readonly Dictionary<int, string> InteropNames = new()
    {
        [0x0001] = "Interoperability index", [0x0002] = "Interoperability version",
        [0x1000] = "Related image file format", [0x1001] = "Related image width", [0x1002] = "Related image height",
    };

    private static readonly Dictionary<int, string> ImageNames = new()
    {
        [0x000B] = "Processing software",
        [0x0100] = "Image width", [0x0101] = "Image height", [0x0102] = "Bits per sample", [0x0103] = "Compression",
        [0x0106] = "Photometric interpretation", [0x0107] = "Thresholding", [0x010A] = "Fill order",
        [0x010D] = "Document name", [0x010E] = "Image description", [0x010F] = "Camera make", [0x0110] = "Camera model",
        [0x0112] = "Orientation", [0x0115] = "Samples per pixel", [0x0118] = "Min sample value", [0x0119] = "Max sample value",
        [0x011A] = "X resolution", [0x011B] = "Y resolution", [0x011C] = "Planar configuration", [0x011D] = "Page name",
        [0x0122] = "Gray response unit", [0x0128] = "Resolution unit", [0x0129] = "Page number", [0x012D] = "Transfer function",
        [0x0131] = "Software", [0x0132] = "Date and time", [0x013B] = "Artist", [0x013C] = "Host computer", [0x013D] = "Predictor",
        [0x013E] = "White point", [0x013F] = "Primary chromaticities", [0x0140] = "Colour map", [0x0141] = "Halftone hints",
        [0x0152] = "Extra samples", [0x0153] = "Sample format", [0x0211] = "YCbCr coefficients", [0x0212] = "YCbCr subsampling",
        [0x0213] = "YCbCr positioning", [0x0214] = "Reference black/white", [0x4746] = "Rating", [0x4749] = "Rating percent",
        [0x828D] = "CFA repeat pattern dim", [0x828E] = "CFA pattern", [0x8298] = "Copyright",
        [0x829A] = "Exposure time", [0x829D] = "F-number", [0x8822] = "Exposure program", [0x8824] = "Spectral sensitivity",
        [0x8827] = "ISO", [0x8828] = "OECF", [0x8829] = "Interlace", [0x882A] = "Time zone offset", [0x882B] = "Self-timer mode",
        [0x8830] = "Sensitivity type", [0x8831] = "Standard output sensitivity", [0x8832] = "Recommended exposure index",
        [0x8833] = "ISO speed", [0x8834] = "ISO speed latitude yyy", [0x8835] = "ISO speed latitude zzz",
        [0x9000] = "EXIF version", [0x9003] = "Date taken", [0x9004] = "Date digitized",
        [0x9010] = "Time zone", [0x9011] = "Time zone (taken)", [0x9012] = "Time zone (digitized)",
        [0x9101] = "Components configuration", [0x9102] = "Compressed bits per pixel", [0x9201] = "Shutter speed",
        [0x9202] = "Aperture", [0x9203] = "Brightness", [0x9204] = "Exposure compensation", [0x9205] = "Max aperture",
        [0x9206] = "Subject distance", [0x9207] = "Metering mode", [0x9208] = "Light source", [0x9209] = "Flash",
        [0x920A] = "Focal length", [0x9211] = "Image number", [0x9212] = "Security classification", [0x9213] = "Image history",
        [0x9214] = "Subject area", [0x927C] = "Maker note", [0x9286] = "User comment",
        [0x9290] = "Sub-second time", [0x9291] = "Sub-second time (taken)", [0x9292] = "Sub-second time (digitized)",
        [0x9400] = "Ambient temperature", [0x9401] = "Humidity", [0x9402] = "Pressure", [0x9403] = "Water depth",
        [0x9404] = "Acceleration", [0x9405] = "Camera elevation angle",
        [0x9C9B] = "Title", [0x9C9C] = "Comments", [0x9C9D] = "Author", [0x9C9E] = "Keywords", [0x9C9F] = "Subject",
        [0xA000] = "Flashpix version", [0xA001] = "Colour space", [0xA002] = "Pixel width", [0xA003] = "Pixel height",
        [0xA004] = "Related sound file", [0xA20B] = "Flash energy", [0xA20C] = "Spatial frequency response",
        [0xA20E] = "Focal plane X resolution", [0xA20F] = "Focal plane Y resolution", [0xA210] = "Focal plane resolution unit",
        [0xA214] = "Subject location", [0xA215] = "Exposure index", [0xA217] = "Sensing method", [0xA300] = "File source",
        [0xA301] = "Scene type", [0xA302] = "CFA pattern", [0xA401] = "Custom rendered", [0xA402] = "Exposure mode",
        [0xA403] = "White balance", [0xA404] = "Digital zoom ratio", [0xA405] = "Focal length (35 mm)",
        [0xA406] = "Scene capture type", [0xA407] = "Gain control", [0xA408] = "Contrast", [0xA409] = "Saturation",
        [0xA40A] = "Sharpness", [0xA40B] = "Device setting description", [0xA40C] = "Subject distance range",
        [0xA420] = "Image unique ID", [0xA430] = "Camera owner", [0xA431] = "Camera serial number",
        [0xA432] = "Lens", [0xA433] = "Lens make", [0xA434] = "Lens model", [0xA435] = "Lens serial number",
        [0xA436] = "Image title", [0xA437] = "Photographer", [0xA438] = "Image editor", [0xA439] = "Camera firmware",
        [0xA43A] = "RAW developing software", [0xA43B] = "Image editing software", [0xA43C] = "Metadata editing software",
        [0xA460] = "Composite image", [0xA461] = "Source image count", [0xA462] = "Source exposure times",
        [0xA500] = "Gamma", [0xC612] = "DNG version", [0xC613] = "DNG backward version", [0xC614] = "Unique camera model",
        [0xC615] = "Localized camera model", [0xC621] = "Colour matrix 1", [0xC622] = "Colour matrix 2",
        [0xC627] = "Analog balance", [0xC628] = "As-shot neutral", [0xC62A] = "Baseline exposure",
        [0xC62B] = "Baseline noise", [0xC62C] = "Baseline sharpness", [0xC62F] = "Camera serial number",
        [0xC630] = "Lens info", [0xC65A] = "Calibration illuminant 1", [0xC65B] = "Calibration illuminant 2",
        [0xC68B] = "Original raw file name", [0xC6F8] = "Profile name", [0xC71E] = "Raw data unique ID",
        [0x8773] = "ICC profile",
    };

    private static readonly Dictionary<int, string> GpsNames = new()
    {
        [0] = "GPS version", [2] = "Latitude", [4] = "Longitude", [6] = "Altitude", [7] = "Time",
        [8] = "Satellites", [9] = "Receiver status", [10] = "Measure mode", [11] = "Precision (DOP)", [13] = "Speed",
        [15] = "Direction of travel", [17] = "Direction facing", [18] = "Map datum", [20] = "Destination latitude",
        [22] = "Destination longitude", [24] = "Destination bearing", [26] = "Destination distance",
        [27] = "Positioning method", [28] = "Area", [29] = "Date", [30] = "Differential", [31] = "Horizontal error",
    };
}
