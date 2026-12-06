using System.Buffers.Binary;
using System.Text;

namespace WinUIAppKit.EspHome;

/// <summary>
/// Writes the protobuf wire format for the handful of ESPHome API messages this app sends. Hand-written rather than
/// generated: the messages are small, their field numbers are fixed by the protocol, and it keeps protobuf code
/// generation out of the Windows build and the Linux test harness. Defaults (0, false, empty) are left out, as proto3 does.
/// </summary>
internal sealed class ProtoWriter
{
    const int WireVarint = 0, WireLengthDelimited = 2, WireFixed32 = 5;

    readonly MemoryStream _buffer = new();

    /// <summary>A uint32, enum or bool field (varint). Zero is omitted.</summary>
    public ProtoWriter UInt(int field, ulong value)
    {
        if (value != 0)
        {
            Tag(field, WireVarint);
            Varint(value);
        }

        return this;
    }

    /// <summary>A bool field. False is omitted.</summary>
    public ProtoWriter Bool(int field, bool value) => UInt(field, value ? 1UL : 0UL);

    /// <summary>A fixed32 field (entity keys). Always written: a zero key is still a key.</summary>
    public ProtoWriter Fixed32(int field, uint value)
    {
        Tag(field, WireFixed32);
        Span<byte> bytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes, value);
        _buffer.Write(bytes);
        return this;
    }

    /// <summary>A float field (fixed32 wire type). Zero is omitted, as proto3 does.</summary>
    public ProtoWriter Float(int field, float value)
    {
        if (value != 0)
        {
            Fixed32(field, BitConverter.SingleToUInt32Bits(value));
        }

        return this;
    }

    /// <summary>A string field, UTF-8. Empty is omitted.</summary>
    public ProtoWriter String(int field, string? value)
    {
        if (!string.IsNullOrEmpty(value))
        {
            var bytes = Encoding.UTF8.GetBytes(value);
            Tag(field, WireLengthDelimited);
            Varint((ulong)bytes.Length);
            _buffer.Write(bytes);
        }

        return this;
    }

    /// <summary>A repeated string field: one entry per value, empty strings included (they are list items).</summary>
    public ProtoWriter Strings(int field, IEnumerable<string> values)
    {
        foreach (var value in values)
        {
            var bytes = Encoding.UTF8.GetBytes(value);
            Tag(field, WireLengthDelimited);
            Varint((ulong)bytes.Length);
            _buffer.Write(bytes);
        }

        return this;
    }

    public byte[] ToArray() => _buffer.ToArray();

    void Tag(int field, int wireType) => Varint(((ulong)field << 3) | (uint)wireType);

    void Varint(ulong value)
    {
        while (value >= 0x80)
        {
            _buffer.WriteByte((byte)(value | 0x80));
            value >>= 7;
        }

        _buffer.WriteByte((byte)value);
    }
}

/// <summary>
/// Reads the fields of a received protobuf message into a lookup by field number (last value wins, as protobuf
/// specifies for singular fields). Unknown fields are kept and simply never asked for, so newer clients that send
/// extra fields still work. Malformed input throws <see cref="InvalidDataException"/>.
/// </summary>
internal sealed class ProtoFields
{
    readonly Dictionary<int, ulong> _numbers = new();
    readonly Dictionary<int, byte[]> _bytes = new();

    public static ProtoFields Parse(ReadOnlySpan<byte> payload)
    {
        var fields = new ProtoFields();
        int position = 0;
        while (position < payload.Length)
        {
            ulong tag = ReadVarint(payload, ref position);
            int field = (int)(tag >> 3);
            int wireType = (int)(tag & 7);
            switch (wireType)
            {
                case 0:
                    fields._numbers[field] = ReadVarint(payload, ref position);
                    break;
                case 1:
                    Need(payload, position, 8);
                    fields._numbers[field] = BinaryPrimitives.ReadUInt64LittleEndian(payload[position..]);
                    position += 8;
                    break;
                case 2:
                    ulong length = ReadVarint(payload, ref position);
                    if (length > int.MaxValue)
                    {
                        throw new InvalidDataException("Protobuf field is too long.");
                    }

                    Need(payload, position, (int)length);
                    fields._bytes[field] = payload.Slice(position, (int)length).ToArray();
                    position += (int)length;
                    break;
                case 5:
                    Need(payload, position, 4);
                    fields._numbers[field] = BinaryPrimitives.ReadUInt32LittleEndian(payload[position..]);
                    position += 4;
                    break;
                default:
                    throw new InvalidDataException($"Unsupported protobuf wire type {wireType}.");
            }
        }

        return fields;
    }

    public ulong Number(int field) => _numbers.TryGetValue(field, out var value) ? value : 0;

    public bool Bool(int field) => Number(field) != 0;

    public uint Fixed32(int field) => (uint)Number(field);

    /// <summary>A float field (sent as fixed32); 0 when absent.</summary>
    public float Float(int field) => BitConverter.UInt32BitsToSingle((uint)Number(field));

    public string String(int field) => _bytes.TryGetValue(field, out var value) ? Encoding.UTF8.GetString(value) : "";

    static ulong ReadVarint(ReadOnlySpan<byte> payload, ref int position)
    {
        ulong result = 0;
        for (int shift = 0; shift < 64; shift += 7)
        {
            Need(payload, position, 1);
            byte b = payload[position++];
            result |= (ulong)(b & 0x7F) << shift;
            if (b < 0x80)
            {
                return result;
            }
        }

        throw new InvalidDataException("Protobuf varint is too long.");
    }

    static void Need(ReadOnlySpan<byte> payload, int position, int count)
    {
        if (count < 0 || position + count > payload.Length)
        {
            throw new InvalidDataException("Protobuf message ends in the middle of a field.");
        }
    }
}
