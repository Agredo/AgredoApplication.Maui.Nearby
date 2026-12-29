using AgredoApplication.Maui.Nearby;
using CommunityToolkit.Maui;

namespace Nearby.Sample;

public static class MauiProgram
{
    public static MauiApp CreateMauiApp()
    {
        var builder = MauiApp.CreateBuilder();
        builder.UseMauiApp<App>().UseMauiCommunityToolkit().UseAgredoNearby("_nearbysample._tcp");
        builder.Services.AddSingleton<MainPage>();
        return builder.Build();
    }
}
