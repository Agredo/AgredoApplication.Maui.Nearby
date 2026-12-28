using System.Diagnostics;
using System.Text;
using AgredoApplication.Nearby;

namespace Nearby.Sample;

/// <summary>Shows everything the library can do, on one page.</summary>
public class MainPage : ContentPage
{
    private const int TestBytes = 20 * 1024 * 1024;

    private readonly INearby nearby;
    private readonly VerticalStackLayout devices = new() { Spacing = 8 };
    private readonly Label status = new();
    private readonly Label log = new() { FontSize = 13 };

    public MainPage(INearby nearby)
    {
        this.nearby = nearby;
        Title = "Nearby";
        nearby.DevicesChanged += (_, _) => ShowDevices();
        nearby.PairingRequested = AskAsync;
        nearby.Connected = AnswerAsync;
        Content = new ScrollView
        {
            Content = new VerticalStackLayout
            {
                Padding = 16,
                Spacing = 12,
                MaximumWidthRequest = 640,
                Children =
                {
                    status,
                    devices,
                    CreateButton("Invite a device", InviteAsync),
                    CreateButton("Accept an invitation", AcceptAsync),
                    CreateButton("Search again", async () =>
                    {
                        await nearby.StopAsync();
                        await nearby.StartAsync();
                    }),
                    log,
                },
            },
        };
    }

    protected override async void OnAppearing()
    {
        base.OnAppearing();
        await TryAsync(() => nearby.StartAsync());
        ShowDevices();
    }

    private void ShowDevices()
    {
        status.Text = nearby.DiscoveryError is { } error ? $"No search: {error.Error}. {error.Message}"
            : !nearby.IsRunning ? "Stopped"
            : nearby.Devices.Count == 0 ? "Looking for devices with this app …"
            : "Devices in this network:";
        devices.Clear();
        foreach (var device in nearby.Devices)
        {
            var row = new HorizontalStackLayout { Spacing = 8, Children = { new Label { Text = device.IsPaired ? $"✓ {device.Name}" : device.Name, FontSize = 18, VerticalOptions = LayoutOptions.Center } } };
            if (device.IsPaired)
            {
                row.Add(CreateButton("Text", () => SendTextAsync(device)));
                row.Add(CreateButton("20 MB", () => SendMuchAsync(device)));
                row.Add(CreateButton("Forget", () => nearby.ForgetAsync(device)));
            }
            else
            {
                row.Add(CreateButton("Pair", async () => Log($"Paired with {(await nearby.PairAsync(device, AskAsync)).Name}")));
            }

            devices.Add(row);
        }
    }

    private async Task<bool> AskAsync(PairingRequest request, CancellationToken cancellation)
    {
        var answer = DisplayAlertAsync($"Pair with {request.DeviceName}?", $"{request.Code}\n\nDoes the other device show the same number?", "Same number", "No");
        return await answer.WaitAsync(cancellation);
    }

    private async Task AnswerAsync(NearbyConnection connection, CancellationToken cancellation)
    {
        while (await connection.ReceiveAsync(cancellation) is { } message)
        {
            if (message.Topic == "text")
            {
                Log($"{connection.Device.Name}: {Encoding.UTF8.GetString(await message.ReadAllAsync(cancellation: cancellation))}");
            }
            else
            {
                await message.Content.CopyToAsync(Stream.Null, cancellation);
                Log($"{connection.Device.Name} sent {message.Length:N0} bytes");
            }

            await connection.SendAsync("received", ReadOnlyMemory<byte>.Empty, cancellation);
        }
    }

    private async Task SendTextAsync(NearbyDevice device)
    {
        if (await DisplayPromptAsync(device.Name, "Text") is { Length: > 0 } text)
        {
            await using var connection = await nearby.ConnectAsync(device);
            await connection.SendAsync("text", Encoding.UTF8.GetBytes(text));
            await connection.ReceiveAsync();
            Log($"Sent to {device.Name}: {text}");
        }
    }

    private async Task SendMuchAsync(NearbyDevice device)
    {
        await using var connection = await nearby.ConnectAsync(device);
        var watch = Stopwatch.StartNew();
        await connection.SendAsync("data", new MemoryStream(new byte[TestBytes]));
        await connection.ReceiveAsync();
        Log($"20 MB to {device.Name} in {watch.Elapsed.TotalSeconds:0.0} s");
    }

    // A real app shows the text as a QR code and reads it with the camera.
    private async Task InviteAsync()
    {
        var text = nearby.Invite().ToString();
        await Clipboard.Default.SetTextAsync(text);
        await DisplayAlertAsync("Invitation", $"Copied. Valid once, for five minutes.\n\n{text}", "OK");
    }

    private async Task AcceptAsync()
    {
        var text = await DisplayPromptAsync("Invitation", "Paste the text of the other device");
        if (text is null)
        {
            return;
        }

        if (!PairingInvitation.TryParse(text, out var invitation))
        {
            Log("This is not an invitation.");
            return;
        }

        Log($"Paired with {(await nearby.AcceptAsync(invitation)).Name}");
    }

    private Button CreateButton(string text, Func<Task> action)
    {
        var button = new Button { Text = text };
        button.Clicked += async (_, _) =>
        {
            button.IsEnabled = false;
            await TryAsync(action);
            button.IsEnabled = true;
        };
        return button;
    }

    private async Task TryAsync(Func<Task> action)
    {
        try
        {
            await action();
        }
        catch (Exception exception)
        {
            Log(exception is NearbyException known ? $"{known.Error}: {known.Message}" : exception.Message);
        }
    }

    private void Log(string text) => MainThread.BeginInvokeOnMainThread(() => log.Text = $"{DateTime.Now:HH:mm:ss} {text}\n{log.Text}");
}
