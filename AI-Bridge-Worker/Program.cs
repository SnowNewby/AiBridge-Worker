using AiBridge.Worker;
using AiBridge.Worker.Ai;
using AiBridge.Worker.Config;
using AiBridge.Worker.Services;
using AiBridge.Worker.Storage;

Console.OutputEncoding = System.Text.Encoding.UTF8;
Console.WriteLine($"AI Bridge Worker {AppVersion.Current} — Codex CLI\n");

using var cancellation = new CancellationTokenSource();
Console.CancelKeyPress += (_, args) =>
{
    args.Cancel = true;
    cancellation.Cancel();
};

try
{
    // Конфигурация намеренно читается рядом с исполняемым файлом: это одинаково
    // работает для обычной публикации, systemd и контейнера.
    var baseDirectory = AppContext.BaseDirectory;
    var settingsPath = Path.Combine(baseDirectory, "appsettings.json");
    var options = await AppOptions.LoadAsync(settingsPath, cancellation.Token);
    AppSecrets.Load(options.YandexOAuth);
    var stateStore = new LocalStateStore();
    var state = await stateStore.LoadAsync(cancellation.Token);

    using var http = new HttpClient
    {
        Timeout = TimeSpan.FromMinutes(10)
    };
    http.DefaultRequestHeaders.UserAgent.ParseAdd($"AI-Bridge-Worker/{AppVersion.Current}");

    // Локальное состояние хранит обновляемые токены отдельно от appsettings.json.
    var oauth = new YandexOAuthService(http, stateStore);
    state = await oauth.EnsureAuthorizedAsync(state, cancellation.Token);

    var providerName = options.AI.Provider.Trim().ToLowerInvariant();
    state = await EnsureProviderKeyAsync(providerName, options, state, stateStore, cancellation.Token);

    var disk = new YandexDiskClient(
        http,
        state.YandexAccessToken ?? throw new InvalidOperationException("Нет токена Яндекс.Диска."));

    // После этой точки основной цикл не зависит от конкретного AI-провайдера.
    IAiProvider provider = providerName switch
    {
        "codex-cli" => new CodexRouterProvider(options.AI, disk, options.Worker.RootPath),
        "openai-responses" => new OpenAiResponsesProvider(
            http,
            FirstNonEmpty(Environment.GetEnvironmentVariable("OPENAI_API_KEY"), options.AI.OpenAI.ApiKey, state.OpenAiApiKey),
            options.AI),
        "openai-compatible" => new OpenAiCompatibleProvider(
            http,
            FirstNonEmpty(Environment.GetEnvironmentVariable("AI_COMPATIBLE_API_KEY"), options.AI.OpenAICompatible.ApiKey, state.CompatibleApiKey),
            options.AI),
        _ => throw new InvalidOperationException(
            $"Неизвестный AI.Provider: {options.AI.Provider}. Допустимо: codex-cli, openai-responses, openai-compatible")
    };

    await using var providerLifetime = provider as IAsyncDisposable;
    var worker = new WorkerLoop(options, disk, provider);
    await worker.RunAsync(cancellation.Token);
}
catch (OperationCanceledException)
{
    Console.WriteLine("Worker остановлен.");
}
catch (Exception ex)
{
    Console.Error.WriteLine($"Критическая ошибка: {ex.Message}");
    Console.Error.WriteLine(ex);
    Environment.ExitCode = 1;
}

static string FirstNonEmpty(params string?[] values) =>
    values.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value))?.Trim() ?? "";

static async Task<LocalState> EnsureProviderKeyAsync(
    string providerName,
    AppOptions options,
    LocalState state,
    LocalStateStore store,
    CancellationToken cancellationToken)
{
    // Codex CLI использует собственную авторизацию; HTTP-провайдерам требуется
    // ключ из окружения, конфигурации или локального защищаемого пользователем state.
    if (providerName == "codex-cli")
        return state;

    if (providerName == "openai-responses")
    {
        var existing = FirstNonEmpty(
            Environment.GetEnvironmentVariable("OPENAI_API_KEY"),
            options.AI.OpenAI.ApiKey,
            state.OpenAiApiKey);
        if (!string.IsNullOrWhiteSpace(existing)) return state;

        Console.Write("Вставь OpenAI API key (ввод будет виден): ");
        var key = (Console.ReadLine() ?? "").Trim();
        if (string.IsNullOrWhiteSpace(key))
            throw new InvalidOperationException("OpenAI API key не задан.");
        state = state with { OpenAiApiKey = key };
        await store.SaveAsync(state, cancellationToken);
        return state;
    }

    var compatibleExisting = FirstNonEmpty(
        Environment.GetEnvironmentVariable("AI_COMPATIBLE_API_KEY"),
        options.AI.OpenAICompatible.ApiKey,
        state.CompatibleApiKey);
    if (!string.IsNullOrWhiteSpace(compatibleExisting) ||
        options.AI.OpenAICompatible.BaseUrl.Contains("localhost", StringComparison.OrdinalIgnoreCase) ||
        options.AI.OpenAICompatible.BaseUrl.Contains("127.0.0.1", StringComparison.OrdinalIgnoreCase))
        return state;

    Console.Write("Вставь API key совместимого провайдера (ввод будет виден): ");
    var compatibleKey = (Console.ReadLine() ?? "").Trim();
    if (string.IsNullOrWhiteSpace(compatibleKey))
        throw new InvalidOperationException("API key совместимого провайдера не задан.");
    state = state with { CompatibleApiKey = compatibleKey };
    await store.SaveAsync(state, cancellationToken);
    return state;
}
