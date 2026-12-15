using System.Collections.Concurrent;
using Microsoft.Extensions.AI;

namespace ManagedCode.FreeHand;

/// <summary>The native executor has persisted its output. Return a scoped reference, never a secret path.</summary>
public sealed record WorkerResult(string Id, string Status, int? ExitCode = null, string? OutputReference = null,
    string? Output = null);

/// <summary>Track foreground and background executions for one run. Command policy, process execution,
/// timeouts and output belong to the host's shell executor.</summary>
public sealed class WorkerCommands : IAsyncDisposable
{
    private const string Running = "running";
    private const string Started = "started";
    private readonly Dictionary<string, Func<string, TimeSpan, CancellationToken, Task<WorkerResult>>> _commands;
    private readonly ConcurrentDictionary<string, Task<WorkerResult>> _jobs = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _stop;
    private readonly TimeSpan _maximum;
    public AIFunction Shell { get; }

    public WorkerCommands(IReadOnlyDictionary<string, Func<string, TimeSpan, CancellationToken, Task<WorkerResult>>> commands,
        TimeSpan maximum, CancellationToken lifetime)
    {
        ArgumentNullException.ThrowIfNull(commands);
        if (maximum < TimeSpan.FromSeconds(1) || maximum.TotalMilliseconds > uint.MaxValue - 1)
            throw new ArgumentOutOfRangeException(nameof(maximum));
        _maximum = maximum;
        _commands = new(commands, StringComparer.Ordinal);
        if (_commands.Count == 0 || _commands.Any(p => string.IsNullOrWhiteSpace(p.Key) || p.Value is null))
            throw new ArgumentException("Supply at least one named command.", nameof(commands));
        _stop = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        Shell = AIFunctionFactory.Create(ExecuteAsync, "shell",
            $"Run a configured command by name. Set timeoutSeconds (max {Math.Floor(maximum.TotalSeconds)}) and background. " +
            "Pass a returned job id as command to check progress without starting a second process: it waits up to " +
            "timeoutSeconds unless background is true. Available commands: " +
            string.Join(", ", _commands.Keys.Order(StringComparer.Ordinal)));
    }

    private async Task<WorkerResult> ExecuteAsync(string command, int timeoutSeconds, bool background,
        CancellationToken cancellationToken)
    {
        _stop.Token.ThrowIfCancellationRequested();
        cancellationToken.ThrowIfCancellationRequested();
        if (timeoutSeconds <= 0 || timeoutSeconds > _maximum.TotalSeconds)
            throw new ArgumentOutOfRangeException(nameof(timeoutSeconds), $"Maximum duration is {_maximum.TotalSeconds} seconds.");
        var wait = TimeSpan.FromSeconds(timeoutSeconds);
        if (_jobs.TryGetValue(command, out var job))
        {
            if (job.IsCompleted) return await job;
            if (background) return new(command, Running);
            try
            {
                return await job.WaitAsync(wait, cancellationToken);
            }
            catch (TimeoutException)
            {
                // The job keeps running. The model can check it again later.
                return new(command, Running);
            }
        }
        if (!_commands.TryGetValue(command, out var execute))
            throw new UnauthorizedAccessException("Unknown local command.");
        var id = Guid.NewGuid().ToString("N");
        using var linked = background ? null : CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _stop.Token);
        var task = execute(id, wait, linked?.Token ?? _stop.Token);
        _jobs[id] = task;
        return background ? new(id, Started) : await task;
    }

    /// <summary>Cancel every job and wait for them to stop, at most for the configured maximum duration. A job failure
    /// reaches the model when it checks the job, so disposal does not rethrow it.</summary>
    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        Task jobs = Task.WhenAll(_jobs.Values);
        await jobs.WaitAsync(_maximum).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        _stop.Dispose();
    }
}
