# AgredoApplication.Maui.Nearby

[English](README.md) · **Deutsch**

Findet andere Geräte mit derselben App im gleichen Netz, koppelt sich mit ihnen und tauscht Daten über eine verschlüsselte Verbindung aus. Für Android, iOS, macOS und Windows, mit .NET MAUI. Ohne Server, ohne Konto, ohne Internet.

| Schritt | Wie |
|---|---|
| **Finden** | Bonjour (mDNS und DNS-SD) über den Dienst des Betriebssystems. iOS braucht dafür keine Multicast-Genehmigung. |
| **Koppeln** | Einmalig. Beide Personen vergleichen eine sechsstellige Zahl, oder ein Gerät zeigt eine Einladung als QR-Code. |
| **Verbinden** | Mit TLS verschlüsselt, nur zwischen gekoppelten Geräten, für Nachrichten und Dateien beliebiger Größe. |

Was die Geräte sich erzählen, entscheidet die App. Die Bibliothek weiß nichts von Datenbanken, Zusammenführen oder Konflikten.

## Einrichten

Benötigt .NET 11.

```
dotnet add package AgredoApplication.Maui.Nearby
```

```csharp
builder.UseAgredoNearby("_myapp._tcp");
```

`_myapp._tcp` ist der Name, unter dem deine App nach sich selbst sucht: Kleinbuchstaben, Ziffern und Bindestriche, höchstens 15 Zeichen. Nur Geräte mit demselben Namen finden sich. Danach steht `INearby` über Dependency Injection bereit.

**iOS und macOS** brauchen eine Erklärung für den Nutzer und denselben Namen in der `Info.plist`. Fehlen sie, bricht die App mit einem Fehler ab, der zeigt, was hinein muss.

```xml
<key>NSLocalNetworkUsageDescription</key>
<string>Findet deine anderen Geräte, um Daten mit ihnen auszutauschen.</string>
<key>NSBonjourServices</key>
<array>
    <string>_myapp._tcp</string>
</array>
```

Eine Mac-App in der Sandbox braucht außerdem `com.apple.security.network.client` und `com.apple.security.network.server` in den Entitlements.

**Android** braucht nichts. Das Paket bringt die Berechtigungen `INTERNET` und `ACCESS_LOCAL_NETWORK` mit. Ab Android 17 wird der Nutzer beim Aufruf von `StartAsync` gefragt.

**Windows** braucht nichts. Die Firewall fragt eventuell beim ersten Start. Lehnt der Nutzer ab, können sich andere Geräte nicht mit diesem verbinden, es selbst aber weiterhin mit ihnen.

ViewModels und Services in eigenen Projekten brauchen nur das Paket `AgredoApplication.Nearby`, das MAUI nicht kennt.

## Geräte finden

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

`StartAsync` macht das Gerät sichtbar und sucht. Rufe es dort auf, wo der Nutzer es erwartet, und nicht beim Start der App, denn das System fragt eventuell nach Erlaubnis.

Jedes `NearbyDevice` hat einen `Name`, eine gleichbleibende `Id` und `IsPaired`. Klappt die Suche nicht, nennt `DiscoveryError` den Grund.

## Koppeln

Beide Geräte zeigen dieselbe Zahl, und beide Personen bestätigen sie. Eine Seite fragt an:

```csharp
var device = await nearby.PairAsync(nearby.Devices[0], AskAsync);
```

Die andere Seite antwortet. Ohne Handler werden alle Anfragen abgelehnt.

```csharp
nearby.PairingRequested = AskAsync;

Task<bool> AskAsync(PairingRequest request, CancellationToken cancellation) =>
    DisplayAlertAsync($"Mit {request.DeviceName} koppeln?", $"Zeigt das andere Gerät auch {request.Code}?", "Ja", "Nein").WaitAsync(cancellation);
```

**Mit einer Einladung** muss niemand etwas vergleichen. Sie klappt auch dort, wo das Netz die Suche nicht zulässt, denn sie enthält die Adresse:

