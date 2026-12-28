using AgredoApplication.Maui.Nearby;

namespace Nearby.Sample;

public static class MauiProgram
{
    public static MauiApp CreateMauiApp()
    {
        var builder = MauiApp.CreateBuilder();
        builder.UseMauiApp<App>().UseAgredoNearby("_nearbysample._tcp");
        builder.Services.AddSingleton<MainPage>();
        return builder.Build();
    }
}
