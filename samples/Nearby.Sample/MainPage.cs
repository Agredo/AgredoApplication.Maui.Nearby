using System.Diagnostics;
using System.Text;
using AgredoApplication.Nearby;
using CommunityToolkit.Maui.Storage;
using Microsoft.Maui.Layouts;

namespace Nearby.Sample;

/// <summary>Shows everything the library can do, on one page.</summary>
public class MainPage : ContentPage
{
    private const int TestBytes = 20 * 1024 * 1024;

    private readonly INearby nearby;
    private readonly VerticalStackLayout devices = new() { Spacing = 8 };
    private readonly VerticalStackLayout received = new() { Spacing = 8 };
    private readonly ProgressBar progress = new() { IsVisible = false };
    private readonly Label status = new();
    private readonly Label log = new() { FontSize = 13 };
    private readonly string inbox = Path.Combine(FileSystem.Current.CacheDirectory, "Received");
    private readonly List<string> files = [];
    private long lastProgress;

    public MainPage(INearby nearby)
    {
        this.nearby = nearby;
        Title = "Nearby";
        if (Directory.Exists(inbox))
        {
            // Whatever was not saved the last time.
            Directory.Delete(inbox, recursive: true);
        }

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
                    progress,
                    received,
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

    /// <summary>True while the user chooses a file or a place for it.</summary>
    public bool IsDialogOpen { get; private set; }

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
            var row = new FlexLayout { Wrap = FlexWrap.Wrap };
            if (device.IsPaired)
            {
                row.Add(CreateButton("Files", () => SendFilesAsync(device)));
                row.Add(CreateButton("Text", () => SendTextAsync(device)));
                row.Add(CreateButton("20 MB", () => SendMuchAsync(device)));
                row.Add(CreateButton("Forget", () => nearby.ForgetAsync(device)));
            }
            else
            {
                row.Add(CreateButton("Pair", async () => Log($"Paired with {(await nearby.PairAsync(device, AskAsync)).Name}")));
            }

            foreach (var button in row.Children.OfType<Button>())
            {
                button.Margin = new Thickness(0, 0, 8, 8);
            }

            devices.Add(new Label { Text = device.IsPaired ? $"✓ {device.Name}" : device.Name, FontSize = 18 });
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
            if (message.Topic == FileTransfer.Offer)
            {
                await ReceiveFilesAsync(connection, message, cancellation);
                continue;
            }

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

    private async Task SendFilesAsync(NearbyDevice device)
    {
        var chosen = (await WithDialogAsync(() => FilePicker.Default.PickMultipleAsync()) ?? []).OfType<FileResult>().ToList();
        if (chosen.Count == 0)
        {
            return;
        }

        var contents = new List<(string Name, Stream Content)>();
        try
        {
            foreach (var file in chosen)
            {
                contents.Add((file.FileName, await file.OpenReadAsync()));
            }

            await using var connection = await nearby.ConnectAsync(device);
            Log($"Waiting for {device.Name} …");
            var isSent = await WithProgressAsync(() => FileTransfer.SendAsync(connection, contents, ShowProgress));
            Log(isSent ? $"Sent to {device.Name}: {string.Join(", ", chosen.Select(file => file.FileName))}" : $"{device.Name} did not want the files.");
        }
        finally
        {
            foreach (var (_, content) in contents)
            {
                await content.DisposeAsync();
            }
        }
    }

    private async Task ReceiveFilesAsync(NearbyConnection connection, NearbyMessage offer, CancellationToken cancellation)
    {
        var name = connection.Device.Name;
        try
        {
            var folder = Path.Combine(inbox, Guid.NewGuid().ToString("N"));
            var paths = await WithProgressAsync(() => FileTransfer.ReceiveAsync(connection, offer, folder, AcceptFilesAsync, ShowProgress, cancellation));
            if (paths.Count > 0)
            {
                Log($"{name} sent {paths.Count} file(s). Save them, they are gone after the next start.");
                MainThread.BeginInvokeOnMainThread(() =>
                {
                    files.AddRange(paths);
                    ShowFiles();
                });
            }
        }
        catch (Exception exception)
        {
            Log($"Files from {name}: {exception.Message}");
            throw;
        }

        Task<bool> AcceptFilesAsync(IReadOnlyList<FileOffer> offers) => MainThread.InvokeOnMainThreadAsync(() =>
        {
            var list = string.Join('\n', offers.Take(8).Select(file => $"{FileTransfer.SafeName(file.Name)} ({SizeOf(file.Length)})"));
            var more = offers.Count > 8 ? $"\n… and {offers.Count - 8} more" : string.Empty;
            return DisplayAlertAsync($"Files from {name}", list + more, "Accept", "No").WaitAsync(cancellation);
        });
    }

    private void ShowFiles()
    {
        received.Clear();
        if (files.Count == 0)
        {
            return;
        }

        received.Add(new Label { Text = "Received", FontSize = 18 });
        foreach (var path in files)
        {
            var row = new HorizontalStackLayout { Spacing = 8, Children = { CreateButton("Save", () => SaveAsync(path)), CreateButton("Share", () => ShareAsync([path])), CreateButton("Discard", () => DiscardAsync(path)) } };
            received.Add(new Label { Text = $"{Path.GetFileName(path)} ({SizeOf(new FileInfo(path).Length)})" });
            received.Add(row);
        }

        if (files.Count > 1)
        {
            received.Add(DeviceInfo.Current.Platform == DevicePlatform.WinUI ? CreateButton("Save all", SaveAllAsync) : CreateButton("Share all", () => ShareAsync(files)));
        }
    }

    private async Task SaveAsync(string path)
    {
        await using (var content = File.OpenRead(path))
        {
            var result = await WithDialogAsync(() => FileSaver.Default.SaveAsync(Path.GetFileName(path), content));
            if (result.IsCancelled)
            {
                return;
            }

            result.EnsureSuccess();
        }

        Log($"Saved {Path.GetFileName(path)}");
        await DiscardAsync(path);
    }

    private async Task SaveAllAsync()
    {
        var result = await WithDialogAsync(() => FolderPicker.Default.PickAsync());
        if (!result.IsSuccessful)
        {
            return;
        }

        foreach (var path in files.ToList())
        {
            var target = FileTransfer.FreePath(result.Folder.Path, Path.GetFileName(path));
            await Task.Run(() => File.Copy(path, target));
            Log($"Saved {target}");
            await DiscardAsync(path);
        }
    }

    // Leads to photos, messages and all the other apps. The file stays in the list, nobody knows what became of it.
    private Task ShareAsync(IReadOnlyList<string> paths) => WithDialogAsync(async () =>
    {
        await Share.Default.RequestAsync(new ShareMultipleFilesRequest("Files", paths.Select(path => new ShareFile(path)).ToList()));
        return true;
    });

    private Task DiscardAsync(string path)
    {
        File.Delete(path);
        files.Remove(path);
        ShowFiles();
        return Task.CompletedTask;
    }

    private async Task<T> WithDialogAsync<T>(Func<Task<T>> dialog)
    {
        IsDialogOpen = true;
        try
        {
            return await dialog();
        }
        finally
        {
            IsDialogOpen = false;
        }
    }

    // A phone that falls asleep would cut the connection.
    private async Task<T> WithProgressAsync<T>(Func<Task<T>> transfer)
    {
        await MainThread.InvokeOnMainThreadAsync(() => DeviceDisplay.Current.KeepScreenOn = true);
        try
        {
            return await transfer();
        }
        finally
        {
            await MainThread.InvokeOnMainThreadAsync(() =>
            {
                DeviceDisplay.Current.KeepScreenOn = false;
                progress.IsVisible = false;
            });
        }
    }

    private void ShowProgress(double share)
    {
        // Ten times a second is enough for the eye.
        var now = Environment.TickCount64;
        if (now - Interlocked.Read(ref lastProgress) < 100 && share < 1)
        {
            return;
        }

        Interlocked.Exchange(ref lastProgress, now);
        MainThread.BeginInvokeOnMainThread(() =>
        {
            progress.Progress = share;
            progress.IsVisible = share < 1;
        });
    }

    private static string SizeOf(long bytes) => bytes switch
    {
        < 1_000 => $"{bytes} B",
        < 1_000_000 => $"{bytes / 1e3:0} kB",
        < 1_000_000_000 => $"{bytes / 1e6:0.0} MB",
        _ => $"{bytes / 1e9:0.00} GB",
    };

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
