using AiBridge.Worker.Config;
using AiBridge.Worker.Models;
using AiBridge.Worker.Storage;

namespace AiBridge.Worker.Services;

/// <summary>
/// Хранит ограниченный модельный контекст чатов в JSON-файлах на Яндекс.Диске.
/// </summary>
public sealed class ConversationStore(
    YandexDiskClient disk,
    string conversationsPath,
    int maxMessages)
{
    /// <summary>
    /// Загружает контекст либо создаёт пустой для нового conversationId.
    /// </summary>
    public async Task<ConversationState> LoadAsync(string conversationId, CancellationToken cancellationToken)
    {
        var path = GetPath(conversationId);
        if (!await disk.ExistsAsync(path, cancellationToken))
            return new ConversationState { ConversationId = conversationId };
        return await disk.DownloadJsonAsync<ConversationState>(path, cancellationToken);
    }

    /// <summary>
    /// Добавляет пару user/assistant, обновляет метаданные и обрезает старые сообщения.
    /// </summary>
    public async Task SaveExchangeAsync(
        ConversationState state,
        string userText,
        string assistantText,
        string title,
        string model,
        CancellationToken cancellationToken)
    {
        var messages = state.Messages
            .Append(new ConversationMessage { Role = "user", Content = userText })
            .Append(new ConversationMessage { Role = "assistant", Content = assistantText })
            .TakeLast(Math.Max(2, maxMessages))
            .ToList();

        var updated = state with
        {
            Messages = messages,
            Title = string.IsNullOrWhiteSpace(title) ? state.Title : title.Trim(),
            Model = string.IsNullOrWhiteSpace(model) ? state.Model : model.Trim(),
            UpdatedAt = DateTimeOffset.UtcNow
        };
        await disk.UploadJsonAsync(GetPath(state.ConversationId), updated, cancellationToken);
    }

    // Идентификатор приходит извне, поэтому не используется как путь без очистки.
    private string GetPath(string conversationId)
    {
        var safe = string.Concat(conversationId.Select(ch => char.IsLetterOrDigit(ch) || ch is '-' or '_' ? ch : '_'));
        if (string.IsNullOrWhiteSpace(safe)) safe = "default";
        return $"{conversationsPath}/{safe}.json";
    }
}
