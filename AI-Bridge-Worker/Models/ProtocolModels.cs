namespace AiBridge.Worker.Models;

/// <summary>
/// Запрос версии 1, который расширение помещает в каталог requests на Яндекс.Диске.
/// </summary>
/// <remarks>
/// Транспортный контракт расширения и Worker; несовместимые изменения требуют новой версии протокола.
/// </remarks>
public sealed record BridgeRequest
{
    public int Version { get; init; } = 1;
    public string Id { get; init; } = "";
    public string Type { get; init; } = "chat";
    public string ClientId { get; init; } = "unknown-client";
    public string ConversationId { get; init; } = "default";
    public string ChatTitle { get; init; } = "Новый чат";
    public string AgentMode { get; init; } = "normal";
    public string Model { get; init; } = "";
    public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.UtcNow;
    public string Prompt { get; init; } = "";
    public List<BridgeAttachment> Attachments { get; init; } = [];
}

/// <summary>
/// Метаданные вложения, уже загруженного расширением на Яндекс.Диск.
/// </summary>
public sealed record BridgeAttachment
{
    public string Name { get; init; } = "file.bin";
    public string Path { get; init; } = "";
    public string Type { get; init; } = "application/octet-stream";
    public long Size { get; init; }
}

/// <summary>
/// Финальный ответ Worker со статусом, содержимым либо ошибкой.
/// </summary>
public sealed record BridgeResponse
{
    public int Version { get; init; } = 1;
    public string Id { get; init; } = "";
    public string Status { get; init; } = "completed";
    public string? Content { get; init; }
    public string? Error { get; init; }
    public string? Provider { get; init; }
    public string? Model { get; init; }
    public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.UtcNow;
    public AiUsage? Usage { get; init; }
}

/// <summary>
/// Ограниченный модельный контекст одного чата.
/// </summary>
public sealed record ConversationState
{
    public int Version { get; init; } = 1;
    public string ConversationId { get; init; } = "default";
    public string Title { get; init; } = "Новый чат";
    public string Model { get; init; } = "";
    public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.UtcNow;
    public List<ConversationMessage> Messages { get; init; } = [];
    public DateTimeOffset UpdatedAt { get; init; } = DateTimeOffset.UtcNow;
}

/// <summary>
/// Одно сообщение облачного контекста с ролью user или assistant.
/// </summary>
public sealed record ConversationMessage
{
    public string Role { get; init; } = "user";
    public string Content { get; init; } = "";
    public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.UtcNow;
}

/// <summary>
/// Скачанное вложение: исходные байты и необязательное текстовое представление.
/// </summary>
public sealed record ResolvedAttachment
{
    public string Name { get; init; } = "file.bin";
    public string MimeType { get; init; } = "application/octet-stream";
    public byte[] Bytes { get; init; } = [];
    public string? Text { get; init; }
}

/// <summary>
/// Внутренний нормализованный запрос к любому AI-провайдеру.
/// </summary>
public sealed record AiRequest
{
    public string RequestId { get; init; } = "";
    public string ConversationId { get; init; } = "default";
    public string AgentMode { get; init; } = "normal";
    public string Model { get; init; } = "";
    public string Prompt { get; init; } = "";
    public string SystemPrompt { get; init; } = "";
    public IReadOnlyList<ConversationMessage> History { get; init; } = [];
    public IReadOnlyList<ResolvedAttachment> Attachments { get; init; } = [];
}

/// <summary>
/// Унифицированный результат AI-провайдера.
/// </summary>
public sealed record AiResult
{
    public string Content { get; init; } = "";
    public string Provider { get; init; } = "";
    public string Model { get; init; } = "";
    public AiUsage? Usage { get; init; }
}

/// <summary>
/// Необязательная статистика использования токенов.
/// </summary>
public sealed record AiUsage
{
    public long? InputTokens { get; init; }
    public long? OutputTokens { get; init; }
    public long? TotalTokens { get; init; }
}
