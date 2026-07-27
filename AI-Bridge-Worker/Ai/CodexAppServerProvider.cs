using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using AiBridge.Worker.Config;
using AiBridge.Worker.Models;
using AiBridge.Worker.Storage;

namespace AiBridge.Worker.Ai;

/// <summary>
/// Поддерживает долговременное JSON-RPC-соединение с <c>codex app-server</c>
/// и переводит его поток событий в состояние удалённой сессии на Яндекс.Диске.
/// </summary>
/// <remarks>
/// Один процесс App Server переиспользуется между запросами, а каждому диалогу
/// соответствует отдельный Codex thread. Интерактивные запросы Codex публикуются
/// в <c>status.json</c>, после чего ответ пользователя читается из <c>input.json</c>.
/// </remarks>
public sealed class CodexAppServerProvider : IAiProvider, IAsyncDisposable
{
    private readonly CodexCliOptions _options;
    private readonly YandexDiskClient _disk;
    private readonly string _sessionsPath;
    private readonly SemaphoreSlim _startLock = new(1, 1);
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly ConcurrentDictionary<long, TaskCompletionSource<JsonElement>> _pending = new();
    private readonly ConcurrentDictionary<string, LiveRun> _runsByThread = new();
    private readonly ConcurrentDictionary<string, string> _threadsByConversation = new();
    private readonly ConcurrentDictionary<string, int> _knownHistoryCounts = new();
    private Process? _process;
    private StreamWriter? _input;
    private long _rpcId;

    public CodexAppServerProvider(AiOptions options, YandexDiskClient disk, string rootPath)
    {
        _options = options.CodexCLI;
        _disk = disk;
        _sessionsPath = $"{rootPath.TrimEnd('/')}/sessions";
    }

    public string Name => "codex-app-server";

    /// <summary>
    /// Запускает один ход агента и ожидает его завершения, пользовательского ввода
    /// либо срабатывания общего или неактивного таймаута.
    /// </summary>
    public async Task<AiResult> CompleteAsync(AiRequest request, CancellationToken cancellationToken)
    {
        Console.WriteLine($"[{DateTimeOffset.Now:T}] AppServer: подготовка сессии {request.RequestId}");
        await EnsureStartedAsync(cancellationToken);
        await _disk.EnsureDirectoryAsync(_sessionsPath, cancellationToken);
        var sessionPath = $"{_sessionsPath}/{Safe(request.RequestId)}";
        await _disk.EnsureDirectoryAsync(sessionPath, cancellationToken);
        await _disk.DeleteAsync($"{sessionPath}/input.json", cancellationToken);

        var model = ResolveModel(request.Model);
        var (threadId, newThread) = await GetOrCreateThreadAsync(request, model, cancellationToken);
        Console.WriteLine($"[{DateTimeOffset.Now:T}] AppServer: thread {threadId} ({(newThread ? "new" : "existing")})");
        var run = new LiveRun(request.RequestId, threadId, model, sessionPath, _disk);
        _runsByThread[threadId] = run;
        await run.SetStateAsync("running", "Codex начал работу", cancellationToken);

        var knownHistory = newThread ? 0 : _knownHistoryCounts.GetValueOrDefault(request.ConversationId, 0);
        var prompt = await BuildPromptAsync(request, knownHistory, cancellationToken);
        Console.WriteLine($"[{DateTimeOffset.Now:T}] AppServer: turn/start");
        var turnStart = await SendRequestAsync("turn/start", new
        {
            threadId,
            input = new[] { new { type = "text", text = prompt } },
            model = string.IsNullOrWhiteSpace(model) ? null : model,
            approvalPolicy = "on-request"
        }, cancellationToken);
        var activeTurnId = turnStart.TryGetProperty("turn", out var turnNode) && turnNode.TryGetProperty("id", out var turnIdNode)
            ? turnIdNode.GetString() ?? ""
            : "";

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var timeoutSeconds = Math.Max(30, _options.AgentTimeoutSeconds);
        timeout.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
        try
        {
            Console.WriteLine($"[{DateTimeOffset.Now:T}] AppServer: ход принят, ожидаю события");
            while (!run.Completion.Task.IsCompleted)
            {
                await Task.WhenAny(run.Completion.Task, Task.Delay(1000, timeout.Token));
                if (run.Completion.Task.IsCompleted)
                    break;
                timeout.Token.ThrowIfCancellationRequested();
                var inactivitySeconds = Math.Max(15, _options.AgentInactivityTimeoutSeconds);
                if (!run.IsWaitingForUser && DateTimeOffset.UtcNow - run.LastActivity > TimeSpan.FromSeconds(inactivitySeconds))
                    throw new AgentInactivityException(inactivitySeconds);
            }
            var content = await run.Completion.Task;
            await run.SetStateAsync("completed", "Готово", cancellationToken);
            _knownHistoryCounts[request.ConversationId] = request.History.Count + 2;
            return new AiResult
            {
                Content = string.IsNullOrWhiteSpace(content) ? "Готово." : content.Trim(),
                Provider = Name,
                Model = string.IsNullOrWhiteSpace(model) ? "codex/default" : model
            };
        }
        catch (AgentInactivityException ex)
        {
            await InterruptTurnAsync(threadId, activeTurnId);
            await run.SetStateAsync("failed", $"Codex не присылал событий {ex.Seconds} секунд; ход остановлен", CancellationToken.None);
            throw new TimeoutException($"Codex не присылал событий {ex.Seconds} секунд. Ход принудительно остановлен.");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            await InterruptTurnAsync(threadId, activeTurnId);
            await run.SetStateAsync("failed", "Превышено время ожидания Codex; ход принудительно остановлен", CancellationToken.None);
            throw new TimeoutException($"Codex App Server не завершил ход за {timeoutSeconds} секунд.");
        }
        finally
        {
            run.Stop();
            _runsByThread.TryRemove(threadId, out _);
        }
    }

