using AgredoApplication.Nearby;

namespace AgredoApplication.Maui.Nearby;

/// <summary>Uses the keychain, the Android keystore or the data protection of Windows.</summary>
internal sealed class SecureNearbyStore : INearbyStore
{
    private const string Key = "AgredoApplication.Nearby";

    public async Task<string?> ReadAsync()
    {
        try
        {
            return await SecureStorage.Default.GetAsync(Key).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            // Happens after a backup was restored on another phone: the text is there, but the key for it is not.
            System.Diagnostics.Trace.TraceWarning($"Nearby starts with a new identity: {exception.Message}");
            SecureStorage.Default.Remove(Key);
            return null;
        }
    }

    public Task WriteAsync(string content) => SecureStorage.Default.SetAsync(Key, content);
}
