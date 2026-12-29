using System.Security.Cryptography;
using Nearby.Sample;
using Xunit;

namespace AgredoApplication.Nearby.Tests;

public sealed class FileTransferTests : IAsyncLifetime
{
    private readonly string folder = Path.Combine(Path.GetTempPath(), $"nearby-{Guid.NewGuid():N}");
    private readonly NearbyService from;
    private readonly NearbyService to;
    private readonly TaskCompletionSource<IReadOnlyList<string>> received = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool isWanted = true;

    public FileTransferTests()
    {
        var network = new FakeNetwork();
        from = new NearbyService(new NearbyOptions { ServiceType = "_test._tcp", DeviceName = "From" }, new MemoryStore(), network.Join());
        to = new NearbyService(new NearbyOptions { ServiceType = "_test._tcp", DeviceName = "To" }, new MemoryStore(), network.Join());
    }

    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        await from.StartAsync(Cancellation);
        await to.StartAsync(Cancellation);
        to.PairingRequested = (_, _) => Task.FromResult(true);
        to.Connected = async (connection, cancellation) =>
        {
            try
            {
                var offer = await connection.ReceiveAsync(cancellation);
                received.SetResult(await FileTransfer.ReceiveAsync(connection, offer!, folder, _ => Task.FromResult(isWanted), null, cancellation));
            }
            catch (Exception exception)
            {
                received.SetException(exception);
            }
        };
        await from.PairAsync(from.Devices[0], (_, _) => Task.FromResult(true), Cancellation);
    }

    public async ValueTask DisposeAsync()
    {
        await from.DisposeAsync();
        await to.DisposeAsync();
        if (Directory.Exists(folder))
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public async Task Files_arrive_unchanged_also_with_the_same_name_or_empty()
    {
        var large = RandomNumberGenerator.GetBytes(3_000_000);
        double last = 0;
        await using var connection = await from.ConnectAsync(from.Devices[0], Cancellation);
        var isSent = await FileTransfer.SendAsync(connection, [("Foto ü.jpg", new MemoryStream(large)), ("a.txt", new MemoryStream("one"u8.ToArray())), ("a.txt", new MemoryStream())], share => last = share, Cancellation);

        Assert.True(isSent);
        Assert.Equal(1, last);
        var paths = await received.Task;
        Assert.Equal(["Foto ü.jpg", "a.txt", "a (2).txt"], paths.Select(Path.GetFileName));
        Assert.Equal(large, await File.ReadAllBytesAsync(paths[0], Cancellation));
        Assert.Equal("one", await File.ReadAllTextAsync(paths[1], Cancellation));
        Assert.Empty(await File.ReadAllBytesAsync(paths[2], Cancellation));
    }

    [Fact]
    public async Task Nothing_is_sent_when_the_other_side_says_no()
    {
        isWanted = false;
        await using var connection = await from.ConnectAsync(from.Devices[0], Cancellation);
        var content = new MemoryStream(new byte[1000]);
        Assert.False(await FileTransfer.SendAsync(connection, [("a.txt", content)], null, Cancellation));
        Assert.Equal(0, content.Position);
        Assert.Empty(await received.Task);
        Assert.False(Directory.Exists(folder));
    }

    [Fact]
    public async Task Half_a_file_does_not_stay()
    {
        await using (var connection = await from.ConnectAsync(from.Devices[0], Cancellation))
        {
            await Assert.ThrowsAnyAsync<Exception>(() => FileTransfer.SendAsync(connection, [("a.bin", new BreakingStream(5_000_000))], null, Cancellation));
        }

        await Assert.ThrowsAnyAsync<Exception>(() => received.Task);
        Assert.Empty(Directory.GetFiles(folder));
    }

    [Theory]
    [InlineData("photo.jpg", "photo.jpg")]
    [InlineData("../../etc/passwd", ".._.._etc_passwd")]
    [InlineData(@"C:\Windows\x.dll", "C__Windows_x.dll")]
    [InlineData("..", "file")]
    [InlineData("", "file")]
    [InlineData("name. ", "name")]
    [InlineData("con.txt", "_con.txt")]
    [InlineData("COM1", "_COM1")]
    [InlineData("a\u0000b?.txt", "a_b_.txt")]
    public void Names_from_outside_stay_in_the_folder(string name, string expected) => Assert.Equal(expected, FileTransfer.SafeName(name));

    [Fact]
    public void Long_names_keep_their_extension()
    {
        var name = FileTransfer.SafeName(new string('x', 400) + ".jpeg");
        Assert.Equal(120, name.Length);
        Assert.EndsWith(".jpeg", name);
    }

    private sealed class BreakingStream(int length) : MemoryStream(new byte[length])
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            Position > Length / 2 ? throw new IOException("The card was removed.") : base.ReadAsync(buffer, cancellationToken);
    }
}
