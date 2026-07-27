using System.Text.Json;

namespace AiBridge.Worker.Config;

/// <summary>Локальные OAuth-токены и API keys, которые нельзя передавать расширению.</summary>
public sealed record LocalState
{
    public string? YandexAccessToken { get; init; }
    public string? YandexRefreshToken { get; init; }
    public DateTimeOffset? YandexExpiresAt { get; init; }
    public string? OpenAiApiKey { get; init; }
    public string? CompatibleApiKey { get; init; }
}

/// <summary>Сохраняет секретное состояние в пользовательском каталоге конфигурации.</summary>
public sealed class LocalStateStore
{
    public string DirectoryPath { get; }
    public string FilePath { get; }

    public LocalStateStore()
    {
        DirectoryPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "AI-Bridge-Worker");
        FilePath = Path.Combine(DirectoryPath, "worker-state.json");
    }

    /// <summary>Читает состояние либо возвращает пустой объект при первом запуске.</summary>
    public async Task<LocalState> LoadAsync(CancellationToken cancellationToken = default)
    {
        if (!File.Exists(FilePath)) return new LocalState();
        await using var stream = File.OpenRead(FilePath);
        return await JsonSerializer.DeserializeAsync<LocalState>(stream, JsonDefaults.Options, cancellationToken)
               ?? new LocalState();
    }

    /// <summary>Сохраняет JSON и по возможности ограничивает Unix-права владельцем.</summary>
    public async Task SaveAsync(LocalState state, CancellationToken cancellationToken = default)
    {
        Directory.CreateDirectory(DirectoryPath);
        await using var stream = File.Create(FilePath);
        await JsonSerializer.SerializeAsync(stream, state, JsonDefaults.Options, cancellationToken);
        TryRestrictUnixPermissions(FilePath);
    }

    private static void TryRestrictUnixPermissions(string path)
    {
        if (OperatingSystem.IsWindows()) return;
        try
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
        catch
        {
            // Не критично: файловая система может не поддерживать Unix-права.
        }
    }
}
