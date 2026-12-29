using Xunit;

namespace AgredoApplication.Nearby.Tests;

public sealed class FileStoreTests : IDisposable
{
    private readonly string folder = Directory.CreateTempSubdirectory("nearby").FullName;

    private string FilePath => Path.Combine(folder, "new folder", "nearby.json");

    public void Dispose() => Directory.Delete(folder, recursive: true);

    [Fact]
    public async Task A_device_stays_the_same_after_a_restart()
    {
        Assert.Null(await new FileNearbyStore(FilePath).ReadAsync());
        using var first = await Identity.LoadAsync(new FileNearbyStore(FilePath));
        using var second = await Identity.LoadAsync(new FileNearbyStore(FilePath));
        Assert.Equal(first.State.DeviceId, second.State.DeviceId);
        Assert.Equal(first.Fingerprint, second.Fingerprint);
    }

    [Fact]
    public async Task The_file_is_replaced_and_only_for_its_owner()
    {
        var store = new FileNearbyStore(FilePath);
        await store.WriteAsync("a long first text");
        await store.WriteAsync("short");
        Assert.Equal("short", await store.ReadAsync());
        Assert.Single(Directory.GetFiles(Path.GetDirectoryName(FilePath)!));
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(FilePath));
        }

        store.Delete();
        store.Delete();
        Assert.Null(await store.ReadAsync());
    }
}