```csharp
var text = nearby.Invite().ToString();      // Ein Gerät zeigt das als QR-Code

if (PairingInvitation.TryParse(scannedText, out var invitation))
{
    var device = await nearby.AcceptAsync(invitation);
}
```

Die Bibliothek hat keine Kamera und zeichnet keine QR-Codes. Dafür wählt die App selbst eine Bibliothek.

`GetPairedAsync` listet alle gekoppelten Geräte auf, auch die, die gerade nicht da sind. `ForgetAsync` beendet eine Kopplung.

## Daten austauschen

Ein Gerät verbindet sich und sendet. Eine Nachricht hat ein Thema, das die App wählt, und beliebig großen Inhalt.

```csharp
await using var connection = await nearby.ConnectAsync(device);
await connection.SendAsync("note", Encoding.UTF8.GetBytes("Hallo"));

await using var file = File.OpenRead(path);
await connection.SendAsync("photo", file, new Progress<long>(bytes => ShowProgress(bytes)));
```

Das andere Gerät antwortet. Beide Seiten dürfen jederzeit senden.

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

- `ReceiveAsync` liefert null, wenn die andere Seite die Verbindung geschlossen hat.
- `Content` kommt direkt aus dem Netz, deshalb füllt auch eine große Datei nicht den Speicher. Er gilt nur bis zum nächsten `ReceiveAsync`.
- `ReadAllAsync` verweigert mehr als 16 MB, außer du erlaubst mehr.
- `SendAsync` ist fertig, wenn alles an das Netz übergeben ist. Muss der Absender wissen, dass es angekommen ist, lass die andere Seite eine Antwort schicken.
- `Connected` läuft nicht im UI-Thread. Die Ereignisse und die Fragen beim Koppeln schon.
- Vertraue keinen Namen und Pfaden, die ein anderes Gerät schickt. `FileTransfer.SafeName` in der [Test-App](samples/Nearby.Sample/FileTransfer.cs) zeigt, wie man damit umgeht.

## Fehler

Alles, was unterwegs schiefgeht, ist eine `NearbyException`. Ihr `Error` sagt, was der Nutzer tun kann.

| `NearbyError` | Bedeutung | Was hilft |
|---|---|---|
| `NotReachable` | Das Gerät antwortet nicht | App dort öffnen, dasselbe Netz benutzen |
| `NotPaired` | Eines der beiden kennt das andere nicht mehr | Neu koppeln |
| `Refused` | Jemand hat abgelehnt, oder die App dort nimmt gerade nichts an | Die andere Person fragen |
| `WrongDevice` | Es antwortet ein anderes Gerät als das gekoppelte | Neu koppeln, wenn du dem Gerät vertraust |
| `InvitationInvalid` | Benutzt, zu alt oder von einer anderen App | Neue Einladung erstellen |
| `Incompatible` | Die Versionen passen nicht zusammen | App auf beiden Geräten aktualisieren |
| `PermissionDenied` | Kein Zugriff auf das lokale Netz | In den Einstellungen des Systems erlauben |
| `DiscoveryUnavailable` | Das System kann nicht suchen | Einladung benutzen |
| `ConnectionLost` | Die Verbindung ist abgebrochen | Noch einmal versuchen |

## Optionen

```csharp
builder.UseAgredoNearby("_myapp._tcp", options => options.DeviceName = "Küchentablet");
```

| Option | Standard | Bedeutung |
|---|---|---|
| `DeviceName` | Name des Geräts | Das sehen andere. iOS verrät Apps nur „iPhone“ oder „iPad“, lass den Nutzer dort also selbst einen Namen wählen. |
| `Port` | 0 | 0 nimmt einen beliebigen freien Port. Nur eine strenge Firewall braucht einen festen. |
| `Timeout` | 10 Sekunden | Zum Verbinden und Prüfen |
| `ConfirmationTimeout` | 2 Minuten | Zum Vergleichen der Zahlen |
| `InvitationLifetime` | 5 Minuten | So lange gilt eine Einladung |

