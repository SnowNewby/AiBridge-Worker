using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using AiBridge.Worker.Config;

namespace AiBridge.Worker.Storage;

/// <summary>
/// Нормализованное описание файла или каталога из листинга Яндекс.Диска.
/// </summary>
public sealed record DiskResource(string Name, string Path, string Type, long Size);

/// <summary>Низкоуровневая авторизованная обёртка REST API Яндекс.Диска.</summary>
public sealed class YandexDiskClient(HttpClient http, string accessToken)
{
    private const string ApiBase = "https://cloud-api.yandex.net/v1/disk";

    /// <summary>
    /// Создаёт каталог, считая уже существующий успешным результатом.
    /// </summary>
    public async Task EnsureDirectoryAsync(string path, CancellationToken cancellationToken)
    {
        if (await ExistsAsync(path, cancellationToken)) return;
        using var request = CreateRequest(HttpMethod.Put, $"/resources?path={Uri.EscapeDataString(path)}");
        using var response = await http.SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode && response.StatusCode != System.Net.HttpStatusCode.Conflict)
            throw await BuildErrorAsync("создание папки", response, cancellationToken);
    }

    /// <summary>
    /// Проверяет существование ресурса без скачивания содержимого.
    /// </summary>
    public async Task<bool> ExistsAsync(string path, CancellationToken cancellationToken)
    {
        using var request = CreateRequest(HttpMethod.Get,
            $"/resources?path={Uri.EscapeDataString(path)}&fields=path");
        using var response = await http.SendAsync(request, cancellationToken);
        if (response.StatusCode == System.Net.HttpStatusCode.NotFound) return false;
        if (!response.IsSuccessStatusCode)
            throw await BuildErrorAsync("проверка ресурса", response, cancellationToken);
        return true;
    }

    public async Task<IReadOnlyList<DiskResource>> ListAsync(
        string path,
        int limit,
        CancellationToken cancellationToken)
    {
        var url = $"/resources?path={Uri.EscapeDataString(path)}" +
                  $"&limit={limit}&sort=created&fields=_embedded.items.name,_embedded.items.path,_embedded.items.type,_embedded.items.size";
        using var request = CreateRequest(HttpMethod.Get, url);
        using var response = await http.SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode)
            throw await BuildErrorAsync("получение списка файлов", response, cancellationToken);

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
        if (!document.RootElement.TryGetProperty("_embedded", out var embedded) ||
            !embedded.TryGetProperty("items", out var items)) return [];

        var result = new List<DiskResource>();
        foreach (var item in items.EnumerateArray())
        {
            result.Add(new DiskResource(
                item.TryGetProperty("name", out var name) ? name.GetString() ?? "" : "",
                item.TryGetProperty("path", out var resourcePath) ? NormalizeDiskPath(resourcePath.GetString()) : "",
                item.TryGetProperty("type", out var type) ? type.GetString() ?? "" : "",
                item.TryGetProperty("size", out var size) ? size.GetInt64() : 0));
        }
        return result;
    }

    /// <summary>
    /// Получает download URL и скачивает содержимое файла.
    /// </summary>
    public async Task<byte[]> DownloadBytesAsync(string path, CancellationToken cancellationToken)
    {
        var href = await GetLinkAsync("download", path, cancellationToken);
        using var response = await http.GetAsync(href, cancellationToken);
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"Скачивание {path}: HTTP {(int)response.StatusCode}");
        return await response.Content.ReadAsByteArrayAsync(cancellationToken);
    }

    /// <summary>
    /// Скачивает и десериализует JSON общими настройками протокола.
    /// </summary>
    public async Task<T> DownloadJsonAsync<T>(string path, CancellationToken cancellationToken)
    {
        var bytes = await DownloadBytesAsync(path, cancellationToken);
        return JsonSerializer.Deserialize<T>(bytes, JsonDefaults.Options)
               ?? throw new InvalidOperationException($"Файл {path} содержит некорректный JSON.");
    }

    /// <summary>
    /// Сериализует JSON, получает upload URL и заменяет целевой файл.
    /// </summary>
    public async Task UploadJsonAsync<T>(string path, T value, CancellationToken cancellationToken)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(value, JsonDefaults.Options);
        await UploadBytesAsync(path, bytes, "application/json; charset=utf-8", cancellationToken);
    }

    public async Task UploadBytesAsync(
        string path,
        byte[] bytes,
        string contentType,
        CancellationToken cancellationToken)
    {
        var href = await GetLinkAsync("upload", path, cancellationToken, overwrite: true);
        using var request = new HttpRequestMessage(HttpMethod.Put, href)
        {
            Content = new ByteArrayContent(bytes)
        };
        request.Content.Headers.ContentType = MediaTypeHeaderValue.Parse(contentType);
        using var response = await http.SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"Загрузка {path}: HTTP {(int)response.StatusCode}");
    }

    public async Task<bool> TryMoveAsync(
        string from,
        string to,
        bool overwrite,
        CancellationToken cancellationToken)
    {
        var url = $"/resources/move?from={Uri.EscapeDataString(from)}&path={Uri.EscapeDataString(to)}&overwrite={overwrite.ToString().ToLowerInvariant()}";
        using var request = CreateRequest(HttpMethod.Post, url);
        using var response = await http.SendAsync(request, cancellationToken);
        if (response.StatusCode is System.Net.HttpStatusCode.Conflict or System.Net.HttpStatusCode.NotFound)
            return false;
        if (!response.IsSuccessStatusCode && response.StatusCode != System.Net.HttpStatusCode.Accepted)
            throw await BuildErrorAsync("перемещение файла", response, cancellationToken);
        return true;
    }

    /// <summary>
    /// Удаляет ресурс; отсутствие файла не считается ошибкой.
    /// </summary>
    public async Task DeleteAsync(string path, CancellationToken cancellationToken)
    {
        using var request = CreateRequest(HttpMethod.Delete,
            $"/resources?path={Uri.EscapeDataString(path)}&permanently=true");
        using var response = await http.SendAsync(request, cancellationToken);
        if (response.StatusCode == System.Net.HttpStatusCode.NotFound) return;
        if (!response.IsSuccessStatusCode && response.StatusCode != System.Net.HttpStatusCode.Accepted)
            throw await BuildErrorAsync("удаление файла", response, cancellationToken);
    }

    private async Task<string> GetLinkAsync(
        string action,
        string path,
        CancellationToken cancellationToken,
        bool overwrite = false)
    {
        var suffix = action == "upload"
            ? $"&overwrite={overwrite.ToString().ToLowerInvariant()}"
            : "";
        using var request = CreateRequest(HttpMethod.Get,
            $"/resources/{action}?path={Uri.EscapeDataString(path)}{suffix}");
        using var response = await http.SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode)
            throw await BuildErrorAsync($"получение ссылки {action}", response, cancellationToken);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
        return document.RootElement.GetProperty("href").GetString()
               ?? throw new InvalidOperationException("Яндекс.Диск не вернул href.");
    }

    private HttpRequestMessage CreateRequest(HttpMethod method, string relativeUrl)
    {
        var request = new HttpRequestMessage(method, ApiBase + relativeUrl);
        request.Headers.Authorization = new AuthenticationHeaderValue("OAuth", accessToken);
        return request;
    }

    private static async Task<Exception> BuildErrorAsync(
        string operation,
        HttpResponseMessage response,
        CancellationToken cancellationToken)
    {
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        return new InvalidOperationException(
            $"Яндекс.Диск: {operation}, HTTP {(int)response.StatusCode} {response.ReasonPhrase}. {body}");
    }

    private static string NormalizeDiskPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return "";
        return path.StartsWith("disk:", StringComparison.OrdinalIgnoreCase) ? path[5..] : path;
    }
}
