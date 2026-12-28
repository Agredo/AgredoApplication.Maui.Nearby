using AgredoApplication.Nearby;

namespace AgredoApplication.Maui.Nearby;

/// <summary>
/// Uses the keychain, the Android keystore or the data protection of Windows. macOS and the iOS simulator only open
/// the keychain for apps that are signed for it. Without that, which is normal during development, a file has to do.
/// </summary>
internal sealed class SecureNearbyStore : INearbyStore
{
    private const string Key = "AgredoApplication.Nearby";

    public async Task<string?> ReadAsync()
    {
        string? content = null;
        try
        {
            content = await SecureStorage.Default.GetAsync(Key).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            // Happens after a backup was restored on another phone: the text is there, but the key for it is not.
            System.Diagnostics.Trace.TraceWarning($"Nearby cannot read its identity: {exception.Message}");
            SecureStorage.Default.Remove(Key);
        }

#if IOS || MACCATALYST
        // A closed keychain does not report an error here, it just seems to be empty.
        if (content is null && MayUseFile)
        {
            content = await CreateFile().ReadAsync().ConfigureAwait(false);
        }
#endif
        return content;
    }

    public async Task WriteAsync(string content)
    {
#if IOS || MACCATALYST
        try
        {
            await SecureStorage.Default.SetAsync(Key, content).ConfigureAwait(false);
        }
        catch (Exception exception) when (MayUseFile && exception.Message.Contains(nameof(Security.SecStatusCode.MissingEntitlement), StringComparison.Ordinal))
        {
            System.Diagnostics.Trace.TraceWarning("Nearby: the app is not signed for the keychain, so the identity goes to a file.");
            await CreateFile().WriteAsync(content).ConfigureAwait(false);
            return;
        }

        if (MayUseFile)
        {
            // Signed by now. The secret must not stay in the file.
            CreateFile().Delete();
        }
#else
        await SecureStorage.Default.SetAsync(Key, content).ConfigureAwait(false);
#endif
    }

#if IOS || MACCATALYST
    // Never on a real iPhone: every app there is signed, and an error means something else.
    private static bool MayUseFile => OperatingSystem.IsMacCatalyst() || DeviceInfo.Current.DeviceType == DeviceType.Virtual;

    // Outside of the sandbox all Mac apps share this folder, hence the name of the app.
    private static FileNearbyStore CreateFile() =>
        new(Path.Combine(FileSystem.Current.AppDataDirectory, "Application Support", AppInfo.Current.PackageName, "nearby.json"));
#endif
}
