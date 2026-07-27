using System.Text;
using AiBridge.Worker.Config;
using AiBridge.Worker.Models;
using AiBridge.Worker.Storage;

namespace AiBridge.Worker.Services;

/// <summary>
/// Скачивает вложения и создаёт безопасное текстовое представление для модели.
/// </summary>
public sealed class AttachmentResolver(YandexDiskClient disk, int maxTextBytes)
{
    private static readonly HashSet<string> TextExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".txt", ".md", ".json", ".xml", ".yaml", ".yml", ".csv",
        ".cs", ".csproj", ".sln", ".axaml", ".xaml", ".js", ".ts", ".tsx", ".jsx",
        ".html", ".css", ".py", ".java", ".cpp", ".c", ".h", ".hpp", ".sql",
        ".sh", ".ps1", ".toml", ".ini", ".log"
    };

    /// <summary>
    /// Возвращает bytes каждого файла и UTF-8 text только для распознанных текстовых типов в пределах лимита.
    /// </summary>
    public async Task<IReadOnlyList<ResolvedAttachment>> ResolveAsync(
        IReadOnlyList<BridgeAttachment> attachments,
        CancellationToken cancellationToken)
    {
        var result = new List<ResolvedAttachment>();
        foreach (var item in attachments)
        {
            var bytes = await disk.DownloadBytesAsync(item.Path, cancellationToken);
            string? text = null;
            if (IsText(item) && bytes.Length <= maxTextBytes)
                text = Encoding.UTF8.GetString(bytes);
            else if (IsText(item))
                text = $"[Файл слишком большой: {bytes.Length} байт, лимит {maxTextBytes} байт]";

            result.Add(new ResolvedAttachment
            {
                Name = item.Name,
                MimeType = item.Type,
                Bytes = bytes,
                Text = text
            });
        }
        return result;
    }

    /// <summary>
    /// Определяет текст по MIME type либо белому списку расширений.
    /// </summary>
    private static bool IsText(BridgeAttachment item) =>
        item.Type.StartsWith("text/", StringComparison.OrdinalIgnoreCase) ||
        item.Type.Contains("json", StringComparison.OrdinalIgnoreCase) ||
        item.Type.Contains("xml", StringComparison.OrdinalIgnoreCase) ||
        TextExtensions.Contains(Path.GetExtension(item.Name));
}
