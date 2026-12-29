namespace AgredoApplication.Nearby;

/// <summary>
/// Keeps the identity in a file that only the user of the computer can read, the way SSH does with its keys. A
/// keychain is safer: use this only where there is none.
/// </summary>
public sealed class FileNearbyStore(string path) : INearbyStore
{
    private const UnixFileMode OnlyOwner = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    public async Task<string?> ReadAsync() =>
        File.Exists(path) ? await File.ReadAllTextAsync(path).ConfigureAwait(false) : null;

    public async Task WriteAsync(string content)
    {
        var folder = Path.GetDirectoryName(Path.GetFullPath(path))!;
        var options = new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write };
        if (OperatingSystem.IsWindows())
        {
            // The folders of a user are closed to others already.
            Directory.CreateDirectory(folder);
        }
        else
        {
            Directory.CreateDirectory(folder, OnlyOwner | UnixFileMode.UserExecute);
            options.UnixCreateMode = OnlyOwner;
        }

        // First next to it, then in its place: an app that ends in between must not lose all pairings.
        var next = $"{path}.new";
        File.Delete(next);
        await using (var writer = new StreamWriter(next, options))
        {
            await writer.WriteAsync(content).ConfigureAwait(false);
        }

        File.Move(next, path, overwrite: true);
    }

    public void Delete()
    {
        if (File.Exists(path))
        {
            File.Delete(path);
        }
    }
}
