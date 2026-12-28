# AgredoApplication.Maui.Nearby

**English** · [Deutsch](https://github.com/Agredo/AgredoApplication.Maui.Nearby/blob/main/README.de.md)

Finds other devices with the same app in the same network, pairs with them and exchanges data over an encrypted connection. For Android, iOS, macOS and Windows, with .NET MAUI. No server, no account.

What the devices tell each other is up to the app. The library knows nothing about databases, merging or conflicts.

> Preview. Tested automatically on Windows and macOS, and by hand between an iPad and Windows. Android compiles, but has not been tested on a device yet.

| Step | How |
|---|---|
| **Find** | Bonjour (mDNS and DNS-SD) through the service of the operating system. iOS needs no multicast entitlement for that. |
| **Pair** | Once. Both people compare a six-digit number, or one device shows an invitation as a QR code. |
| **Connect** | TLS. Each device only accepts the exact certificate it met when pairing, and the connecting device proves that it knows the shared key. |

## Setup

```csharp
builder.UseAgredoNearby("_myapp._tcp"); // Lower case, at most 15 characters. Only the same type finds each other.
```

**iOS and macOS**, in `Info.plist`:

```xml
<key>NSLocalNetworkUsageDescription</key>
<string>Finds your other devices to exchange data with them.</string>
<key>NSBonjourServices</key>
<array>
    <string>_myapp._tcp</string>
</array>
```

A Mac app in the sandbox also needs `com.apple.security.network.client` and `com.apple.security.network.server` in its entitlements.

The secret key of the device belongs in the keychain. macOS only opens it for apps that are signed with a team and have `keychain-access-groups` in their entitlements. Otherwise the library uses a file that only the user can read, so a Mac app also runs during development. Sign the finished app, and the key moves to the keychain with the next pairing.

**Android:** The library brings `INTERNET` and `ACCESS_LOCAL_NETWORK` along. Android 17 asks the user when `StartAsync` is called.

**Windows:** The firewall may ask on the first start. If the user declines, other devices cannot connect to this one. It can still connect to them.

## Use

```csharp
public class SyncPage(INearby nearby) : ContentPage
{
    // Not at the start of the app: the system may ask for permission.
    protected override async void OnAppearing() => await nearby.StartAsync();
    protected override async void OnDisappearing() => await nearby.StopAsync();
}

// Find
nearby.DevicesChanged += (_, _) => Show(nearby.Devices);

// Pair: both devices show the same number
nearby.PairingRequested = (request, cancellation) => AskAsync(request.DeviceName, request.Code);
var device = await nearby.PairAsync(nearby.Devices[0], (request, cancellation) => AskAsync(request.DeviceName, request.Code));

// Or with an invitation, also where the network hides devices from each other
var text = nearby.Invite().ToString();                    // Show it as a QR code
if (PairingInvitation.TryParse(scanned, out var invitation))
    device = await nearby.AcceptAsync(invitation);

// Answer
nearby.Connected = async (connection, cancellation) =>
{
    while (await connection.ReceiveAsync(cancellation) is { } message)
        await using (var file = File.Create(path))
            await message.Content.CopyToAsync(file, cancellation);
};

// Ask
await using var connection = await nearby.ConnectAsync(device);
await connection.SendAsync("backup", File.OpenRead(path), progress);
```

A message has a topic and content of any size. Both sides can send at any time. Everything that goes wrong is a `NearbyException`, and its `Error` says what the user can do about it.

The library has no user interface and no camera. For QR codes the app picks a library of its own.

View models and services in projects of their own only need `AgredoApplication.Nearby`, which does not know MAUI.

## Limits

- **Both apps have to be open.** iOS stops an app in the background. Call `StopAsync` when the window goes to the background and `StartAsync` when it comes back, as the sample does.
- **Guest networks and some routers keep devices apart.** Then nothing helps. If only the search is blocked, an invitation works.
- **An invitation is a secret.** It is valid once and for five minutes. Show it, do not send it.
- **`Devices` also tells strangers in the network** the chosen device name and a random number that stays the same.

## Sample

`samples/Nearby.Sample` is a small app to send files and texts between your own devices: choose files, the other side accepts, then save or share them. `FileTransfer.cs` shows how an app builds its own protocol on top of the library.

```
dotnet build samples/Nearby.Sample -t:Run -f net11.0-android
dotnet run --project samples/Nearby.Sample -f net11.0-windows10.0.19041.0
```

## License

[MIT](LICENSE)