    // Двойная проверка под блокировкой не позволяет параллельным запросам
    // запустить несколько процессов App Server и смешать их JSON-RPC-потоки.
    private async Task EnsureStartedAsync(CancellationToken cancellationToken)
    {
        if (_process is { HasExited: false }) return;
        await _startLock.WaitAsync(cancellationToken);
        try
        {
            if (_process is { HasExited: false }) return;
            var start = new ProcessStartInfo
            {
                FileName = ResolveExecutable(_options.ExecutablePath),
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                StandardInputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
                StandardOutputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)
            };
            start.ArgumentList.Add("app-server");
            start.ArgumentList.Add("--stdio");
            _process = new Process { StartInfo = start };
            if (!_process.Start()) throw new InvalidOperationException("Не удалось запустить codex app-server.");
            _input = _process.StandardInput;
            _ = Task.Run(() => ReadLoopAsync(_process.StandardOutput));
            _ = Task.Run(() => DrainErrorsAsync(_process.StandardError));
            await SendRequestAsync("initialize", new
            {
                clientInfo = new { name = "ai-bridge-worker", title = "AI Bridge Worker", version = AppVersion.Current },
                capabilities = new { experimentalApi = true }
            }, cancellationToken);
            await SendNotificationAsync("initialized", new { }, cancellationToken);
            Console.WriteLine($"[{DateTimeOffset.Now:T}] AppServer: initialize OK, PID {_process.Id}");
        }
        finally { _startLock.Release(); }
    }

    // Thread сохраняет контекст Codex между ходами одного ConversationId.
    private async Task<(string ThreadId, bool Created)> GetOrCreateThreadAsync(AiRequest request, string model, CancellationToken cancellationToken)
    {
        if (_threadsByConversation.TryGetValue(request.ConversationId, out var existing)) return (existing, false);
        var root = Path.GetFullPath(Environment.ExpandEnvironmentVariables(_options.WorkspaceRoot));
        Directory.CreateDirectory(root);
        var result = await SendRequestAsync("thread/start", new
        {
            cwd = root,
            model = string.IsNullOrWhiteSpace(model) ? null : model,
            approvalPolicy = "on-request",
            sandbox = NormalizeSandbox(_options.Sandbox),
            ephemeral = false,
            developerInstructions = request.SystemPrompt
        }, cancellationToken);
        var threadId = result.GetProperty("thread").GetProperty("id").GetString()
                       ?? throw new InvalidOperationException("App Server не вернул thread.id.");
        _threadsByConversation[request.ConversationId] = threadId;
        return (threadId, true);
    }

    // Каждый исходящий RPC связывается с TaskCompletionSource по числовому id;
    // ReadLoopAsync завершит именно эту задачу, когда придёт ответ сервера.
    private async Task<JsonElement> SendRequestAsync(string method, object parameters, CancellationToken cancellationToken)
    {
        var id = Interlocked.Increment(ref _rpcId);
        var completion = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = completion;
        await WriteAsync(new { jsonrpc = "2.0", id, method, @params = parameters }, cancellationToken);
        using var registration = cancellationToken.Register(() => completion.TrySetCanceled(cancellationToken));
        try { return await completion.Task; }
        finally { _pending.TryRemove(id, out _); }
    }

    private Task SendNotificationAsync(string method, object parameters, CancellationToken cancellationToken) =>
        WriteAsync(new { jsonrpc = "2.0", method, @params = parameters }, cancellationToken);

    // Запись сериализована, поскольку два склеенных JSON-объекта повредят
    // построчный stdio-протокол App Server.
    private async Task WriteAsync(object payload, CancellationToken cancellationToken)
    {
        var line = JsonSerializer.Serialize(payload); // JSON-RPC stdio: строго один компактный объект на строку.
        await _writeLock.WaitAsync(cancellationToken);
        try
        {
            if (_input is null) throw new InvalidOperationException("App Server не запущен.");
            await _input.WriteLineAsync(line.AsMemory(), cancellationToken);
            await _input.FlushAsync(cancellationToken);
        }
        finally { _writeLock.Release(); }
    }

    // Единственный читатель stdout различает ответы на наши RPC, входящие запросы
    // App Server и уведомления о ходе выполнения.
    private async Task ReadLoopAsync(StreamReader reader)
    {
        while (await reader.ReadLineAsync() is { } line)
        {
            try
            {
                using var document = JsonDocument.Parse(line);
                var root = document.RootElement;
                if (root.TryGetProperty("id", out var id) && !root.TryGetProperty("method", out _))
                {
                    if (id.TryGetInt64(out var number) && _pending.TryGetValue(number, out var pending))
                    {
                        if (root.TryGetProperty("error", out var error)) pending.TrySetException(new InvalidOperationException(error.ToString()));
                        else pending.TrySetResult(root.GetProperty("result").Clone());
                    }
                    continue;
                }
                if (!root.TryGetProperty("method", out var methodNode)) continue;
                var method = methodNode.GetString() ?? "";
                var parameters = root.TryGetProperty("params", out var value) ? value.Clone() : default;
                if (root.TryGetProperty("id", out var requestId))
                    _ = Task.Run(() => HandleServerRequestAsync(requestId.Clone(), method, parameters));
                else
                    await HandleNotificationAsync(method, parameters); // Delta-события должны сохранять порядок JSONL-потока.
            }
            catch { /* Некорректная строка не должна останавливать поток событий. */ }
        }
        var exception = new InvalidOperationException("Codex App Server завершил поток вывода.");
        foreach (var pending in _pending.Values) pending.TrySetException(exception);
        foreach (var run in _runsByThread.Values) run.Completion.TrySetException(exception);
    }

    // Уведомления преобразуются в живой текст ассистента, терминальный вывод
    // и понятное состояние, которое отображает плагин.
    private async Task HandleNotificationAsync(string method, JsonElement parameters)
    {
        var threadId = GetString(parameters, "threadId");
        if (string.IsNullOrWhiteSpace(threadId) || !_runsByThread.TryGetValue(threadId, out var run)) return;
        switch (method)
        {
            case "item/started":
                if (parameters.TryGetProperty("item", out var startedItem))
                {
                    var type = GetString(startedItem, "type");
                    if (type == "commandExecution")
                    {
                        var command = GetString(startedItem, "command");
                        if (!string.IsNullOrWhiteSpace(command)) run.AppendTerminal($"$ {command}\n");
                        await run.SetStateAsync("running", "Выполняю команду…", CancellationToken.None);
                    }
                    else if (type == "fileChange")
                        await run.SetStateAsync("running", "Изменяю файлы…", CancellationToken.None);
                    else
                        await run.SetStateAsync("running", "Codex работает…", CancellationToken.None);
                }
                break;
            case "item/agentMessage/delta":
                run.AppendAgent(GetString(parameters, "delta"));
                await run.SetStateAsync("running", "Codex пишет ответ…", CancellationToken.None);
                break;
            case "item/commandExecution/outputDelta":
            case "command/exec/outputDelta":
            case "process/outputDelta":
                var outputDelta = GetString(parameters, "delta");
                run.AppendTerminal(outputDelta);
                await run.SetStateAsync("running", "Выполняю команду…", CancellationToken.None);
                if (LooksLikeSudoPasswordPrompt(outputDelta) && run.TryBeginSudoGuard())
                {
                    var turnId = GetString(parameters, "turnId");
                    _ = Task.Run(() => HandleSudoPromptAsync(run, threadId, turnId));
                }
                break;
            case "item/commandExecution/terminalInteraction":
                run.AppendTerminal(GetString(parameters, "stdin"));
                break;
            case "turn/plan/updated":
                await run.SetStateAsync("running", "Обновляю план…", CancellationToken.None);
                break;
            case "item/fileChange/outputDelta":
            case "item/fileChange/patchUpdated":
                await run.SetStateAsync("running", "Изменяю файлы…", CancellationToken.None);
                break;
            case "turn/completed":
                Console.WriteLine($"[{DateTimeOffset.Now:T}] AppServer: turn/completed");
                run.Completion.TrySetResult(run.AgentText);
                break;
            case "error":
                run.Completion.TrySetException(new InvalidOperationException(parameters.ToString()));
                break;
        }
    }

    // Прерывание ограничено пятью секундами: аварийная защита сама не должна зависнуть.
    private async Task InterruptTurnAsync(string threadId, string turnId)
    {
        if (string.IsNullOrWhiteSpace(turnId)) return;
        using var interruptTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try { await SendRequestAsync("turn/interrupt", new { threadId, turnId }, interruptTimeout.Token); }
        catch { /* Защита не должна зависнуть, если App Server перестал отвечать. */ }
    }

    // Пароль sudo никогда не передаётся через транспорт. Обнаруженный запрос пароля
    // превращается в безопасное уведомление и принудительную остановку хода.
    private async Task HandleSudoPromptAsync(LiveRun run, string threadId, string turnId)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(Math.Max(10, _options.SudoPromptTimeoutSeconds)));
        try
        {
            await run.AskAsync(new
            {
                kind = "approval",
                prompt = "Команда sudo запросила пароль. Передавать пароль через Яндекс.Диск небезопасно. Ход будет отменён.",
                choices = new[] { new { value = "1", aliases = new[] { "n", "cancel", "отмена" }, label = "Отменить команду" } }
            }, timeout.Token);
        }
        catch (OperationCanceledException) { }

        try
        {
            if (!string.IsNullOrWhiteSpace(turnId))
                await SendRequestAsync("turn/interrupt", new { threadId, turnId }, CancellationToken.None);
            run.AppendAgent("\n\nКоманда остановлена: sudo запросил пароль. Используйте разрешённое действие broker или sudo -n.");
            await run.SetStateAsync("cancelled", "Команда sudo остановлена", CancellationToken.None);
        }
        catch (Exception ex) { run.Completion.TrySetException(ex); }
    }

    private static bool LooksLikeSudoPasswordPrompt(string value)
    {
        var text = value.ToLowerInvariant();
        return text.Contains("[sudo] password") || text.Contains("password for ") ||
               text.Contains("пароль для") || text.Contains("a password is required");
    }

    // Входящие JSON-RPC-запросы требуют ответа Worker: подтверждения команды,
    // выдачи разрешений либо ответа на вопрос request_user_input.
    private async Task HandleServerRequestAsync(JsonElement rpcId, string method, JsonElement parameters)
    {
        var threadId = GetString(parameters, "threadId");
        if (!_runsByThread.TryGetValue(threadId, out var run))
        {
            await RespondErrorAsync(rpcId, -32602, "Сессия AI Bridge не найдена.");
            return;
        }
        try
        {
            object result;
            Console.WriteLine($"[{DateTimeOffset.Now:T}] AppServer: интерактивный запрос {method}");
            if (method is "item/commandExecution/requestApproval" or "item/fileChange/requestApproval")
            {
                var command = parameters.TryGetProperty("command", out var cmd) ? FormatJsonValue(cmd) : "изменение файлов";
                var reason = GetString(parameters, "reason");
                var answer = await run.AskAsync(new
                {
                    kind = "approval",
                    prompt = string.IsNullOrWhiteSpace(reason) ? $"Разрешить: {command}?" : $"{reason}\n\n{command}",
                    choices = new[] {
                        new { value = "1", aliases = new[] { "y", "yes", "да" }, label = "Разрешить" },
                        new { value = "2", aliases = new[] { "n", "no", "нет" }, label = "Отклонить" },
                        new { value = "3", aliases = new[] { "cancel", "отмена" }, label = "Отменить ход" }
                    }
                }, CancellationToken.None);
                result = new { decision = ParseApproval(answer) };
            }
            else if (method == "item/permissions/requestApproval")
            {
                var reason = GetString(parameters, "reason");
                var cwd = GetString(parameters, "cwd");
                var requestedPermissions = parameters.TryGetProperty("permissions", out var permissions)
                    ? permissions.Clone()
                    : JsonSerializer.SerializeToElement(new { });
                var permissionText = FormatPermissionRequest(requestedPermissions);
                var prompt = string.IsNullOrWhiteSpace(reason)
                    ? $"Codex запрашивает дополнительные разрешения.\n\n{permissionText}"
                    : $"{reason}\n\n{permissionText}";
                if (!string.IsNullOrWhiteSpace(cwd))
                    prompt += $"\n\nРабочая папка: {cwd}";

                var answer = await run.AskAsync(new
                {
                    kind = "approval",
                    prompt,
                    choices = new[] {
                        new { value = "1", aliases = new[] { "y", "yes", "да" }, label = "Разрешить на этот ход" },
                        new { value = "2", aliases = new[] { "session", "сессия" }, label = "Разрешить на всю сессию" },
                        new { value = "3", aliases = new[] { "n", "no", "нет", "cancel", "отмена" }, label = "Отклонить" }
                    }
                }, CancellationToken.None);

                var normalized = answer.Trim().ToLowerInvariant();
                if (normalized is "1" or "y" or "yes" or "да")
                {
                    result = new { permissions = requestedPermissions, scope = "turn", strictAutoReview = (bool?)null };
                }
                else if (normalized is "2" or "session" or "сессия")
                {
                    result = new { permissions = requestedPermissions, scope = "session", strictAutoReview = (bool?)null };
                }
                else
                {
                    result = new { permissions = new { }, scope = "turn", strictAutoReview = (bool?)null };
                }
            }
            else if (method == "item/tool/requestUserInput")
            {
                var answers = new Dictionary<string, object>();
                foreach (var question in parameters.GetProperty("questions").EnumerateArray())
                {
                    var id = GetString(question, "id");
                    var options = question.TryGetProperty("options", out var optionNode) && optionNode.ValueKind == JsonValueKind.Array
                        ? optionNode.EnumerateArray().Select((option, index) => new
                        {
                            value = (index + 1).ToString(),
                            aliases = Array.Empty<string>(),
                            label = GetString(option, "label"),
                            description = GetString(option, "description")
                        }).ToArray()
                        : [];
                    var answer = await run.AskAsync(new
                    {
                        kind = options.Length > 0 ? "choice" : "input",
                        prompt = GetString(question, "question"),
                        choices = options
                    }, CancellationToken.None);
                    var selected = options.FirstOrDefault(option => option.value == answer)?.label ?? answer;
                    answers[id] = new { answers = new[] { selected } };
                }
                result = new { answers };
            }
            else
            {
                await RespondErrorAsync(rpcId, -32601, $"Интерактивный запрос {method} пока не поддерживается.");
                return;
            }
            await RespondAsync(rpcId, result);
            await run.SetStateAsync("running", "Codex продолжает работу…", CancellationToken.None);
        }
        catch (Exception ex) { await RespondErrorAsync(rpcId, -32000, ex.Message); }
    }

    private static string FormatPermissionRequest(JsonElement permissions)
    {
        var parts = new List<string>();
        if (permissions.TryGetProperty("network", out var network) &&
            network.ValueKind == JsonValueKind.Object &&
            network.TryGetProperty("enabled", out var enabled) &&
            enabled.ValueKind == JsonValueKind.True)
            parts.Add("• доступ к сети");

        if (permissions.TryGetProperty("fileSystem", out var fileSystem) &&
            fileSystem.ValueKind == JsonValueKind.Object)
        {
            if (fileSystem.TryGetProperty("entries", out var entries) && entries.ValueKind == JsonValueKind.Array)
            {
                foreach (var entry in entries.EnumerateArray())
                {
                    var access = GetString(entry, "access");
                    var path = entry.TryGetProperty("path", out var pathNode) ? FormatJsonValue(pathNode) : "неизвестный путь";
                    parts.Add($"• файловая система ({access}): {path}");
                }
            }
            if (fileSystem.TryGetProperty("read", out var read) && read.ValueKind == JsonValueKind.Array)
                foreach (var path in read.EnumerateArray()) parts.Add($"• чтение: {FormatJsonValue(path)}");
            if (fileSystem.TryGetProperty("write", out var write) && write.ValueKind == JsonValueKind.Array)
                foreach (var path in write.EnumerateArray()) parts.Add($"• запись: {FormatJsonValue(path)}");
        }
        return parts.Count > 0 ? string.Join("\n", parts) : $"• {permissions.GetRawText()}";
    }

    private Task RespondAsync(JsonElement id, object result) => WriteRawResponseAsync(id, new { result });
    private Task RespondErrorAsync(JsonElement id, int code, string message) => WriteRawResponseAsync(id, new { error = new { code, message } });
    private async Task WriteRawResponseAsync(JsonElement id, object body)
    {
        var bodyJson = JsonSerializer.SerializeToElement(body, JsonDefaults.Options);
        var payload = new Dictionary<string, object?> { ["jsonrpc"] = "2.0", ["id"] = id.Clone() };
        foreach (var property in bodyJson.EnumerateObject()) payload[property.Name] = property.Value.Clone();
        await WriteAsync(payload, CancellationToken.None);
    }

    // Для существующего thread передаются только ещё неизвестные ему сообщения.
    // Вложения сохраняются в изолированный каталог запроса внутри workspace.
    private async Task<string> BuildPromptAsync(AiRequest request, int historyStart, CancellationToken cancellationToken)
    {
        var builder = new StringBuilder();
        if (historyStart < request.History.Count)
        {
            builder.AppendLine(historyStart == 0 ? "Восстановленный контекст диалога:" : "Сообщения из обычного режима:");
            foreach (var message in request.History.Skip(historyStart))
                builder.AppendLine($"[{message.Role}] {message.Content}");
            builder.AppendLine();
        }
        builder.AppendLine(request.Prompt.Trim());
        if (request.Attachments.Count > 0)
        {
            var root = Path.GetFullPath(Environment.ExpandEnvironmentVariables(_options.WorkspaceRoot));
            var attachmentDirectory = Path.Combine(root, ".ai-bridge", "app-server", Safe(request.RequestId), "attachments");
            Directory.CreateDirectory(attachmentDirectory);
            foreach (var attachment in request.Attachments)
            {
                var name = Safe(attachment.Name);
                var filePath = Path.Combine(attachmentDirectory, string.IsNullOrWhiteSpace(name) ? "file" : name);
                await File.WriteAllBytesAsync(filePath, attachment.Bytes, cancellationToken);
                builder.AppendLine().AppendLine($"Вложение: {filePath} ({attachment.MimeType})");
                if (attachment.Text is not null) builder.AppendLine(attachment.Text);
            }
        }
        return builder.ToString();
    }

    private string ResolveModel(string requested)
    {
        var model = string.IsNullOrWhiteSpace(requested) ? _options.Model.Trim() : requested.Trim();
        if (!string.IsNullOrWhiteSpace(requested) && _options.AvailableModels.Count > 0 &&
            !_options.AvailableModels.Contains(model, StringComparer.OrdinalIgnoreCase))
            throw new InvalidOperationException($"Модель '{model}' не разрешена настройками Worker.");
        return model;
    }

    private static string ParseApproval(string value) => value.Trim().ToLowerInvariant() switch
    {
        "1" or "y" or "yes" or "да" => "accept",
        "3" or "cancel" or "отмена" => "cancel",
        _ => "decline"
    };

    private static string GetString(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value)
            ? value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : value.ToString()
            : "";
    private static string FormatJsonValue(JsonElement value) => value.ValueKind == JsonValueKind.Array
        ? string.Join(" ", value.EnumerateArray().Select(x => x.ToString())) : value.ToString();
    private static string Safe(string value) => new(value.Select(ch => char.IsLetterOrDigit(ch) || ch is '-' or '_' ? ch : '_').ToArray());
    private static string NormalizeSandbox(string value) => value.Trim().ToLowerInvariant() switch
    {
        "read-only" => "read-only", "workspace-write" => "workspace-write", "danger-full-access" => "danger-full-access", _ => "workspace-write"
    };
    private static string ResolveExecutable(string configured) => Environment.ExpandEnvironmentVariables(configured.Trim());

    private static async Task DrainErrorsAsync(StreamReader reader)
    {
        while (await reader.ReadLineAsync() is { } line)
            if (!string.IsNullOrWhiteSpace(line)) Console.Error.WriteLine($"[codex app-server] {line}");
    }

    /// <summary>
    /// Останавливает App Server вместе с дочерними процессами и освобождает
    /// синхронизационные примитивы провайдера.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        if (_process is { HasExited: false }) { _process.Kill(true); await _process.WaitForExitAsync(); }
        _process?.Dispose(); _startLock.Dispose(); _writeLock.Dispose();
    }

    private sealed class AgentInactivityException(int seconds) : Exception
    {
        public int Seconds { get; } = seconds;
    }

    // Изменяемое состояние одного хода. Класс буферизует потоковые дельты,
    // ограничивает терминальный хвост и координирует обмен через status/input JSON.
    private sealed class LiveRun(string id, string threadId, string model, string path, YandexDiskClient disk)
    {
        private readonly object _gate = new();
        private readonly StringBuilder _agent = new();
        private readonly StringBuilder _terminal = new();
        private readonly SemaphoreSlim _publishLock = new(1, 1);
        private readonly CancellationTokenSource _lifetime = new();
        private DateTimeOffset _lastUpload = DateTimeOffset.MinValue;
        private int _sudoGuardStarted;
        private long _lastActivityTicks = DateTimeOffset.UtcNow.UtcTicks;
        private int _waitingForUser;
        public DateTimeOffset LastActivity => new(Interlocked.Read(ref _lastActivityTicks), TimeSpan.Zero);
        public bool IsWaitingForUser => Volatile.Read(ref _waitingForUser) == 1;
        public TaskCompletionSource<string> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string AgentText { get { lock (_gate) return _agent.ToString(); } }

        public void AppendAgent(string value) { Touch(); lock (_gate) _agent.Append(value); }
        public void AppendTerminal(string value)
        {
            Touch();
            lock (_gate)
            {
                _terminal.Append(value);
                if (_terminal.Length > 24000) _terminal.Remove(0, _terminal.Length - 24000);
            }
        }

        // Частые running-события объединяются, чтобы не перегружать Яндекс.Диск;
        // конечные и интерактивные состояния публикуются без этой задержки.
        public async Task SetStateAsync(string state, string message, CancellationToken cancellationToken, object? interactive = null)
        {
            Touch();
            Volatile.Write(ref _waitingForUser, state == "waitingUserInput" ? 1 : 0);
            await _publishLock.WaitAsync(cancellationToken);
            try
            {
                if (state == "running" && DateTimeOffset.UtcNow - _lastUpload < TimeSpan.FromMilliseconds(700)) return;
                string terminal, agent;
                lock (_gate) { terminal = _terminal.ToString(); agent = _agent.ToString(); }
                await disk.UploadJsonAsync($"{path}/status.json", new
                {
                    version = 1, id, threadId, model, state, message, terminal, agent, interactive,
                    updatedAt = DateTimeOffset.UtcNow
                }, cancellationToken);
                _lastUpload = DateTimeOffset.UtcNow;
            }
            finally { _publishLock.Release(); }
        }

        // Пока ожидается input.json, таймер неактивности внешнего хода отключён.
        // Lifetime-токен гарантирует выход из опроса при завершении сессии.
        public async Task<string> AskAsync(object interactive, CancellationToken cancellationToken)
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
            cancellationToken = linked.Token;
            await disk.DeleteAsync($"{path}/input.json", cancellationToken);
            await SetStateAsync("waitingUserInput", "Ожидаю ответ пользователя", cancellationToken, interactive);
            while (!cancellationToken.IsCancellationRequested)
            {
                var inputPath = $"{path}/input.json";
                if (await disk.ExistsAsync(inputPath, cancellationToken))
                {
                    var input = await disk.DownloadJsonAsync<JsonElement>(inputPath, cancellationToken);
                    await disk.DeleteAsync(inputPath, cancellationToken);
                    if (input.TryGetProperty("value", out var value)) return value.GetString() ?? value.ToString();
                }
                await Task.Delay(700, cancellationToken);
            }
            throw new OperationCanceledException(cancellationToken);
        }

        private void Touch() => Interlocked.Exchange(ref _lastActivityTicks, DateTimeOffset.UtcNow.UtcTicks);
        public bool TryBeginSudoGuard() => Interlocked.Exchange(ref _sudoGuardStarted, 1) == 0;
        public void Stop() => _lifetime.Cancel();
    }
}
