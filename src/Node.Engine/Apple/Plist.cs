using System.Globalization;
using System.Text;
using System.Xml.Linq;

namespace Node.Engine.Apple;

/// <summary>Minimal property-list model: enough for GSA/Anisette traffic.
/// No deserialization of arbitrary CLR types (unlike XML/DataContract serializers).</summary>
public abstract class PlValue
{
    public static PlString S(string value) => new(value);
    public static PlData D(byte[] value) => new(value);
    public static PlInt I(long value) => new(value);
    public static PlBool B(bool value) => new(value);
    public static PlArray A(params PlValue[] items) => new(items);
}

public sealed class PlNull : PlValue
{
    public static readonly PlNull Instance = new();
    private PlNull() { }
}

public sealed class PlBool(bool value) : PlValue
{
    public bool Value { get; } = value;
}

public sealed class PlInt(long value) : PlValue
{
    public long Value { get; } = value;
}

public sealed class PlReal(double value) : PlValue
{
    public double Value { get; } = value;
}

public sealed class PlString(string value) : PlValue
{
    public string Value { get; } = value ?? "";
}

public sealed class PlData(byte[] value) : PlValue
{
    public byte[] Value { get; } = value ?? [];
}

public sealed class PlArray : PlValue
{
    public List<PlValue> Items { get; } = [];
    public PlArray() { }
    public PlArray(IEnumerable<PlValue> items) => Items.AddRange(items);
}

public sealed class PlDict : PlValue
{
    public Dictionary<string, PlValue> Items { get; } = new(StringComparer.Ordinal);
    public PlValue? this[string key] => Items.TryGetValue(key, out var value) ? value : null;
    public PlDict Add(string key, PlValue value) { Items[key] = value; return this; }
    public string? Str(string key) => this[key] is PlString s ? s.Value : this[key] is PlInt i ? i.Value.ToString(CultureInfo.InvariantCulture) : null;
    public byte[]? Data(string key) => this[key] is PlData d ? d.Value : null;
    public long? Int(string key) => this[key] switch
    {
        PlInt i => i.Value,
        PlReal r when r.Value is > long.MinValue and < long.MaxValue => (long)r.Value,
        PlString s when long.TryParse(s.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) => n,
        _ => null
    };
    public PlDict? Dict(string key) => this[key] as PlDict;
    public PlArray? Arr(string key) => this[key] as PlArray;
    public bool Has(string key) => Items.ContainsKey(key);
}

/// <summary>XML plist writer (GSA accepts XML) and XML/binary plist reader.</summary>
public static class Plist
{
    private static readonly byte[] BinaryMagic = "bplist00"u8.ToArray();

    public static byte[] WriteXml(PlValue value)
    {
        var sb = new StringBuilder(512);
        sb.Append("<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n");
        sb.Append("<!DOCTYPE plist PUBLIC \"-//Apple//DTD PLIST 1.0//EN\" \"http://www.apple.com/DTDs/PropertyList-1.0.dtd\">\n");
        sb.Append("<plist version=\"1.0\">\n");
        WriteXml(sb, value, 0);
        sb.Append("</plist>\n");
        return new UTF8Encoding(false).GetBytes(sb.ToString());
    }

    private static void WriteXml(StringBuilder sb, PlValue value, int depth)
    {
        var pad = new string('\t', depth + 1);
        switch (value)
        {
            case PlNull: sb.Append(pad).Append("<null/>\n"); break;
            case PlBool b: sb.Append(pad).Append(b.Value ? "<true/>" : "<false/>").Append('\n'); break;
            case PlInt i: sb.Append(pad).Append("<integer>").Append(i.Value.ToString(CultureInfo.InvariantCulture)).Append("</integer>\n"); break;
            case PlReal r: sb.Append(pad).Append("<real>").Append(r.Value.ToString("R", CultureInfo.InvariantCulture)).Append("</real>\n"); break;
            case PlString s: sb.Append(pad).Append("<string>").Append(Escape(s.Value)).Append("</string>\n"); break;
            case PlData d: sb.Append(pad).Append("<data>").Append(Convert.ToBase64String(d.Value)).Append("</data>\n"); break;
            case PlArray a:
                sb.Append(pad).Append("<array>\n");
                foreach (var item in a.Items) WriteXml(sb, item, depth + 1);
                sb.Append(pad).Append("</array>\n");
                break;
            case PlDict dict:
                sb.Append(pad).Append("<dict>\n");
                foreach (var pair in dict.Items)
                {
                    sb.Append(pad).Append("\t<key>").Append(Escape(pair.Key)).Append("</key>\n");
                    WriteXml(sb, pair.Value, depth + 1);
                }
                sb.Append(pad).Append("</dict>\n");
                break;
            default: throw new InvalidDataException("Unsupported plist value.");
        }
    }

