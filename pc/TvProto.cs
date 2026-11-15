using System.IO;
using System.Text;

// Google TV kumandasının konuştuğu protobuf iletileri için en küçük yazıcı ve okuyucu (bkz. tv/TASARIM.md). Sadece
// kullanılan alan türleri var: sayılar (varint) ve uzunluklu alanlar (iç ileti, bayt, yazı). Her ileti ağda başına
// uzunluğu (varint) yazılarak gider.
sealed class ProtoWriter
{
    readonly MemoryStream _buffer = new();

    public ProtoWriter Number(int field, long value)
    {
        WriteVarint(_buffer, (ulong)(field << 3));
        WriteVarint(_buffer, (ulong)value);
        return this;
    }

    public ProtoWriter Bytes(int field, ReadOnlySpan<byte> value)
    {
        WriteVarint(_buffer, (ulong)((field << 3) | 2));
        WriteVarint(_buffer, (ulong)value.Length);
        _buffer.Write(value);
        return this;
    }

    public ProtoWriter Text(int field, string value) => Bytes(field, Encoding.UTF8.GetBytes(value));

    public ProtoWriter Message(int field, ProtoWriter inner) => Bytes(field, inner.ToArray());

    public byte[] ToArray() => _buffer.ToArray();

    static void WriteVarint(Stream output, ulong value)
    {
        while (value >= 0x80)
        {
            output.WriteByte((byte)(value | 0x80));
            value >>= 7;
        }
        output.WriteByte((byte)value);
    }

    // Uzunluğu başına yazılmış ileti: [varint uzunluk][ileti].
    public static byte[] Framed(byte[] message)
    {
        using var output = new MemoryStream(message.Length + 5);
        WriteVarint(output, (ulong)message.Length);
        output.Write(message);
        return output.ToArray();
    }
}

// Gelen ileti. Bilinmeyen alanlar okunur ve atlanır; aynı alan birden çok gelirse ilki kullanılır.
sealed class ProtoMessage
{
    readonly List<(int Field, ulong Number, byte[]? Bytes)> _fields = [];

    public static ProtoMessage Parse(ReadOnlySpan<byte> data)
    {
        var message = new ProtoMessage();
        var position = 0;
        while (position < data.Length)
        {
            var key = ReadVarint(data, ref position);
            var field = (int)(key >> 3);
            switch ((int)(key & 7))
            {
                case 0:
                    message._fields.Add((field, ReadVarint(data, ref position), null));
                    break;
                case 1:
                    position += 8;
                    break;
                case 2:
                    var length = (int)ReadVarint(data, ref position);
                    if (length < 0 || position + length > data.Length)
                        throw new InvalidDataException("Bozuk ileti");
                    message._fields.Add((field, 0, data.Slice(position, length).ToArray()));
                    position += length;
                    break;
                case 5:
                    position += 4;
                    break;
                default:
                    throw new InvalidDataException("Bozuk ileti");
            }
        }
        if (position > data.Length)
            throw new InvalidDataException("Bozuk ileti");
        return message;
    }

    public bool Has(int field) => _fields.Exists(item => item.Field == field);

    public long Number(int field, long fallback = 0)
    {
        foreach (var item in _fields)
            if (item.Field == field && item.Bytes == null)
                return (long)item.Number;
        return fallback;
    }

    public byte[]? Bytes(int field)
    {
        foreach (var item in _fields)
            if (item.Field == field && item.Bytes != null)
                return item.Bytes;
        return null;
    }

    public string Text(int field) => Bytes(field) is { } bytes ? Encoding.UTF8.GetString(bytes) : "";

    // İç ileti. Alan hiç yoksa null; boş iç ileti (sıfır uzunluk) boş bir ileti olarak döner.
    public ProtoMessage? Message(int field) => Bytes(field) is { } bytes ? Parse(bytes) : null;

    static ulong ReadVarint(ReadOnlySpan<byte> data, ref int position)
    {
        ulong value = 0;
        for (var shift = 0; shift < 64; shift += 7)
        {
            if (position >= data.Length)
                throw new InvalidDataException("Bozuk ileti");
            var b = data[position++];
            value |= (ulong)(b & 0x7F) << shift;
            if (b < 0x80)
                return value;
        }
        throw new InvalidDataException("Bozuk ileti");
    }

    // Akıştan bir ileti okur. Uzunluk tek tek baytlarla okunur; TLS akışı zaten arabellekli.
    public static async Task<ProtoMessage> ReadAsync(Stream stream, CancellationToken cancel)
    {
        const int MaxLength = 1 << 20;
        var one = new byte[1];
        var length = 0;
        for (var shift = 0; ; shift += 7)
        {
            if (shift > 28)
                throw new InvalidDataException("Bozuk ileti");
            await stream.ReadExactlyAsync(one, cancel);
            length |= (one[0] & 0x7F) << shift;
            if (one[0] < 0x80)
                break;
        }
        if (length is < 0 or > MaxLength)
            throw new InvalidDataException("Bozuk ileti");
        var body = new byte[length];
        await stream.ReadExactlyAsync(body, cancel);
        return Parse(body);
    }
}
