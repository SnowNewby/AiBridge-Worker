using System.Reflection;

namespace AiBridge.Worker;

/// <summary>
/// Предоставляет версию приложения из метаданных сборки, заданных в csproj.
/// </summary>
public static class AppVersion
{
    public static string Current { get; } =
        typeof(AppVersion).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?
            .InformationalVersion.Split("+")[0]
        ?? typeof(AppVersion).Assembly.GetName().Version?.ToString(3)
        ?? "unknown";
}