    private static string Escape(string value)
    {
        if (value.Length == 0) return "";
        var sb = new StringBuilder(value.Length + 8);
        foreach (var ch in value)
        {
            switch (ch)
            {
                case '&': sb.Append("&amp;"); break;
                case '<': sb.Append("&lt;"); break;
                case '>': sb.Append("&gt;"); break;
                default:
                    if (ch < 0x20 && ch is not ('\t' or '\n' or '\r')) sb.Append(' ');
                    else sb.Append(ch);
                    break;
            }
        }
        return sb.ToString();
    }

    /// <summary>Parses an XML or binary (bplist00) property list. Throws on malformed input.</summary>
    public static PlValue Parse(ReadOnlySpan<byte> data)
    {
        if (data.Length == 0 || data.Length > 4 * 1024 * 1024) throw new InvalidDataException("plist size invalid");
        if (data.StartsWith(BinaryMagic)) return new BinaryParser(data.ToArray()).ParseDocument();
        return ParseXml(data);
    }

    private static PlValue ParseXml(ReadOnlySpan<byte> data)
    {
        // Accept a BOM and reject UTF-16 payloads explicitly instead of guessing.
        if (data.Length >= 2 && (data[0] == 0xFF && data[1] == 0xFE || data[0] == 0xFE && data[1] == 0xFF))
            throw new InvalidDataException("plist encoding unsupported");
        XDocument document;
        try { document = XDocument.Parse(new UTF8Encoding(false, true).GetString(data)); }
        catch (Exception error) when (error is System.Xml.XmlException or DecoderFallbackException)
        { throw new InvalidDataException("plist XML invalid", error); }
        var root = document.Root ?? throw new InvalidDataException("plist root missing");
        var node = root.Name.LocalName == "plist" ? root.Elements().FirstOrDefault() : root;
        return node is null ? throw new InvalidDataException("plist value missing") : FromXml(node);
    }

    private static PlValue FromXml(XElement node)
    {
        switch (node.Name.LocalName)
        {
            case "dict":
            {
                var dict = new PlDict();
                string? key = null;
                foreach (var child in node.Elements())
                {
                    if (child.Name.LocalName == "key") { key = child.Value; continue; }
                    if (key is null) throw new InvalidDataException("plist dict key missing");
                    dict.Add(key, FromXml(child));
                    key = null;
                }
                return dict;
            }
            case "array": return new PlArray(node.Elements().Select(FromXml));
            case "string": return new PlString(node.Value);
            case "integer":
                if (!long.TryParse(node.Value.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var integer))
                    throw new InvalidDataException("plist integer invalid");
                return new PlInt(integer);
            case "real":
                if (!double.TryParse(node.Value.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var real))
                    throw new InvalidDataException("plist real invalid");
                return new PlReal(real);
            case "true": return new PlBool(true);
            case "false": return new PlBool(false);
            case "data":
                try { return new PlData(Convert.FromBase64String(string.Concat(node.Value.Where(c => !char.IsWhiteSpace(c))))); }
                catch (FormatException error) { throw new InvalidDataException("plist data invalid", error); }
            case "date": return new PlString(node.Value);
            case "null": return PlNull.Instance;
            default: throw new InvalidDataException("plist element unsupported");
        }
    }

    /// <summary>Binary property list (bplist00) reader, bounded and cycle tolerant.</summary>
    private sealed class BinaryParser(byte[] buffer)
    {
        private readonly Dictionary<long, PlValue> memo = [];
        private readonly HashSet<long> active = [];
        private byte offsetSize, refSize;
        private long objectCount, topObject, offsetTable;

        public PlValue ParseDocument()
        {
            if (buffer.Length < 8 + 32) throw new InvalidDataException("bplist truncated");
            var trailer = buffer.Length - 32;
            if (buffer[trailer] != 0 || buffer[trailer + 1] != 0 || buffer[trailer + 2] != 0 || buffer[trailer + 3] != 0 ||
                buffer[trailer + 4] != 0 || buffer[trailer + 5] != 0) throw new InvalidDataException("bplist trailer invalid");
            offsetSize = buffer[trailer + 6];
            refSize = buffer[trailer + 7];
            if (offsetSize is < 1 or > 8 || refSize is < 1 or > 8) throw new InvalidDataException("bplist trailer widths invalid");
            objectCount = ReadUnsigned(trailer + 8, 8);
            topObject = ReadUnsigned(trailer + 16, 8);
            offsetTable = ReadUnsigned(trailer + 24, 8);
            if (objectCount is < 1 or > 1_000_000 || topObject >= objectCount ||
                offsetTable < 8 || offsetTable + objectCount * offsetSize > trailer)
                throw new InvalidDataException("bplist offsets invalid");
            return ParseObject(topObject);
        }

        private long ObjectOffset(long index) => ReadUnsigned(offsetTable + index * offsetSize, offsetSize);

