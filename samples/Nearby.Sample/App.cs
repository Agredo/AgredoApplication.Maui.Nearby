using AgredoApplication.Nearby;

namespace Nearby.Sample;

public class App(MainPage page, INearby nearby) : Application
{
    protected override Window CreateWindow(IActivationState? activationState)
    {
        var window = new Window(new NavigationPage(page)) { Title = "Nearby Sample" };

        // Phones freeze the app in the background. Others would still see the device, but get no answer.
        window.Stopped += async (_, _) =>
        {
            // The file dialogs of Android also count as "in the background", but the user comes right back.
            if (DeviceInfo.Current.Idiom != DeviceIdiom.Desktop && !page.IsDialogOpen)
            {
                await nearby.StopAsync();
            }
        };
        window.Resumed += async (_, _) => await nearby.StartAsync();
        return window;
    }
}
