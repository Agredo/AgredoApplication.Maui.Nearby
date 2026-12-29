using System.Text.Json;
using System.Text.Json.Serialization;
using AgredoApplication.Nearby;

namespace Nearby.Sample;

/// <summary>What the other device wants to send.</summary>
public sealed record FileOffer(string Name, long Length);

[JsonSerializable(typeof(FileOffer[]))]
internal sealed partial class FileJsonContext : JsonSerializerContext;

/// <summary>
/// Sends files over a connection. First the names and sizes, then the other side decides, then the content. Shows
/// how an app builds its own little protocol from messages.
/// </summary>
public static class FileTransfer
{
    public const string Offer = "files.offer";

    private const string Accept = "files.accept";
    private const string Decline = "files.decline";
    private const string Content = "files.content";
    private const string Received = "files.received";
    private const int MaximumFiles = 1000;
    private const int MaximumNameLength = 120;
    private const int BufferBytes = 128 * 1024;

    // Not allowed on at least one system. Path.GetInvalidFileNameChars only knows the system it runs on.
    private static readonly HashSet<char> Forbidden = [.. "<>:\"/\\|?*"];

    /// <param name="files">Every stream has to know its length.</param>
    /// <param name="progress">From 0 to 1, for all files together.</param>
    /// <returns>False when the other side did not want them.</returns>
    public static async Task<bool> SendAsync(NearbyConnection connection, IReadOnlyList<(string Name, Stream Content)> files, Action<double>? progress = null, CancellationToken cancellation = default)
    {
        var offers = files.Select(file => new FileOffer(file.Name, file.Content.Length)).ToArray();
        await connection.SendAsync(Offer, JsonSerializer.SerializeToUtf8Bytes(offers, FileJsonContext.Default.FileOfferArray), cancellation);
        if (await ReceiveAsync(connection, cancellation) != Accept)
        {
            return false;
        }

        var total = Math.Max(1, offers.Sum(offer => offer.Length));
        long done = 0;
        foreach (var (_, content) in files)
        {
            var before = done;
            await connection.SendAsync(Content, content, new Relay(bytes => progress?.Invoke((double)(before + bytes) / total)), cancellation);
            done += content.Length;
        }

        // Only now is it certain that everything is on the other device.
        return await ReceiveAsync(connection, cancellation) == Received ? true : throw new InvalidDataException("The other device did not confirm the files.");
    }

    /// <summary>Answers an offer and stores the files in the folder.</summary>
    /// <returns>The paths, or an empty list when the user did not want them.</returns>
    public static async Task<IReadOnlyList<string>> ReceiveAsync(
        NearbyConnection connection, NearbyMessage offer, string folder, Func<IReadOnlyList<FileOffer>, Task<bool>> accept, Action<double>? progress = null, CancellationToken cancellation = default)
    {
        var offers = JsonSerializer.Deserialize(await offer.ReadAllAsync(cancellation: cancellation), FileJsonContext.Default.FileOfferArray) ?? [];
        if (offers.Length is 0 or > MaximumFiles || offers.Any(file => file?.Name is null || file.Length < 0))
        {
            throw new InvalidDataException("This is no list of files.");
        }

        if (!await accept(offers))
        {
            await connection.SendAsync(Decline, ReadOnlyMemory<byte>.Empty, cancellation);
            return [];
        }

        await connection.SendAsync(Accept, ReadOnlyMemory<byte>.Empty, cancellation);
        Directory.CreateDirectory(folder);
        var paths = new List<string>();
        var total = Math.Max(1, offers.Sum(file => (double)file.Length));
        long done = 0;
        try
        {
            foreach (var file in offers)
            {
                var message = await connection.ReceiveAsync(cancellation);
                if (message is null || message.Topic != Content || message.Length != file.Length)
                {
                    throw new InvalidDataException("The other device sent something else than it said.");
                }

                var path = FreePath(folder, SafeName(file.Name));
                paths.Add(path);
                await using var target = new FileStream(path, FileMode.CreateNew, FileAccess.Write);
                var buffer = new byte[BufferBytes];
                int read;
                while ((read = await message.Content.ReadAsync(buffer, cancellation)) > 0)
                {
                    await target.WriteAsync(buffer.AsMemory(0, read), cancellation);
                    done += read;
                    progress?.Invoke(done / total);
                }
            }

            await connection.SendAsync(Received, ReadOnlyMemory<byte>.Empty, cancellation);
            return paths;
        }
        catch
        {
            // Half a file looks like a whole one later.
            paths.ForEach(File.Delete);
            throw;
        }
    }

    /// <summary>The name comes from outside. It must not lead to another folder, and has to work on every system.</summary>
    public static string SafeName(string name)
    {
        var clean = new string([.. name.Select(letter => char.IsControl(letter) || Forbidden.Contains(letter) ? '_' : letter)]).Trim().TrimEnd('.', ' ');
        var extension = Path.GetExtension(clean);
        var stem = Path.GetFileNameWithoutExtension(clean);
        if (extension.Length > MaximumNameLength / 4)
        {
            (stem, extension) = (clean, string.Empty);
        }

        if (stem.Length + extension.Length > MaximumNameLength)
        {
            stem = stem[..(MaximumNameLength - extension.Length)];
        }

        // Windows treats these as devices, whatever the extension is.
        var device = stem.Split('.')[0].TrimEnd().ToUpperInvariant();
        var isDevice = device is "CON" or "PRN" or "AUX" or "NUL" || (device.Length == 4 && (device.StartsWith("COM", StringComparison.Ordinal) || device.StartsWith("LPT", StringComparison.Ordinal)) && char.IsAsciiDigit(device[^1]));
        return stem.Length == 0 ? $"file{extension}" : isDevice ? $"_{stem}{extension}" : stem + extension;
    }

    /// <summary>Counts up instead of replacing a file.</summary>
    public static string FreePath(string folder, string name)
    {
        var path = Path.Combine(folder, name);
        for (var number = 2; File.Exists(path); number++)
        {
            path = Path.Combine(folder, $"{Path.GetFileNameWithoutExtension(name)} ({number}){Path.GetExtension(name)}");
        }

        return path;
    }

    private static async Task<string?> ReceiveAsync(NearbyConnection connection, CancellationToken cancellation) =>
        (await connection.ReceiveAsync(cancellation))?.Topic;

    // Progress<T> would report through the UI thread for every single block.
    private sealed class Relay(Action<long> report) : IProgress<long>
    {
        public void Report(long value) => report(value);
    }
}
