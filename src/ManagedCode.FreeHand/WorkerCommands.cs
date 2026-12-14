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
            "Pass a returned job id as command to check progress without starting a second process. " +
            "Available commands: " + string.Join(", ", _commands.Keys.Order(StringComparer.Ordinal)));
    }

    private async Task<WorkerResult> ExecuteAsync(string command, int timeoutSeconds, bool background,
        CancellationToken cancellationToken)
    {
        _stop.Token.ThrowIfCancellationRequested();
        cancellationToken.ThrowIfCancellationRequested();
        if (_jobs.TryGetValue(command, out var job))
            return job.IsCompleted || !background ? await job.WaitAsync(cancellationToken) : new(command, "running");
        if (!_commands.TryGetValue(command, out var execute))
            throw new UnauthorizedAccessException("Unknown local command.");
        if (timeoutSeconds <= 0 || timeoutSeconds > _maximum.TotalSeconds)
            throw new ArgumentOutOfRangeException(nameof(timeoutSeconds), $"Maximum duration is {_maximum.TotalSeconds} seconds.");
        var id = Guid.NewGuid().ToString("N");
        using var linked = background ? null : CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _stop.Token);
        var task = execute(id, TimeSpan.FromSeconds(timeoutSeconds), linked?.Token ?? _stop.Token);
        _jobs[id] = task;
        return background ? new(id, "started") : await task;
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        try { await Task.WhenAll(_jobs.Values); }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
        finally { _stop.Dispose(); }
    }
}