        private long ReadUnsigned(long position, int width)
        {
            if (position < 0 || width is < 1 or > 8 || position + width > buffer.Length) throw new InvalidDataException("bplist read out of range");
            ulong value = 0;
            for (var i = 0; i < width; i++) value = (value << 8) | buffer[position + i];
            return (long)value;
        }

        private PlValue ParseObject(long index)
        {
            if (index < 0 || index >= objectCount) throw new InvalidDataException("bplist object index invalid");
            if (memo.TryGetValue(index, out var cached)) return cached;
            if (!active.Add(index)) throw new InvalidDataException("bplist cycle");
            try
            {
                var position = ObjectOffset(index);
                if (position < 8 || position >= buffer.Length) throw new InvalidDataException("bplist object offset invalid");
                var marker = buffer[position++];
                var high = marker >> 4;
                var low = marker & 0xF;
                PlValue value = high switch
                {
                    0x0 => low switch
                    {
                        0x0 => PlNull.Instance,
                        0x8 => new PlBool(false),
                        0x9 => new PlBool(true),
                        _ => PlNull.Instance
                    },
                    0x1 => new PlInt(ReadSigned(ref position, 1 << low)),
                    0x2 => new PlReal(low == 2 ? BitConverter.Int32BitsToSingle((int)ReadUnsigned(position, 4)) : BitConverter.Int64BitsToDouble(ReadUnsigned(position, 8))),
                    0x3 => new PlString(new DateTime(2001, 1, 1, 0, 0, 0, DateTimeKind.Utc)
                        .AddSeconds(BitConverter.Int64BitsToDouble(ReadUnsigned(position, 8))).ToString("O", CultureInfo.InvariantCulture)),
                    0x4 => ReadData(ref position, low),
                    0x5 => ReadAscii(ref position, low),
                    0x6 => ReadUtf16(ref position, low),
                    0x8 => new PlInt(ReadUnsigned(position, low + 1)),
                    0xA => ReadArray(ref position, low),
                    0xD => ReadDict(ref position, low),
                    _ => throw new InvalidDataException("bplist object type unsupported")
                };
                memo[index] = value;
                return value;
            }
            finally { active.Remove(index); }
        }

        private long ReadSigned(ref long position, int width)
        {
            var unsigned = (ulong)ReadUnsigned(position, width);
            position += width;
            var shift = 64 - width * 8;
            return (long)(unsigned << shift) >> shift;
        }

        private long ReadCount(ref long position, int low)
        {
            if (low != 0xF) return low;
            var marker = buffer[position++];
            if (marker >> 4 != 0x1) throw new InvalidDataException("bplist count invalid");
            var width = 1 << (marker & 0xF);
            var count = ReadUnsigned(position, width);
            position += width;
            if (count < 0 || count > 4 * 1024 * 1024) throw new InvalidDataException("bplist count out of range");
            return count;
        }

        private PlValue ReadData(ref long position, int low)
        {
            var count = ReadCount(ref position, low);
            if (position + count > buffer.Length) throw new InvalidDataException("bplist data truncated");
            var value = buffer.AsSpan((int)position, (int)count).ToArray();
            position += count;
            return new PlData(value);
        }

        private PlValue ReadAscii(ref long position, int low)
        {
            var count = ReadCount(ref position, low);
            if (position + count > buffer.Length) throw new InvalidDataException("bplist string truncated");
            var value = Encoding.ASCII.GetString(buffer, (int)position, (int)count);
            position += count;
            return new PlString(value);
        }

        private PlValue ReadUtf16(ref long position, int low)
        {
            var count = ReadCount(ref position, low);
            if (position + count * 2 > buffer.Length) throw new InvalidDataException("bplist utf16 truncated");
            var value = Encoding.BigEndianUnicode.GetString(buffer, (int)position, (int)count * 2);
            position += count * 2;
            return new PlString(value);
        }

        private PlValue ReadArray(ref long position, int low)
        {
            var count = ReadCount(ref position, low);
            var array = new PlArray();
            for (var i = 0; i < count; i++)
            {
                var reference = ReadUnsigned(position, refSize);
                position += refSize;
                array.Items.Add(ParseObject(reference));
            }
            return array;
        }

        private PlValue ReadDict(ref long position, int low)
        {
            var count = ReadCount(ref position, low);
            var keys = new long[count];
            for (var i = 0; i < count; i++)
            {
                keys[i] = ReadUnsigned(position, refSize);
                position += refSize;
            }
            var dict = new PlDict();
            for (var i = 0; i < count; i++)
            {
                var valueReference = ReadUnsigned(position, refSize);
                position += refSize;
                if (ParseObject(keys[i]) is not PlString key) throw new InvalidDataException("bplist dict key invalid");
                dict.Add(key.Value, ParseObject(valueReference));
            }
            return dict;
        }
    }
}
