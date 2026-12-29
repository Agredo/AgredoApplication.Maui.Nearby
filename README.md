# AgredoApplication.Maui.Nearby

**English** · [Deutsch](https://github.com/Agredo/AgredoApplication.Maui.Nearby/blob/main/README.de.md)

Finds other devices with the same app in the same network, pairs with them and exchanges data over an encrypted connection. For Android, iOS, macOS and Windows, with .NET MAUI. No server, no account, no internet.

| Step | How |
|---|---|
| **Find** | Bonjour (mDNS and DNS-SD) through the service of the operating system. iOS needs no multicast entitlement for that. |
| **Pair** | Once. Both people compare a six-digit number, or one device shows an invitation as a QR code. |
| **Connect** | Encrypted with TLS, only between paired devices, for messages and files of any size. |

What the devices tell each other is up to the app. The library knows nothing about databases, merging or conflicts.

## Setup

Requires .NET 11.

```
dotnet add package AgredoApplication.Maui.Nearby
```

```csharp
builder.UseAgredoNearby("_myapp._tcp");
```

`_myapp._tcp` is the name under which your app looks for itself: lower case letters, digits and hyphens, at most 15 characters, and only devices with the same one find each other. After that, `INearby` is available through dependency injection.

**iOS and macOS** need an explanation for the user and the same name in `Info.plist`. Without them the app stops with an error that shows what to add.

```xml
<key>NSLocalNetworkUsageDescription</key>
<string>Finds your other devices to exchange data with them.</string>
<key>NSBonjourServices</key>
<array>
    <string>_myapp._tcp</string>
</array>
```

A Mac app in the sandbox also needs `com.apple.security.network.client` and `com.apple.security.network.server` in its entitlements.

**Android** needs nothing. The package brings the permissions `INTERNET` and `ACCESS_LOCAL_NETWORK` along. From Android 17 on, the user is asked when `StartAsync` is called.

**Windows** needs nothing. The firewall may ask on the first start. If the user declines, other devices cannot connect to this one, but it can still connect to them.

View models and services in projects of their own only need the package `AgredoApplication.Nearby`, which does not know MAUI.

## Find devices

```csharp
public partial class DevicesPage : ContentPage
{
    private readonly INearby nearby;

    public DevicesPage(INearby nearby)
    {
        InitializeComponent();
        this.nearby = nearby;
        nearby.DevicesChanged += (_, _) => DeviceList.ItemsSource = nearby.Devices;
    }

    protected override async void OnAppearing()
    {
        base.OnAppearing();
        await nearby.StartAsync();
    }
}
```

`StartAsync` makes the device visible and searches. Call it where the user expects it and not at the start of the app, because the system may ask for permission.

Every `NearbyDevice` has a `Name`, an `Id` that stays the same, and `IsPaired`. If the search does not work, `DiscoveryError` says why.

## Pair

Both devices show the same number, and both people confirm it. One side asks:

```csharp
var device = await nearby.PairAsync(nearby.Devices[0], AskAsync);
```

The other side answers. Without a handler, all requests are refused.

```csharp
nearby.PairingRequested = AskAsync;

Task<bool> AskAsync(PairingRequest request, CancellationToken cancellation) =>
    DisplayAlertAsync($"Pair with {request.DeviceName}?", $"Does the other device also show {request.Code}?", "Yes", "No").WaitAsync(cancellation);
```

**With an invitation** nobody has to compare anything. It also works where the network does not let devices find each other, because it contains the address:

```csharp
var text = nearby.Invite().ToString();      // One device shows this as a QR code

if (PairingInvitation.TryParse(scannedText, out var invitation))
{
    var device = await nearby.AcceptAsync(invitation);
}
```

The library has no camera and draws no QR codes. The app picks a library of its own for that.

`GetPairedAsync` lists all paired devices, also those that are not here right now. `ForgetAsync` ends a pairing.

## Exchange data

One device connects and sends. A message has a topic, which the app chooses, and content of any size.

```csharp
await using var connection = await nearby.ConnectAsync(device);
await connection.SendAsync("note", Encoding.UTF8.GetBytes("Hello"));

await using var file = File.OpenRead(path);
await connection.SendAsync("photo", file, new Progress<long>(bytes => ShowProgress(bytes)));
```

The other device answers. Both sides may send at any time.

```csharp
nearby.Connected = async (connection, cancellation) =>
{
    while (await connection.ReceiveAsync(cancellation) is { } message)
    {
        if (message.Topic == "note")
        {
            var text = Encoding.UTF8.GetString(await message.ReadAllAsync(cancellation: cancellation));
        }
        else
        {
            await using var target = File.Create(targetPath);
            await message.Content.CopyToAsync(target, cancellation);
        }
    }
};
```

- `ReceiveAsync` returns null when the other side has closed the connection.
- `Content` comes straight from the network, so even a large file does not fill the memory. It is only valid until the next `ReceiveAsync`.
- `ReadAllAsync` refuses more than 16 MB, unless you allow more.
- `SendAsync` returns when everything has been handed to the network. If the sender has to know that it arrived, let the other side send an answer.
- `Connected` does not run on the UI thread. The events and pairing questions do.
- Do not trust names and paths that another device sends. `FileTransfer.SafeName` in the [sample](https://github.com/Agredo/AgredoApplication.Maui.Nearby/blob/main/samples/Nearby.Sample/FileTransfer.cs) shows how to handle them.

## Errors

Everything that goes wrong on the way is a `NearbyException`. Its `Error` says what the user can do.

| `NearbyError` | Meaning | What helps |
|---|---|---|
| `NotReachable` | The device does not answer | Open the app there, use the same network |
| `NotPaired` | One of the two does not know the other any more | Pair again |
| `Refused` | Somebody said no, or the app there does not accept anything right now | Ask the other person |
| `WrongDevice` | Another device answers than the paired one | Pair again, if you trust the device |
| `InvitationInvalid` | Used, too old or from another app | Create a new invitation |
| `Incompatible` | The versions do not fit | Update the app on both devices |
| `PermissionDenied` | No access to the local network | Allow it in the settings of the system |
| `DiscoveryUnavailable` | The system cannot search | Use an invitation |
| `ConnectionLost` | The connection broke off | Try again |

## Options

```csharp
builder.UseAgredoNearby("_myapp._tcp", options => options.DeviceName = "Kitchen tablet");
```

| Option | Default | Meaning |
|---|---|---|
| `DeviceName` | Name of the device | What others see. iOS only tells apps "iPhone" or "iPad", so let the user choose a name there. |
| `Port` | 0 | 0 takes any free port. Only a strict firewall needs a fixed one. |
| `Timeout` | 10 seconds | For connecting and checking |
| `ConfirmationTimeout` | 2 minutes | For comparing the numbers |
| `InvitationLifetime` | 5 minutes | How long an invitation is valid |

## Security

- **Encryption:** TLS 1.2 or newer. Each device creates its own certificate, and after pairing the others only accept exactly this one.
- **Proof on both sides:** The connecting device recognizes the other one by its certificate and proves itself with a key that only these two know.
- **Pairing:** If somebody sits between the devices, the numbers differ. The chance that they match anyway is one in a million for each attempt, and every attempt needs a person who confirms it.
- **Invitations** are secret. They are valid once, and five wrong attempts end them. Show them, do not send them.
- **The secret key** is in the keychain, in the Android keystore or in the data protection of Windows. macOS only opens the keychain for apps that are signed with a team and have `keychain-access-groups` in their entitlements. Otherwise the library uses a file that only the user can read. If you implement `INearbyStore`, you choose the place yourself.
- **Visible to everyone in the network** while the search runs: the device name and a random identifier that stays the same.
- The library has not been checked by independent security experts.

## Limits

- **Both apps have to be open.** iOS stops apps in the background. Call `StopAsync` when the window goes to the background and `StartAsync` when it comes back, as [App.cs](https://github.com/Agredo/AgredoApplication.Maui.Nearby/blob/main/samples/Nearby.Sample/App.cs) of the sample does.
- **Guest networks and some routers keep devices apart.** Then nothing helps. If only the search is blocked, an invitation works.
- **Linux** has no built-in search. Invitations work there, or pass your own `IServiceDiscovery` to `NearbyService`.

## Nothing is found?

1. Do both devices use the same network, and is none of them in the guest network or a VPN?
2. Is the app open on both devices, and has `StartAsync` been called?
3. iOS: Is the app allowed under Settings → Privacy & Security → Local Network?
4. Windows: Is the app allowed in the firewall?
5. What does `DiscoveryError` say?

## Sample

[`samples/Nearby.Sample`](https://github.com/Agredo/AgredoApplication.Maui.Nearby/tree/main/samples/Nearby.Sample) is a small app to send files and texts between your own devices: choose files, the other side accepts, then save or share them. [`FileTransfer.cs`](https://github.com/Agredo/AgredoApplication.Maui.Nearby/blob/main/samples/Nearby.Sample/FileTransfer.cs) shows how an app builds its own protocol on top of the library.

```
dotnet run --project samples/Nearby.Sample -f net11.0-windows10.0.19041.0
dotnet build samples/Nearby.Sample -t:Run -f net11.0-android
```

## Development

```
dotnet test --project AgredoApplication.Nearby.Tests/AgredoApplication.Nearby.Tests.csproj
```

The tests use the real Bonjour service on Windows and macOS. On Linux they skip that part.

**Releases** happen by themselves: every pull request that is merged into `main` publishes a new version on nuget.org and creates a GitHub release. The labels `minor`, `major` and `no-release` change the version or prevent it. Changes to documentation alone publish nothing.

## License

[MIT](https://github.com/Agredo/AgredoApplication.Maui.Nearby/blob/main/LICENSE)
