using AiBridge.Worker.Config;

namespace AiBridge.Worker;

/// <summary>
/// Предоставляет OAuth-параметры, загруженные из appsettings.json при запуске.
/// </summary>
public static class AppSecrets
{
    public static string YandexClientId { get; private set; } = "";
    public static string YandexClientSecret { get; private set; } = "";

    public static void Load(YandexOAuthOptions options)
    {
        YandexClientId = options.ClientId.Trim();
        YandexClientSecret = options.ClientSecret.Trim();
    }
}
