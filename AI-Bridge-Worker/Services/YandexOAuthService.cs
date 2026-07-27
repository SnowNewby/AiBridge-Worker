using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using AiBridge.Worker.Config;

namespace AiBridge.Worker.Services;

/// <summary>
/// Получает, обновляет и сохраняет OAuth-токены Яндекс.Диска.
/// </summary>
public sealed class YandexOAuthService(HttpClient http, LocalStateStore stateStore)
{
    private const string RedirectUri = "https://oauth.yandex.ru/verification_code";

    /// <summary>
    /// Возвращает состояние с действующим access token, используя refresh или первичный OAuth flow.
    /// </summary>
    public async Task<LocalState> EnsureAuthorizedAsync(LocalState state, CancellationToken cancellationToken)
    {
        ValidateAppSecrets();

        if (!string.IsNullOrWhiteSpace(state.YandexAccessToken))
        {
            if (state.YandexExpiresAt is null || state.YandexExpiresAt > DateTimeOffset.UtcNow.AddMinutes(5))
                return state;

            if (!string.IsNullOrWhiteSpace(state.YandexRefreshToken))
            {
                try
                {
                    return await RefreshAsync(state, cancellationToken);
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"Не удалось обновить токен Яндекса: {ex.Message}");
                }
            }
        }

        return await AuthorizeWithCodeAsync(state, cancellationToken);
    }

    /// <summary>
    /// Обменивает verification code пользователя на access/refresh token.
    /// </summary>
    private async Task<LocalState> AuthorizeWithCodeAsync(LocalState current, CancellationToken cancellationToken)
    {
        var authUrl = new Uri(
            "https://oauth.yandex.ru/authorize" +
            $"?response_type=code&client_id={Uri.EscapeDataString(AppSecrets.YandexClientId)}" +
            $"&redirect_uri={Uri.EscapeDataString(RedirectUri)}&force_confirm=yes");

        Console.WriteLine("\nОткрой страницу Яндекс OAuth и разреши доступ.");
        Console.WriteLine(authUrl);
        TryOpenBrowser(authUrl.ToString());
        Console.Write("\nВставь код подтверждения со страницы Яндекса: ");
        var code = (Console.ReadLine() ?? "").Trim();
        if (string.IsNullOrWhiteSpace(code))
            throw new InvalidOperationException("Код подтверждения не введён.");

        using var request = new HttpRequestMessage(HttpMethod.Post, "https://oauth.yandex.ru/token");
        request.Headers.Authorization = BuildBasicAuth();
        request.Content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code",
            ["code"] = code,
            ["redirect_uri"] = RedirectUri
        });

        using var response = await http.SendAsync(request, cancellationToken);
        var json = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"Яндекс OAuth вернул HTTP {(int)response.StatusCode}: {json}");

        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        var accessToken = root.GetProperty("access_token").GetString()
                          ?? throw new InvalidOperationException("Яндекс не вернул access_token.");
        var refreshToken = root.TryGetProperty("refresh_token", out var refresh) ? refresh.GetString() : null;
        var expiresIn = root.TryGetProperty("expires_in", out var expires) ? expires.GetInt64() : 31_536_000;

        var state = current with
        {
            YandexAccessToken = accessToken,
            YandexRefreshToken = refreshToken,
            YandexExpiresAt = DateTimeOffset.UtcNow.AddSeconds(expiresIn)
        };
        await stateStore.SaveAsync(state, cancellationToken);
        Console.WriteLine("Авторизация Яндекса выполнена.");
        return state;
    }

    /// <summary>
    /// Обновляет истёкший access token без участия пользователя.
    /// </summary>
    private async Task<LocalState> RefreshAsync(LocalState state, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "https://oauth.yandex.ru/token");
        request.Headers.Authorization = BuildBasicAuth();
        request.Content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "refresh_token",
            ["refresh_token"] = state.YandexRefreshToken!
        });

        using var response = await http.SendAsync(request, cancellationToken);
        var json = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"Обновление токена Яндекса: HTTP {(int)response.StatusCode}: {json}");

        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        var accessToken = root.GetProperty("access_token").GetString()
                          ?? throw new InvalidOperationException("Яндекс не вернул access_token.");
        var refreshToken = root.TryGetProperty("refresh_token", out var refresh)
            ? refresh.GetString()
            : state.YandexRefreshToken;
        var expiresIn = root.TryGetProperty("expires_in", out var expires) ? expires.GetInt64() : 31_536_000;

        var updated = state with
        {
            YandexAccessToken = accessToken,
            YandexRefreshToken = refreshToken,
            YandexExpiresAt = DateTimeOffset.UtcNow.AddSeconds(expiresIn)
        };
        await stateStore.SaveAsync(updated, cancellationToken);
        return updated;
    }

    private static AuthenticationHeaderValue BuildBasicAuth()
    {
        var raw = $"{AppSecrets.YandexClientId}:{AppSecrets.YandexClientSecret}";
        return new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes(raw)));
    }

    private static void ValidateAppSecrets()
    {
        if (string.IsNullOrWhiteSpace(AppSecrets.YandexClientId) ||
            string.IsNullOrWhiteSpace(AppSecrets.YandexClientSecret) ||
            AppSecrets.YandexClientId.Contains("PASTE_YOUR", StringComparison.OrdinalIgnoreCase) ||
            AppSecrets.YandexClientSecret.Contains("PASTE_YOUR", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                "Вставьте YandexOAuth.ClientId и YandexOAuth.ClientSecret в appsettings.json.");
        }
    }

    // Открывыет браузер с OAuth URL и всегда печатает url и может быть открыт вручную.
    private static void TryOpenBrowser(string url)
    {
        try
        {
            Process.Start(new ProcessStartInfo { FileName = url, UseShellExecute = true });
        }
        catch
        {
            Console.WriteLine("Браузер не открылся автоматически. Открой ссылку вручную.");
        }
    }
}
