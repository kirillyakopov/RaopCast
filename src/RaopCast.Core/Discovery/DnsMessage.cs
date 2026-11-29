using System.Buffers.Binary;
using System.Net;
using System.Text;

namespace RaopCast.Core.Discovery;

public enum DnsType : ushort
{
    A = 1,
    PTR = 12,
    TXT = 16,
    AAAA = 28,
    SRV = 33,
    NSEC = 47,
    ANY = 255,
}

/// <summary>A parsed DNS resource record (only the types needed for DNS-SD are decoded).</summary>
public sealed class DnsRecord
{
    public required string Name { get; init; }
    public required DnsType Type { get; init; }
    public required uint Ttl { get; init; }

    /// <summary>PTR target or SRV target host name.</summary>
    public string? Target { get; init; }

    public ushort Port { get; init; }
    public IPAddress? Address { get; init; }
    public IReadOnlyList<string>? TxtStrings { get; init; }

    public override string ToString() => Type switch
    {
        DnsType.PTR => $"{Name} PTR {Target}",
        DnsType.SRV => $"{Name} SRV {Target}:{Port}",
        DnsType.A or DnsType.AAAA => $"{Name} {Type} {Address}",
        DnsType.TXT => $"{Name} TXT [{string.Join(", ", TxtStrings ?? [])}]",
        _ => $"{Name} {Type}",
    };
}

/// <summary>Builds mDNS queries and parses responses (RFC 1035 wire format, RFC 6762 extensions).</summary>
public static class DnsMessage
{
    public static byte[] BuildQuery(IEnumerable<(string Name, DnsType Type)> questions, ushort id = 0)
    {
        var list = questions.ToList();
        var buf = new List<byte>(512);
        WriteUInt16(buf, id);
        WriteUInt16(buf, 0); // flags: standard query
        WriteUInt16(buf, (ushort)list.Count);
        WriteUInt16(buf, 0);
        WriteUInt16(buf, 0);
        WriteUInt16(buf, 0);
        foreach (var (name, type) in list)
        {
            WriteName(buf, name);
            WriteUInt16(buf, (ushort)type);
            WriteUInt16(buf, 1); // class IN
        }
        return buf.ToArray();
    }

    /// <summary>Parses all answer, authority and additional records of a response. Returns an empty list on malformed input.</summary>
    public static List<DnsRecord> ParseRecords(ReadOnlySpan<byte> data)
    {
        var records = new List<DnsRecord>();
        if (data.Length < 12)
            return records;

        ushort flags = BinaryPrimitives.ReadUInt16BigEndian(data[2..]);
        if ((flags & 0x8000) == 0)
            return records; // not a response

        int qd = BinaryPrimitives.ReadUInt16BigEndian(data[4..]);
        int total = BinaryPrimitives.ReadUInt16BigEndian(data[6..])
                    + BinaryPrimitives.ReadUInt16BigEndian(data[8..])
                    + BinaryPrimitives.ReadUInt16BigEndian(data[10..]);
        int pos = 12;
        try
        {
            for (int i = 0; i < qd; i++)
            {
                ReadName(data, ref pos);
                pos += 4;
            }

            for (int i = 0; i < total; i++)
            {
                string name = ReadName(data, ref pos);
                var type = (DnsType)BinaryPrimitives.ReadUInt16BigEndian(data[pos..]);
                uint ttl = BinaryPrimitives.ReadUInt32BigEndian(data[(pos + 4)..]);
                int rdLength = BinaryPrimitives.ReadUInt16BigEndian(data[(pos + 8)..]);
                pos += 10;
                int rdStart = pos;
                if (rdStart + rdLength > data.Length)
                    break;
                var rdata = data.Slice(rdStart, rdLength);

                DnsRecord? record = type switch
                {
                    DnsType.PTR => new DnsRecord { Name = name, Type = type, Ttl = ttl, Target = ReadNameAt(data, rdStart) },
                    DnsType.SRV when rdLength >= 7 => new DnsRecord
                    {
                        Name = name, Type = type, Ttl = ttl,
                        Port = BinaryPrimitives.ReadUInt16BigEndian(rdata[4..]),
                        Target = ReadNameAt(data, rdStart + 6),
                    },
                    DnsType.A when rdLength == 4 => new DnsRecord { Name = name, Type = type, Ttl = ttl, Address = new IPAddress(rdata) },
                    DnsType.AAAA when rdLength == 16 => new DnsRecord { Name = name, Type = type, Ttl = ttl, Address = new IPAddress(rdata) },
                    DnsType.TXT => new DnsRecord { Name = name, Type = type, Ttl = ttl, TxtStrings = ParseTxt(rdata) },
                    _ => null,
                };
                if (record != null)
                    records.Add(record);
                pos = rdStart + rdLength;
            }
        }
        catch (Exception ex) when (ex is ArgumentOutOfRangeException or IndexOutOfRangeException or FormatException)
        {
            // Truncated or malformed packet: keep whatever was parsed so far.
        }
        return records;
    }

    private static List<string> ParseTxt(ReadOnlySpan<byte> rdata)
    {
        var result = new List<string>();
        int p = 0;
        while (p < rdata.Length)
        {
            int len = rdata[p++];
            if (p + len > rdata.Length)
                break;
            if (len > 0)
                result.Add(Encoding.UTF8.GetString(rdata.Slice(p, len)));
            p += len;
        }
        return result;
    }

    private static string ReadNameAt(ReadOnlySpan<byte> data, int pos) => ReadName(data, ref pos);

    private static string ReadName(ReadOnlySpan<byte> data, ref int pos)
    {
        var sb = new StringBuilder();
        int p = pos;
        bool jumped = false;
        int hops = 0;
        while (true)
        {
            if (p >= data.Length)
                throw new FormatException("Name runs past end of packet");
            int len = data[p];
            if (len == 0)
            {
                p++;
                break;
            }
            if ((len & 0xC0) == 0xC0)
            {
                if (++hops > 32)
                    throw new FormatException("Too many compression pointers");
                int target = ((len & 0x3F) << 8) | data[p + 1];
                if (!jumped)
                    pos = p + 2;
                jumped = true;
                p = target;
                continue;
            }
            p++;
            if (p + len > data.Length)
                throw new FormatException("Label runs past end of packet");
            if (sb.Length > 0)
                sb.Append('.');
            sb.Append(Encoding.UTF8.GetString(data.Slice(p, len)));
            p += len;
        }
        if (!jumped)
            pos = p;
        return sb.ToString();
    }

    private static void WriteName(List<byte> buf, string name)
    {
        foreach (var label in SplitLabels(name))
        {
            var bytes = Encoding.UTF8.GetBytes(label);
            if (bytes.Length > 63)
                throw new ArgumentException($"DNS label too long: {label}");
            buf.Add((byte)bytes.Length);
            buf.AddRange(bytes);
        }
        buf.Add(0);
    }

    /// <summary>
    /// Splits a DNS-SD name into labels. Instance names may contain dots, so a leading instance label
    /// is recognised as everything before "._service._proto.domain".
    /// </summary>
    private static IEnumerable<string> SplitLabels(string name)
    {
        int svc = name.IndexOf("._", StringComparison.Ordinal);
        if (svc > 0)
        {
            yield return name[..svc];
            name = name[(svc + 1)..];
        }
        foreach (var part in name.Split('.', StringSplitOptions.RemoveEmptyEntries))
            yield return part;
    }

    private static void WriteUInt16(List<byte> buf, ushort v)
    {
        buf.Add((byte)(v >> 8));
        buf.Add((byte)v);
    }
}
