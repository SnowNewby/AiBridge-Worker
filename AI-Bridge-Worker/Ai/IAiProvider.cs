using AiBridge.Worker.Models;

namespace AiBridge.Worker.Ai;

/// <summary>
/// Общий контракт AI-провайдера, изолирующий доставку от конкретного backend.
/// </summary>
public interface IAiProvider
{
    /// <summary>
    /// Имя провайдера для логов и ответа расширению.
    /// </summary>
    string Name { get; }
    /// <summary>
    /// Выполняет нормализованный запрос и возвращает унифицированный результат.
    /// </summary>
    Task<AiResult> CompleteAsync(AiRequest request, CancellationToken cancellationToken);
}
