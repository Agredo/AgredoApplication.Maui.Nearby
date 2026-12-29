using System.Text;

namespace AgredoApplication.Nearby.Discovery;

/// <summary>The TXT record of DNS-SD: one byte with the length, then <c>key=value</c>.</summary>
internal static class TextRecord
{
    public static byte[] Write(IReadOnlyDictionary<string, string> text)
    {
        var result = new List<byte>();
        foreach (var (key, value) in text)
        {
            var entry = Encoding.UTF8.GetBytes($"{key}={value}");
            if (entry.Length > byte.MaxValue)
            {
                throw new ArgumentException($"'{key}' is too long for a TXT record.");
            }

            result.Add((byte)entry.Length);
            result.AddRange(entry);
        }

        return [.. result];
    }

    public static Dictionary<string, string> Read(ReadOnlySpan<byte> record)
    {
        var result = new Dictionary<string, string>();
        while (record.Length > 0 && record[0] < record.Length)
        {
            var entry = record.Slice(1, record[0]);
            record = record[(1 + entry.Length)..];
            var separator = entry.IndexOf((byte)'=');
            if (separator > 0)
            {
                result.TryAdd(Encoding.UTF8.GetString(entry[..separator]), Encoding.UTF8.GetString(entry[(separator + 1)..]));
            }
        }

        return result;
    }
}
