namespace BarotraumaMcp.Core.Dispatch;

/// <summary>
/// Marshals work from background HTTP threads onto Barotrauma's main game thread.
/// </summary>
public interface IMainThreadDispatcher : IDisposable
{
    /// <summary>
    /// Schedules a synchronous function to run on the game's main thread and awaits its result.
    /// </summary>
    Task<T> InvokeAsync<T>(Func<T> action, CancellationToken cancellationToken = default);

    /// <summary>
    /// Schedules an action to run on the game's main thread and awaits completion.
    /// </summary>
    Task InvokeAsync(Action action, CancellationToken cancellationToken = default);

    /// <summary>
    /// Drains pending work items. Must be called from the main game thread update loop.
    /// </summary>
    int DrainPending(int maxActionsPerTick = 64);
}
