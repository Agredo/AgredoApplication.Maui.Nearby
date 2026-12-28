# AgredoApplication.Maui.Nearby

[English](README.md) · **Deutsch**

Findet andere Geräte mit derselben App im gleichen Netz, koppelt sich mit ihnen und tauscht Daten über eine verschlüsselte Verbindung aus. Für Android, iOS, macOS und Windows, mit .NET MAUI. Ohne Server und ohne Konto.

Was die Geräte sich erzählen, entscheidet die App. Die Bibliothek weiß nichts von Datenbanken, Zusammenführen oder Konflikten.

> Vorschau. Unter Windows und macOS automatisch getestet, von Hand zwischen einem iPad und Windows. Android lässt sich bauen, lief aber noch auf keinem Gerät.

| Schritt | Wie |
|---|---|
| **Finden** | Bonjour (mDNS und DNS-SD) über den Dienst des Betriebssystems. iOS braucht dafür keine Multicast-Genehmigung. |
| **Koppeln** | Einmalig. Beide Personen vergleichen eine sechsstellige Zahl, oder ein Gerät zeigt eine Einladung als QR-Code. |
| **Verbinden** | TLS. Jedes Gerät akzeptiert nur genau das Zertifikat, das es beim Koppeln kennengelernt hat. Wer sich verbindet, weist außerdem nach, dass er den gemeinsamen Schlüssel kennt. |

## Einrichten

```csharp
builder.UseAgredoNearby("_myapp._tcp"); // Klein geschrieben, höchstens 15 Zeichen. Nur gleiche Typen finden sich.
```

**iOS und macOS**, in der `Info.plist`:

```xml
<key>NSLocalNetworkUsageDescription</key>
<string>Findet deine anderen Geräte, um Daten mit ihnen auszutauschen.</string>
<key>NSBonjourServices</key>
<array>
    <string>_myapp._tcp</string>
</array>
```

Eine Mac-App in der Sandbox braucht außerdem `com.apple.security.network.client` und `com.apple.security.network.server` in den Entitlements.

Der geheime Schlüssel des Geräts gehört in den Schlüsselbund. macOS öffnet ihn nur für Apps, die mit einem Team signiert sind und `keychain-access-groups` in den Entitlements haben. Sonst nimmt die Bibliothek eine Datei, die nur der Benutzer lesen kann. So läuft eine Mac-App auch während der Entwicklung. Signiere die fertige App, dann zieht der Schlüssel beim nächsten Koppeln in den Schlüsselbund um.

**Android:** Die Bibliothek bringt `INTERNET` und `ACCESS_LOCAL_NETWORK` mit. Android 17 fragt den Nutzer beim Aufruf von `StartAsync`.

**Windows:** Die Firewall fragt eventuell beim ersten Start. Lehnt der Nutzer ab, kommen andere Geräte nicht auf dieses. Es kann sich aber selbst mit ihnen verbinden.

## Benutzen

Den vollständigen Code zeigt die [englische Anleitung](README.md#use), die Test-App liegt in `samples/Nearby.Sample`. Mit ihr schickst du Dateien und Texte zwischen deinen Geräten hin und her: Dateien auswählen, auf der anderen Seite annehmen, dann speichern oder teilen. Das Wichtigste:

- `StartAsync` und `StopAsync` gehören auf die Seite, die sie braucht, nicht in den Start der App.
- `PairAsync` und `PairingRequested` zeigen auf beiden Geräten dieselbe Zahl. `Invite` und `AcceptAsync` koppeln über einen Text, zum Beispiel als QR-Code.
- `ConnectAsync` und `Connected` öffnen eine Verbindung. Eine Nachricht hat ein Thema und beliebig großen Inhalt.
- Alle Fehler sind eine `NearbyException`. Ihr `Error` sagt, was der Nutzer tun kann.

Die Bibliothek hat keine Oberfläche und keine Kamera. Für QR-Codes wählt die App selbst eine Bibliothek. ViewModels und Services in eigenen Projekten brauchen nur `AgredoApplication.Nearby`, das MAUI nicht kennt.

## Grenzen

- **Beide Apps müssen offen sein.** iOS hält eine App im Hintergrund an. Rufe `StopAsync` auf, wenn das Fenster in den Hintergrund geht, und `StartAsync`, wenn es zurückkommt, so wie in der Test-App.
- **Gastnetze und manche Router trennen Geräte voneinander.** Dann hilft nichts. Ist nur die Suche blockiert, klappt es mit einer Einladung.
- **Eine Einladung ist geheim.** Sie gilt einmal und fünf Minuten lang. Zeige sie, aber verschicke sie nicht.
- **Auch Fremde im Netz** sehen den gewählten Gerätenamen und eine zufällige Kennung, die gleich bleibt.

## Lizenz

[MIT](LICENSE)
