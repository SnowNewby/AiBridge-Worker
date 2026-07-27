using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using AiBridge.Worker.Config;
using AiBridge.Worker.Models;

namespace AiBridge.Worker.Ai;

/// <summary>
/// Провайдер прямого OpenAI Responses API.
/// </summary>
public sealed class OpenAiResponsesProvider(
    HttpClient http,
    string apiKey,
    AiOptions options) : IAiProvider
{
    public string Name => "openai-responses";

    /// <summary>
    /// Отправляет нормализованный запрос и извлекает текст и token usage.
    /// </summary>
    public async Task<AiResult> CompleteAsync(AiRequest request, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(apiKey))
            throw new InvalidOperationException("Не задан OpenAI API key.");

        var input = new List<object>();
        foreach (var message in request.History)
            input.Add(new { role = message.Role, content = message.Content });

        var currentContent = new List<object>
        {
            new { type = "input_text", text = BuildPromptWithTextAttachments(request) }
        };

        foreach (var attachment in request.Attachments.Where(a => a.MimeType.StartsWith("image/", StringComparison.OrdinalIgnoreCase)))
        {
            var base64 = Convert.ToBase64String(attachment.Bytes);
            currentContent.Add(new
            {
                type = "input_image",
                image_url = $"data:{attachment.MimeType};base64,{base64}"
            });
        }

        input.Add(new { role = "user", content = currentContent });

        var payload = new
        {
            model = options.Model,
            instructions = request.SystemPrompt,
            input,
            store = options.OpenAI.StoreResponses
        };

        using var messageRequest = new HttpRequestMessage(
            HttpMethod.Post,
            options.OpenAI.BaseUrl.TrimEnd('/') + "/responses");
        messageRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        messageRequest.Content = new StringContent(
            JsonSerializer.Serialize(payload, JsonDefaults.Options),
            Encoding.UTF8,
            "application/json");

        using var response = await http.SendAsync(messageRequest, cancellationToken);
        var json = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"OpenAI: HTTP {(int)response.StatusCode}: {json}");

        using var document = JsonDocument.Parse(json);
        var content = ExtractOutputText(document.RootElement);
        if (string.IsNullOrWhiteSpace(content))
            throw new InvalidOperationException("OpenAI вернул ответ без output_text.");

        return new AiResult
        {
            Content = content,
            Provider = Name,
            Model = document.RootElement.TryGetProperty("model", out var model)
                ? model.GetString() ?? options.Model
                : options.Model,
            Usage = ExtractUsage(document.RootElement)
        };
    }

    private static string BuildPromptWithTextAttachments(AiRequest request)
    {
        var builder = new StringBuilder(request.Prompt);
        foreach (var attachment in request.Attachments.Where(a => a.Text is not null))
        {
            builder.AppendLine();
            builder.AppendLine();
            builder.AppendLine($"--- Вложение: {attachment.Name} ({attachment.MimeType}) ---");
            builder.AppendLine(attachment.Text);
            builder.AppendLine($"--- Конец вложения: {attachment.Name} ---");
        }
        return builder.ToString();
    }

    private static string ExtractOutputText(JsonElement root)
    {
        if (!root.TryGetProperty("output", out var output) || output.ValueKind != JsonValueKind.Array)
            return "";

        var parts = new List<string>();
        foreach (var item in output.EnumerateArray())
        {
            if (!item.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.Array)
                continue;
            foreach (var block in content.EnumerateArray())
            {
                if (!block.TryGetProperty("type", out var type) || type.GetString() != "output_text")
                    continue;
                if (block.TryGetProperty("text", out var text) && !string.IsNullOrWhiteSpace(text.GetString()))
                    parts.Add(text.GetString()!);
            }
        }
        return string.Join("\n", parts);
    }

    private static AiUsage? ExtractUsage(JsonElement root)
    {
        if (!root.TryGetProperty("usage", out var usage)) return null;
        long? input = usage.TryGetProperty("input_tokens", out var i) ? i.GetInt64() : null;
        long? output = usage.TryGetProperty("output_tokens", out var o) ? o.GetInt64() : null;
        long? total = usage.TryGetProperty("total_tokens", out var t) ? t.GetInt64() : null;
        return new AiUsage { InputTokens = input, OutputTokens = output, TotalTokens = total };
    }
}
