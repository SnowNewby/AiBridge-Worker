using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using AiBridge.Worker.Config;
using AiBridge.Worker.Models;

namespace AiBridge.Worker.Ai;

/// <summary>
/// Провайдер Chat Completions-совместимого API. Подходит для DeepSeek, OpenRouter, LM Studio и Ollama.
/// </summary>
public sealed class OpenAiCompatibleProvider(
    HttpClient http,
    string apiKey,
    AiOptions options) : IAiProvider
{
    public string Name => "openai-compatible";

    /// <summary>
    /// Отправляет историю и prompt, затем нормализует content и usage.
    /// </summary>
    public async Task<AiResult> CompleteAsync(AiRequest request, CancellationToken cancellationToken)
    {
        var messages = new List<object>
        {
            new { role = "system", content = request.SystemPrompt }
        };
        messages.AddRange(request.History.Select(m => (object)new { role = m.Role, content = m.Content }));
        messages.Add(new { role = "user", content = BuildPrompt(request) });

        var payload = new
        {
            model = options.OpenAICompatible.Model,
            messages,
            stream = false
        };

        using var httpRequest = new HttpRequestMessage(
            HttpMethod.Post,
            options.OpenAICompatible.BaseUrl.TrimEnd('/') + "/chat/completions");
        if (!string.IsNullOrWhiteSpace(apiKey))
            httpRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        httpRequest.Content = new StringContent(
            JsonSerializer.Serialize(payload, JsonDefaults.Options),
            Encoding.UTF8,
            "application/json");

        using var response = await http.SendAsync(httpRequest, cancellationToken);
        var json = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"OpenAI-compatible API: HTTP {(int)response.StatusCode}: {json}");

        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        var content = root.GetProperty("choices")[0].GetProperty("message").GetProperty("content").GetString();
        if (string.IsNullOrWhiteSpace(content))
            throw new InvalidOperationException("Совместимый API вернул пустой ответ.");

        return new AiResult
        {
            Content = content,
            Provider = Name,
            Model = root.TryGetProperty("model", out var model)
                ? model.GetString() ?? options.OpenAICompatible.Model
                : options.OpenAICompatible.Model,
            Usage = ExtractUsage(root)
        };
    }

    private static string BuildPrompt(AiRequest request)
    {
        var builder = new StringBuilder(request.Prompt);
        foreach (var attachment in request.Attachments)
        {
            builder.AppendLine();
            builder.AppendLine();
            builder.AppendLine($"--- Вложение: {attachment.Name} ({attachment.MimeType}) ---");
            builder.AppendLine(attachment.Text ?? "[Бинарный файл: содержимое не включено в текстовый запрос]");
            builder.AppendLine($"--- Конец вложения: {attachment.Name} ---");
        }
        return builder.ToString();
    }

    private static AiUsage? ExtractUsage(JsonElement root)
    {
        if (!root.TryGetProperty("usage", out var usage)) return null;
        long? input = usage.TryGetProperty("prompt_tokens", out var i) ? i.GetInt64() : null;
        long? output = usage.TryGetProperty("completion_tokens", out var o) ? o.GetInt64() : null;
        long? total = usage.TryGetProperty("total_tokens", out var t) ? t.GetInt64() : null;
        return new AiUsage { InputTokens = input, OutputTokens = output, TotalTokens = total };
    }
}
