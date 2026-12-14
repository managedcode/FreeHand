using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.Extensions.AI;

namespace ManagedCode.FreeHand;

/// <summary>A fully resolved command authored by the local worker owner. Only Name is visible to the model.</summary>
public sealed record WorkerCommand(string Name, string Executable, IReadOnlyList<string> Arguments,
    string WorkingDirectory, IReadOnlyDictionary<string, string> Environment);

public sealed record WorkerResult(string Id, string Status, int? ExitCode = null, string? OutputReference = null);

/// <summary>One execution scope per worker task. The host owns the output stream and its access control.</summary>
public sealed class WorkerCommands : IAsyncDisposable
{
    private readonly Dictionary<string, WorkerCommand> _allowed;
    private readonly Func<string, Stream, Stream, CancellationToken, Task<string>> _capture;
    private readonly ConcurrentDictionary<string, Task<WorkerResult>> _jobs = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _stop;
    private readonly TimeSpan _maximum;
    public AIFunction Shell { get; }

    public WorkerCommands(IEnumerable<WorkerCommand> commands, TimeSpan maximum,
        Func<string, Stream, Stream, CancellationToken, Task<string>> capture, CancellationToken lifetime)
    {
        ArgumentNullException.ThrowIfNull(capture);
        if (maximum <= TimeSpan.Zero || maximum.TotalMilliseconds > uint.MaxValue - 1)
            throw new ArgumentOutOfRangeException(nameof(maximum));
        _maximum = maximum;
        _capture = capture;
        _allowed = commands.ToDictionary(c => c.Name, c => c with
        {
            Arguments = c.Arguments.ToArray(),
            Environment = new Dictionary<string, string>(c.Environment)
        }, StringComparer.Ordinal);
        if (_allowed.Count == 0 || _allowed.Values.Any(c => string.IsNullOrWhiteSpace(c.Name) ||
            !Path.IsPathFullyQualified(c.Executable) || !Path.IsPathFullyQualified(c.WorkingDirectory)))
            throw new ArgumentException("Local commands require names and absolute paths.", nameof(commands));
        _stop = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        Shell = AIFunctionFactory.Create(ExecuteAsync, "shell",
            "Run a configured command by name. Set timeoutSeconds and background. " +
            "Pass a returned job id as command to check progress without starting a second process. " +
            "Available commands: " + string.Join(", ", _allowed.Keys.Order(StringComparer.Ordinal)));
    }

    private async Task<WorkerResult> ExecuteAsync(string command, int timeoutSeconds, bool background,
        CancellationToken cancellationToken)
    {
        _stop.Token.ThrowIfCancellationRequested();
        cancellationToken.ThrowIfCancellationRequested();
        if (_jobs.TryGetValue(command, out var job))
            return job.IsCompleted || !background ? await job.WaitAsync(cancellationToken) : new(command, "running");
        if (!_allowed.TryGetValue(command, out var selected))
            throw new UnauthorizedAccessException("Unknown local command.");
        if (timeoutSeconds <= 0 || timeoutSeconds > _maximum.TotalSeconds)
            throw new ArgumentOutOfRangeException(nameof(timeoutSeconds), $"Maximum duration is {_maximum.TotalSeconds} seconds.");
        var id = Guid.NewGuid().ToString("N");
        var task = RunAsync(selected, id, timeoutSeconds, background ? _stop.Token : cancellationToken);
        _jobs[id] = task;
        return background ? new(id, "started") : await task;
    }

    private async Task<WorkerResult> RunAsync(WorkerCommand command, string id, int seconds, CancellationToken token)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(seconds));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, token, _stop.Token);
        var info = new ProcessStartInfo(command.Executable)
        {
            WorkingDirectory = command.WorkingDirectory,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        info.Environment.Clear();
        foreach (var pair in command.Environment) info.Environment.Add(pair.Key, pair.Value);
        foreach (var argument in command.Arguments) info.ArgumentList.Add(argument);
        linked.Token.ThrowIfCancellationRequested();
        using var process = Process.Start(info) ?? throw new InvalidOperationException("Command could not start.");
        try
        {
            process.StandardInput.Close();
            var drain = _capture(id, process.StandardOutput.BaseStream, process.StandardError.BaseStream, linked.Token);
            var exit = process.WaitForExitAsync(linked.Token);
            var first = await Task.WhenAny(drain, exit);
            await first;
            await exit;
            var reference = await drain;
            ArgumentException.ThrowIfNullOrWhiteSpace(reference);
            return new(id, process.ExitCode == 0 ? "completed" : "failed", process.ExitCode, reference);
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested && !_stop.IsCancellationRequested &&
            !token.IsCancellationRequested)
        {
            return new(id, "timed_out");
        }
        finally
        {
            if (!process.HasExited)
            {
                try { process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) when (process.HasExited) { }
                await process.WaitForExitAsync(CancellationToken.None);
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        try { await Task.WhenAll(_jobs.Values); }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
        finally { _stop.Dispose(); }
    }
}
