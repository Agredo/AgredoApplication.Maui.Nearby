[assembly: Android.App.UsesPermission(Android.Manifest.Permission.Internet)]
[assembly: Android.App.UsesPermission(AgredoApplication.Maui.Nearby.LocalNetworkPermission.Name)]

namespace AgredoApplication.Maui.Nearby;

/// <summary>Android 17 asks the user before an app may talk to devices in the same network.</summary>
internal sealed class LocalNetworkPermission : Permissions.BasePlatformPermission
{
    public const string Name = "android.permission.ACCESS_LOCAL_NETWORK";

    private const int FirstVersion = 37;

    public override (string androidPermission, bool isRuntime)[] RequiredPermissions =>
        OperatingSystem.IsAndroidVersionAtLeast(FirstVersion) && Android.App.Application.Context.ApplicationInfo is { } app && (int)app.TargetSdkVersion >= FirstVersion
            ? [(Name, true)]
            : [];

    public static async Task<bool> RequestAsync() =>
        await MainThread.InvokeOnMainThreadAsync(Permissions.RequestAsync<LocalNetworkPermission>).ConfigureAwait(false) == PermissionStatus.Granted;
}
