using AiBridge.Worker.Ai;
using AiBridge.Worker.Config;
using AiBridge.Worker.Models;
using AiBridge.Worker.Storage;

namespace AiBridge.Worker.Services;

/// <summary>
/// Основной цикл доставки: захватывает requests на Яндекс.Диске, вызывает AI и публикует responses.
/// </summary>
/// <remarks>
/// Перемещение request в processing используется как распределённая блокировка между экземплярами Worker.
/// </remarks>
public sealed class WorkerLoop(
    AppOptions options,
    YandexDiskClient disk,
    IAiProvider provider)
{
    private readonly string _root = options.Worker.RootPath.TrimEnd('/');
    private string Requests => $"{_root}/requests";
    private string Processing => $"{_root}/processing";
    private string Responses => $"{_root}/responses";
    private string Archive => $"{_root}/archive";
    private string Failed => $"{_root}/failed";
    private string Conversations => $"{_root}/conversations";
    private string Attachments => $"{_root}/attachments";
    private string Sessions => $"{_root}/sessions";

    /// <summary>
    /// Создаёт структуру каталогов и опрашивает очередь до отмены процесса.
    /// </summary>
    public async Task RunAsync(CancellationToken cancellationToken)
    {
        await EnsureStructureAsync(cancellationToken);
        var conversationStore = new ConversationStore(
            disk,
            Conversations,
            options.Worker.MaxConversationMessages);
        var attachmentResolver = new AttachmentResolver(
            disk,
            options.Worker.MaxTextAttachmentBytes);

        Console.WriteLine($"Worker запущен. Провайдер: {provider.Name}");
        Console.WriteLine($"Проверяю {Requests} каждые {options.Worker.PollIntervalMs} мс. Ctrl+C — остановить.\n");

        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                var files = await disk.ListAsync(
                    Requests,
                    options.Worker.MaxRequestsPerPoll,
                    cancellationToken);

                foreach (var file in files.Where(f =>
                             f.Type == "file" && f.Name.EndsWith(".json", StringComparison.OrdinalIgnoreCase)))
                {
                    await ProcessOneAsync(file, conversationStore, attachmentResolver, cancellationToken);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[{DateTimeOffset.Now:T}] Ошибка цикла: {ex.Message}");
            }

            await Task.Delay(options.Worker.PollIntervalMs, cancellationToken);
        }
    }

    private async Task ProcessOneAsync(
        DiskResource file,
        ConversationStore conversationStore,
        AttachmentResolver attachmentResolver,
        CancellationToken cancellationToken)
    {
        var processingPath = $"{Processing}/{file.Name}";
        // Только один Worker сможет переместить файл без overwrite; остальные безопасно пропустят уже захваченный request.
        if (!await disk.TryMoveAsync(file.Path, processingPath, overwrite: false, cancellationToken))
            return;

        BridgeRequest? request = null;
        try
        {
            request = await WaitAndDownloadAsync<BridgeRequest>(processingPath, cancellationToken);
            ValidateRequest(request);
            Console.WriteLine($"[{DateTimeOffset.Now:T}] {request.ClientId}: {request.Prompt.Truncate(90)}");

            var conversation = await conversationStore.LoadAsync(request.ConversationId, cancellationToken);
            var attachments = await attachmentResolver.ResolveAsync(request.Attachments, cancellationToken);
            var aiResult = await provider.CompleteAsync(new AiRequest
            {
                RequestId = request.Id,
                ConversationId = request.ConversationId,
                AgentMode = request.AgentMode,
                Model = request.Model,
                Prompt = request.Prompt,
                SystemPrompt = options.AI.SystemPrompt,
                History = conversation.Messages,
                Attachments = attachments
            }, cancellationToken);

            Console.WriteLine($"[{DateTimeOffset.Now:T}] Codex завершил вычисление, сохраняю ответ...");
            var response = new BridgeResponse
            {
                Id = request.Id,
                Status = "completed",
                Content = aiResult.Content,
                Provider = aiResult.Provider,
                Model = aiResult.Model,
                Usage = aiResult.Usage
            };

            await disk.UploadJsonAsync($"{Responses}/{request.Id}.json", response, cancellationToken);
            Console.WriteLine($"[{DateTimeOffset.Now:T}] Ответ записан в {Responses}/{request.Id}.json");
            await conversationStore.SaveExchangeAsync(
                conversation,
                request.Prompt,
                aiResult.Content,
                request.ChatTitle,
                aiResult.Model,
                cancellationToken);
            Console.WriteLine($"[{DateTimeOffset.Now:T}] Контекст диалога сохранён");
            await disk.TryMoveAsync(
                processingPath,
                $"{Archive}/{request.Id}.request.json",
                overwrite: true,
                cancellationToken);

            Console.WriteLine($"[{DateTimeOffset.Now:T}] Ответ готов: {request.Id}");
        }
        catch (Exception ex)
        {
            var id = request?.Id ?? Path.GetFileNameWithoutExtension(file.Name);
            Console.WriteLine($"[{DateTimeOffset.Now:T}] Ошибка запроса {id}: {ex.Message}");
            var errorResponse = new BridgeResponse
            {
                Id = id,
                Status = "error",
                Error = ex.Message,
                Provider = provider.Name
            };
            try
            {
                await disk.UploadJsonAsync($"{Responses}/{id}.json", errorResponse, cancellationToken);
                await disk.TryMoveAsync(
                    processingPath,
                    $"{Failed}/{id}.request.json",
                    overwrite: true,
                    cancellationToken);
            }
            catch (Exception secondary)
            {
                Console.WriteLine($"Не удалось записать ошибку на Диск: {secondary.Message}");
            }
        }
    }

    // API удалённого хранилища может не сразу показать только что перемещённый ресурс.
    private async Task<T> WaitAndDownloadAsync<T>(string path, CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 20; attempt++)
        {
            if (await disk.ExistsAsync(path, cancellationToken))
                return await disk.DownloadJsonAsync<T>(path, cancellationToken);
            await Task.Delay(250, cancellationToken);
        }
        throw new TimeoutException($"Перемещённый файл не появился: {path}");
    }

    /// <summary>
    /// Гарантирует наличие всех каталогов протокола перед началом polling.
    /// </summary>
    private async Task EnsureStructureAsync(CancellationToken cancellationToken)
    {
        foreach (var path in new[]
                 {
                     _root, Requests, Processing, Responses, Attachments, Archive, Failed, Conversations, Sessions
                 })
        {
            await disk.EnsureDirectoryAsync(path, cancellationToken);
        }
    }

    /// <summary>
    /// Отбрасывает несовместимый, безымянный или пустой транспортный request.
    /// </summary>
    private static void ValidateRequest(BridgeRequest request)
    {
        if (request.Version != 1)
            throw new InvalidOperationException($"Неподдерживаемая версия протокола: {request.Version}");
        if (string.IsNullOrWhiteSpace(request.Id))
            throw new InvalidOperationException("В запросе отсутствует id.");
        if (string.IsNullOrWhiteSpace(request.Prompt) && request.Attachments.Count == 0)
            throw new InvalidOperationException("Запрос пуст.");
    }
}

internal static class StringExtensions
{
    public static string Truncate(this string value, int max) =>
        value.Length <= max ? value : value[..max] + "…";
}