## Sicherheit

- **Verschlüsselung:** TLS 1.2 oder neuer. Jedes Gerät erzeugt ein eigenes Zertifikat, und nach dem Koppeln akzeptieren die anderen nur genau dieses.
- **Nachweis auf beiden Seiten:** Wer sich verbindet, erkennt das andere Gerät an dessen Zertifikat und weist sich selbst mit einem Schlüssel aus, den nur diese beiden kennen.
- **Koppeln:** Sitzt jemand zwischen den Geräten, unterscheiden sich die Zahlen. Dass sie trotzdem gleich sind, hat pro Versuch eine Wahrscheinlichkeit von eins zu einer Million, und jeden Versuch muss ein Mensch bestätigen.
- **Einladungen** sind geheim. Sie gelten einmal, und fünf falsche Versuche beenden sie. Zeige sie, aber verschicke sie nicht.
- **Der geheime Schlüssel** liegt im Schlüsselbund, im Android-Keystore oder im Datenschutz von Windows. macOS öffnet den Schlüsselbund nur für Apps, die mit einem Team signiert sind und `keychain-access-groups` in den Entitlements haben. Sonst nimmt die Bibliothek eine Datei, die nur der Benutzer lesen kann. Registriere einen eigenen `INearbyStore`, um den Ort selbst zu bestimmen.
- **Für alle im Netz sichtbar**, solange die Suche läuft: der Gerätename und eine zufällige Kennung, die gleich bleibt.
- Unabhängige Sicherheitsfachleute haben die Bibliothek nicht geprüft.

## Grenzen

- **Beide Apps müssen offen sein.** iOS hält Apps im Hintergrund an. Rufe `StopAsync` auf, wenn das Fenster in den Hintergrund geht, und `StartAsync`, wenn es zurückkommt, so wie [App.cs](samples/Nearby.Sample/App.cs) in der Test-App.
- **Gastnetze und manche Router trennen Geräte voneinander.** Dann hilft nichts. Ist nur die Suche blockiert, klappt es mit einer Einladung.
- **Linux** hat keine eingebaute Suche. Einladungen funktionieren dort, oder du übergibst `NearbyService` ein eigenes `IServiceDiscovery`.

## Es wird nichts gefunden?

1. Sind beide Geräte im selben Netz und keines im Gastnetz oder in einem VPN?
2. Ist die App auf beiden Geräten offen, und wurde `StartAsync` aufgerufen?
3. iOS: Ist die App unter Einstellungen → Datenschutz & Sicherheit → Lokales Netzwerk erlaubt?
4. Windows: Ist die App in der Firewall erlaubt?
5. Was steht in `DiscoveryError`?

## Test-App

[`samples/Nearby.Sample`](samples/Nearby.Sample) ist eine kleine App, mit der du Dateien und Texte zwischen deinen Geräten verschickst: Dateien auswählen, auf der anderen Seite annehmen, dann speichern oder teilen. [`FileTransfer.cs`](samples/Nearby.Sample/FileTransfer.cs) zeigt, wie eine App ihr eigenes Protokoll auf die Bibliothek aufsetzt.

```
dotnet run --project samples/Nearby.Sample -f net11.0-windows10.0.19041.0
dotnet build samples/Nearby.Sample -t:Run -f net11.0-android
```

## Entwicklung

```
dotnet test --project AgredoApplication.Nearby.Tests/AgredoApplication.Nearby.Tests.csproj
```

Die Tests benutzen unter Windows und macOS den echten Bonjour-Dienst. Unter Linux überspringen sie diesen Teil.

**Veröffentlicht wird automatisch:** Jeder Pull Request, der in `main` landet, bringt eine neue Version auf nuget.org und ein GitHub-Release. Die Labels `minor`, `major` und `no-release` ändern die Version oder verhindern sie. Reine Änderungen an der Dokumentation veröffentlichen nichts.

## Lizenz

[MIT](LICENSE)
