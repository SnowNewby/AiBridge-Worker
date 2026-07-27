using System.Diagnostics;
using System.Text;
using AiBridge.Worker.Config;
using AiBridge.Worker.Models;

namespace AiBridge.Worker.Ai;

/// <summary>Выполняет normal-запрос отдельным процессом codex exec.</summary>
public sealed class CodexCliProvider : IAiProvider
{
    private readonly CodexCliOptions _options;

    public CodexCliProvider(AiOptions options)
    {
        _options = options.CodexCLI;
    }

    public string Name => "codex-cli";

    /// <summary>Готовит run directory, запускает Codex, читает stdout/stderr и применяет timeout.</summary>
    public async Task<AiResult> CompleteAsync(AiRequest request, CancellationToken cancellationToken)
    {
        var execution = PrepareExecutionDirectory(request);
        var prompt = await BuildPromptAsync(request, execution.AttachmentsDirectory, cancellationToken);
        var model = ResolveModel(request.Model);
        var resultPath = Path.Combine(execution.RunDirectory, "result.md");
        var promptPath = Path.Combine(execution.RunDirectory, "prompt.md");
        var stderrPath = Path.Combine(execution.RunDirectory, "codex.stderr.log");
        var stdoutPath = Path.Combine(execution.RunDirectory, "codex.stdout.log");

        await File.WriteAllTextAsync(promptPath, prompt, Encoding.UTF8, cancellationToken);

        using var process = CreateProcess(execution.WorkingDirectory, resultPath, model);

        try
        {
            if (!process.Start())
                throw new InvalidOperationException("Не удалось запустить Codex CLI.");
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException(
                $"Не удалось запустить '{_options.ExecutablePath}'. Проверь установку Codex CLI и путь в appsettings.json.", ex);
        }

        var stderrTask = CaptureAsync(process.StandardError, stderrPath, cancellationToken);
        var stdoutTask = CaptureAsync(process.StandardOutput, stdoutPath, cancellationToken);

        await process.StandardInput.WriteAsync(prompt.AsMemory(), cancellationToken);
        await process.StandardInput.FlushAsync(cancellationToken);
        process.StandardInput.Close();

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var timeoutSeconds = Math.Max(30, _options.NormalTimeoutSeconds);
        timeout.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));

        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            TryKill(process);
            throw new TimeoutException($"Codex CLI не завершился за {timeoutSeconds} секунд.");
        }

        var stdout = await stdoutTask;
        var stderr = await stderrTask;

        if (process.ExitCode != 0)
        {
            var details = string.IsNullOrWhiteSpace(stderr) ? stdout : stderr;
            throw new InvalidOperationException(
                $"Codex CLI завершился с кодом {process.ExitCode}. {details.TruncateForError(3000)}");
        }

        var content = File.Exists(resultPath)
            ? await File.ReadAllTextAsync(resultPath, cancellationToken)
            : stdout;

        if (string.IsNullOrWhiteSpace(content))
            throw new InvalidOperationException("Codex CLI завершился успешно, но не вернул итоговое сообщение.");

        if (!_options.KeepRunFiles)
            TryDeleteDirectory(execution.RunDirectory);

        return new AiResult
        {
            Content = content.Trim(),
            Provider = Name,
            Model = string.IsNullOrWhiteSpace(model) ? "codex-cli/default" : model
        };
    }

    /// <summary>Создаёт процесс с перенаправленными потоками и без shell.</summary>
    private Process CreateProcess(string workingDirectory, string resultPath, string model)
    {
        var executable = ResolveExecutable(_options.ExecutablePath);
        var arguments = BuildArguments(resultPath, model);
        var isScript = OperatingSystem.IsWindows() &&
                       (executable.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase) ||
                        executable.EndsWith(".bat", StringComparison.OrdinalIgnoreCase));

        var startInfo = new ProcessStartInfo
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardInputEncoding = Encoding.UTF8,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        if (isScript)
        {
            startInfo.FileName = Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe";
            startInfo.ArgumentList.Add("/d");
            startInfo.ArgumentList.Add("/s");
            startInfo.ArgumentList.Add("/c");
            startInfo.ArgumentList.Add(BuildWindowsCommandLine(executable, arguments));
        }
        else
        {
            startInfo.FileName = executable;
            foreach (var argument in arguments)
                startInfo.ArgumentList.Add(argument);
        }

        return new Process { StartInfo = startInfo, EnableRaisingEvents = true };
    }

    /// <summary>Формирует явные аргументы sandbox, model, output и режима сессии.</summary>
    private List<string> BuildArguments(string resultPath, string model)
    {
        var arguments = new List<string>
        {
            "exec",
            "--sandbox",
            NormalizeSandbox(_options.Sandbox),
            "--output-last-message",
            resultPath
        };

        if (_options.Ephemeral)
            arguments.Add("--ephemeral");
        if (_options.SkipGitRepoCheck)
            arguments.Add("--skip-git-repo-check");
        if (!string.IsNullOrWhiteSpace(model))
        {
            arguments.Add("--model");
            arguments.Add(model);
        }

        // '-' заставляет Codex прочитать промпт из stdin. Это безопаснее длинного аргумента командной строки.
        arguments.Add("-");
        return arguments;
    }

    /// <summary>Создаёт безопасные пути prompt, result, logs и копии вложений.</summary>
    private ExecutionPaths PrepareExecutionDirectory(AiRequest request)
    {
        var root = Path.GetFullPath(Environment.ExpandEnvironmentVariables(_options.WorkspaceRoot));
        Directory.CreateDirectory(root);

        var safeId = SanitizeFileName(string.IsNullOrWhiteSpace(request.RequestId)
            ? Guid.NewGuid().ToString("N")
            : request.RequestId);

        if (_options.UseIsolatedRunDirectory)
        {
            var runDirectory = Path.Combine(root, "runs", safeId);
            var attachments = Path.Combine(runDirectory, "attachments");
            Directory.CreateDirectory(attachments);
            return new ExecutionPaths(runDirectory, runDirectory, attachments);
        }

        var sharedRunDirectory = Path.Combine(root, ".ai-bridge", "runs", safeId);
        var sharedAttachments = Path.Combine(sharedRunDirectory, "attachments");
        Directory.CreateDirectory(sharedAttachments);
        return new ExecutionPaths(root, sharedRunDirectory, sharedAttachments);
    }

    private async Task<string> BuildPromptAsync(
        AiRequest request,
        string attachmentsDirectory,
        CancellationToken cancellationToken)
    {
        var builder = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(request.SystemPrompt))
        {
            builder.AppendLine("Системные инструкции:");
            builder.AppendLine(request.SystemPrompt.Trim());
            builder.AppendLine();
        }

        if (_options.IncludeConversationHistory && request.History.Count > 0)
        {
            builder.AppendLine("Предыдущий контекст диалога:");
            foreach (var message in request.History)
                builder.AppendLine($"[{message.Role}] {message.Content}");
            builder.AppendLine();
        }

        if (request.Attachments.Count > 0)
        {
            builder.AppendLine("Приложенные файлы сохранены локально:");
            foreach (var attachment in request.Attachments)
            {
                var fileName = SanitizeFileName(attachment.Name);
                var path = GetUniquePath(attachmentsDirectory, fileName);
                await File.WriteAllBytesAsync(path, attachment.Bytes, cancellationToken);
                builder.AppendLine($"- {Path.GetRelativePath(Path.GetDirectoryName(attachmentsDirectory)!, path)} ({attachment.MimeType})");
            }
            builder.AppendLine();
        }

        builder.AppendLine("Задача пользователя:");
        builder.AppendLine(request.Prompt.Trim());
        builder.AppendLine();
        builder.AppendLine("Верни понятный итоговый ответ пользователю. Если менял файлы, кратко перечисли изменения и результаты проверок.");
        return builder.ToString();
    }

    private static async Task<string> CaptureAsync(
        StreamReader reader,
        string logPath,
        CancellationToken cancellationToken)
    {
        var text = await reader.ReadToEndAsync(cancellationToken);
        await File.WriteAllTextAsync(logPath, text, Encoding.UTF8, cancellationToken);
        return text;
    }

    private static string ResolveExecutable(string configured)
    {
        var value = Environment.ExpandEnvironmentVariables(configured.Trim());
        if (Path.IsPathRooted(value))
            return value;

        var extensions = OperatingSystem.IsWindows()
            ? new[] { ".exe", ".cmd", ".bat", "" }
            : new[] { "" };

        foreach (var directory in (Environment.GetEnvironmentVariable("PATH") ?? "")
                     .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            foreach (var extension in extensions)
            {
                var candidate = Path.Combine(directory, value.EndsWith(extension, StringComparison.OrdinalIgnoreCase)
                    ? value
                    : value + extension);
                if (File.Exists(candidate))
                    return candidate;
            }
        }

        return value;
    }

    private static string BuildWindowsCommandLine(string executable, IEnumerable<string> arguments)
    {
        var parts = new List<string> { QuoteForCmd(executable) };
        parts.AddRange(arguments.Select(QuoteForCmd));
        return string.Join(' ', parts);
    }

    private static string QuoteForCmd(string value) =>
        "\"" + value.Replace("\"", "\\\"") + "\"";

    /// <summary>Проверяет запрошенную модель по белому списку Worker.</summary>
    private string ResolveModel(string requested)
    {
        var model = string.IsNullOrWhiteSpace(requested) ? _options.Model.Trim() : requested.Trim();
        if (!string.IsNullOrWhiteSpace(requested) && _options.AvailableModels.Count > 0 &&
            !_options.AvailableModels.Contains(model, StringComparer.OrdinalIgnoreCase))
            throw new InvalidOperationException($"Модель '{model}' не разрешена настройками Worker.");
        return model;
    }

    private static string NormalizeSandbox(string value) => value.Trim().ToLowerInvariant() switch
    {
        "read-only" => "read-only",
        "workspace-write" => "workspace-write",
        "danger-full-access" => "danger-full-access",
        _ => throw new InvalidOperationException(
            "CodexCLI.Sandbox должен быть read-only, workspace-write или danger-full-access.")
    };

    private static string SanitizeFileName(string value)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string(value.Select(ch => invalid.Contains(ch) ? '_' : ch).ToArray());
        return string.IsNullOrWhiteSpace(cleaned) ? "file" : cleaned;
    }

    private static string GetUniquePath(string directory, string fileName)
    {
        var candidate = Path.Combine(directory, fileName);
        if (!File.Exists(candidate)) return candidate;

        var name = Path.GetFileNameWithoutExtension(fileName);
        var extension = Path.GetExtension(fileName);
        for (var index = 2; ; index++)
        {
            candidate = Path.Combine(directory, $"{name}_{index}{extension}");
            if (!File.Exists(candidate)) return candidate;
        }
    }

    // При timeout завершается всё дерево, иначе дочерняя команда могла бы остаться работать после ответа с ошибкой.
    private static void TryKill(Process process)
    {
        try
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
        }
        catch
        {
            // Лучшее усилие при таймауте.
        }
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
        }
        catch
        {
            // Логи полезнее успешной очистки.
        }
    }

    private sealed record ExecutionPaths(
        string WorkingDirectory,
        string RunDirectory,
        string AttachmentsDirectory);
}

internal static class CodexStringExtensions
{
    public static string TruncateForError(this string value, int max) =>
        value.Length <= max ? value : value[..max] + "…";
}
