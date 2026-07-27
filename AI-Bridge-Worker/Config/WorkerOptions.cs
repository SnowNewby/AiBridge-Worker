using System.Text.Json;
using System.Text.Json.Serialization;

namespace AiBridge.Worker.Config;

/// <summary>
/// Корневая модель appsettings.json.
/// </summary>
public sealed class AppOptions
{
    public WorkerOptions Worker { get; init; } = new();
    public YandexOAuthOptions YandexOAuth { get; init; } = new();
    public AiOptions AI { get; init; } = new();

    /// <summary>
    /// Асинхронно загружает и проверяет наличие файла конфигурации.
    /// </summary>
    public static async Task<AppOptions> LoadAsync(string path, CancellationToken cancellationToken = default)
    {
        if (!File.Exists(path))
            throw new FileNotFoundException($"Не найден файл настроек: {path}");

        await using var stream = File.OpenRead(path);
        return await JsonSerializer.DeserializeAsync<AppOptions>(stream, JsonDefaults.Options, cancellationToken)
               ?? throw new InvalidOperationException("Не удалось прочитать appsettings.json");
    }
}

/// <summary>
/// Параметры OAuth-приложения для доступа к API Яндекс.Диска.
/// </summary>
public sealed class YandexOAuthOptions
{
    public string ClientId { get; init; } = "";
    public string ClientSecret { get; init; } = "";
}

/// <summary>
/// Настройки polling, каталогов и ограничений транспортного слоя.
/// </summary>
public sealed class WorkerOptions
{
    public int PollIntervalMs { get; init; } = 1000;
    public int MaxRequestsPerPoll { get; init; } = 20;
    public int MaxConversationMessages { get; init; } = 30;
    public int MaxTextAttachmentBytes { get; init; } = 1_000_000;
    public string RootPath { get; init; } = "/AI-Bridge";
}

/// <summary>
/// Маршрутизация, системный prompt и настройки AI backend.
/// </summary>
public sealed class AiOptions
{
    public string Provider { get; init; } = "openai-responses";
    public string Model { get; init; } = "gpt-5-mini";
    public string SystemPrompt { get; init; } = "";
    public OpenAiOptions OpenAI { get; init; } = new();
    public OpenAiCompatibleOptions OpenAICompatible { get; init; } = new();
    public CodexCliOptions CodexCLI { get; init; } = new();
}

/// <summary>
/// Параметры прямого OpenAI Responses API.
/// </summary>
public sealed class OpenAiOptions
{
    public string BaseUrl { get; init; } = "https://api.openai.com/v1";
    public string ApiKey { get; init; } = "";
    public bool StoreResponses { get; init; }
}

/// <summary>
/// Параметры Chat Completions-совместимого API.
/// </summary>
public sealed class OpenAiCompatibleOptions
{
    public string BaseUrl { get; init; } = "https://api.deepseek.com/v1";
    public string ApiKey { get; init; } = "";
    public string Model { get; init; } = "deepseek-chat";
}

/// <summary>
/// Настройки codex exec, app-server, моделей, sandbox и таймаутов.
/// </summary>
public sealed class CodexCliOptions
{
    public string ExecutablePath { get; init; } = "codex";
    public bool Interactive { get; init; } = true;
    public string WorkspaceRoot { get; init; } = "workspace";
    public bool UseIsolatedRunDirectory { get; init; } = true;
    public string Sandbox { get; init; } = "workspace-write";
    public bool Ephemeral { get; init; } = true;
    public bool SkipGitRepoCheck { get; init; } = true;
    public bool IncludeConversationHistory { get; init; } = true;
    public bool KeepRunFiles { get; init; } = true;
    public int TimeoutSeconds { get; init; } = 900;
    public int NormalTimeoutSeconds { get; init; } = 300;
    public int AgentTimeoutSeconds { get; init; } = 900;
    public int AgentInactivityTimeoutSeconds { get; init; } = 90;
    public int SudoPromptTimeoutSeconds { get; init; } = 60;
    public string Model { get; init; } = "";
    public List<string> AvailableModels { get; init; } = [];
}

/// <summary>
/// Единые правила JSON для локальных и облачных файлов.
/// </summary>
public static class JsonDefaults
{
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };
}
