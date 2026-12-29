using AgredoApplication.Nearby;
using AgredoApplication.Nearby.Discovery;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace AgredoApplication.Maui.Nearby;

public static class NearbyExtensions
{
    /// <summary>Registers <see cref="INearby"/>. Its events and questions come on the UI thread.</summary>
    /// <param name="serviceType">The Bonjour type of the app, such as <c>_myapp._tcp</c>.</param>
    public static MauiAppBuilder UseAgredoNearby(this MauiAppBuilder builder, string serviceType, Action<NearbyOptions>? configure = null)
    {
        builder.Services.TryAddSingleton<INearbyStore, SecureNearbyStore>();
        builder.Services.AddSingleton<INearby>(provider =>
        {
            var options = new NearbyOptions
            {
                ServiceType = serviceType,
                DeviceName = DeviceInfo.Current.Name,
                Post = MainThread.BeginInvokeOnMainThread,
            };
            configure?.Invoke(options);
#if IOS || MACCATALYST
            CheckInfoPlist(options.ServiceType);
#endif
            return new NearbyService(options, provider.GetRequiredService<INearbyStore>(), CreateDiscovery());
        });
        return builder;
    }

    private static IServiceDiscovery CreateDiscovery() =>
#if ANDROID
        new AndroidDiscovery();
#else
        ServiceDiscovery.CreateDefault();
#endif

#if IOS || MACCATALYST
    // Without these entries the search just finds nothing, and nobody knows why.
    private static void CheckInfoPlist(string serviceType)
    {
        var types = Foundation.NSBundle.MainBundle.ObjectForInfoDictionary("NSBonjourServices") as Foundation.NSArray;
        var isListed = types is not null && Enumerable.Range(0, (int)types.Count).Any(index => types.GetItem<Foundation.NSString>((nuint)index)?.ToString().TrimEnd('.') == serviceType);
        if (!isListed || Foundation.NSBundle.MainBundle.ObjectForInfoDictionary("NSLocalNetworkUsageDescription") is null)
        {
            throw new InvalidOperationException(
                "Info.plist needs: <key>NSLocalNetworkUsageDescription</key><string>Why the app looks for devices</string>"
                + $"<key>NSBonjourServices</key><array><string>{serviceType}</string></array>");
        }
    }
#endif
}
