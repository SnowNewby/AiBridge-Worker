using AiBridge.Worker.Config;
using AiBridge.Worker.Models;
using AiBridge.Worker.Storage;

namespace AiBridge.Worker.Ai;

/// <summary>
/// Выбирает обычный codex exec или интерактивный app-server по AgentMode запроса.
/// </summary>
public sealed class CodexRouterProvider : IAiProvider, IAsyncDisposable
{
    private readonly CodexCliProvider _normal;
    private readonly CodexAppServerProvider _agent;
    private readonly bool _agentEnabled;

    public CodexRouterProvider(AiOptions options, YandexDiskClient disk, string rootPath)
    {
        _normal = new CodexCliProvider(options);
        _agent = new CodexAppServerProvider(options, disk, rootPath);
        _agentEnabled = options.CodexCLI.Interactive;
    }

    public string Name => "codex-router (normal + agent)";

    /// <summary>
    /// Маршрутизирует normal в CLI, agent в App Server и проверяет флаг Interactive.
    /// </summary>
    public Task<AiResult> CompleteAsync(AiRequest request, CancellationToken cancellationToken)
    {
        var useAgent = request.AgentMode.Equals("agent", StringComparison.OrdinalIgnoreCase);
        if (useAgent && !_agentEnabled)
            throw new InvalidOperationException("Агентный режим отключён в AI.CodexCLI.Interactive.");
        return useAgent
            ? _agent.CompleteAsync(request, cancellationToken)
            : _normal.CompleteAsync(request, cancellationToken);
    }

    /// <summary>
    /// Освобождает долгоживущий App Server и его синхронизацию.
    /// </summary>
    public ValueTask DisposeAsync() => _agent.DisposeAsync();
}
