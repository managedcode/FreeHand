using Microsoft.Agents.AI;
using Microsoft.Agents.AI.Tools.Shell;
using System.Text.Json;
using Microsoft.Extensions.AI;

namespace ManagedCode.FreeHand.Tests;

#pragma warning disable MAAI001
public sealed class WorkerTests
{
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task LocalCommandCapturesItsOutputExactlyOnceAsync(bool background)
    {
        var files = new InMemoryAgentFileStore();
        const string command = "echo 42";
        async Task<WorkerResult> RunAsync(string id, TimeSpan timeout, CancellationToken ct)
        {
            await using var executor = new LocalShellExecutor(new LocalShellExecutorOptions
            {
                Mode = ShellMode.Stateless,
                CleanEnvironment = true,
                Policy = new ShellPolicy(custom: request => request.Command == command ?
                    ShellPolicyOutcome.Allow : ShellPolicyOutcome.Deny("Unknown command.")),
                Timeout = timeout
            });
            var result = await executor.RunAsync(command, ct);
            var reference = $"outputs/{id}.txt";
            await files.WriteAsync(reference, result.Stdout + result.Stderr, ct);
            return new(id, result.TimedOut ? "timed_out" : result.ExitCode == 0 ? "completed" : "failed",
                result.ExitCode, reference, result.FormatForModel());
        }
        await using var scope = new WorkerCommands(
            new Dictionary<string, Func<string, TimeSpan, CancellationToken, Task<WorkerResult>>> { ["version"] = RunAsync },
            TimeSpan.FromSeconds(15), CancellationToken.None);
        async Task<WorkerResult> InvokeAsync(string name, bool detached)
        {
            var result = (JsonElement)(await scope.Shell.InvokeAsync(new AIFunctionArguments
            { ["command"] = name, ["timeoutSeconds"] = 10, ["background"] = detached }))!;
            return result.Deserialize<WorkerResult>(JsonSerializerOptions.Web)!;
        }
        await Assert.That(async () => await scope.Shell.InvokeAsync(new() { ["command"] = "version", ["timeoutSeconds"] = 16, ["background"] = false })).Throws<ArgumentOutOfRangeException>();
        var started = await InvokeAsync("version", background);
        var done = await InvokeAsync(started.Id, false);
        await Assert.That(done.Status).IsEqualTo("completed");
        await Assert.That(done.ExitCode).IsEqualTo(0);
        await Assert.That((await files.ListChildrenAsync("outputs")).Single().Name).IsEqualTo(Path.GetFileName(done.OutputReference));
        await Assert.That((await files.ReadAsync(done.OutputReference!))!.Trim()).IsEqualTo("42");
        await Assert.That(async () => await InvokeAsync("unknown", false)).Throws<UnauthorizedAccessException>();
        await Assert.That((await files.ListChildrenAsync("outputs")).Count).IsEqualTo(1);
    }

    [Test]
    public async Task CheckingARunningJobWaitsOnlyItsTimeoutAndDisposalStopsEveryJobAsync()
    {
        static Func<string, TimeSpan, CancellationToken, Task<WorkerResult>> Run(string command) =>
            async (id, timeout, ct) =>
            {
                await using var executor = new LocalShellExecutor(new LocalShellExecutorOptions
                {
                    Mode = ShellMode.Stateless,
                    CleanEnvironment = true,
                    Policy = new ShellPolicy(custom: request => request.Command == "sleep 30" ?
                        ShellPolicyOutcome.Allow : ShellPolicyOutcome.Deny("Unknown command.")),
                    Timeout = timeout
                });
                var result = await executor.RunAsync(command, ct);
                return new(id, result.TimedOut ? "timed_out" : "completed", result.ExitCode);
            };
        var scope = new WorkerCommands(new Dictionary<string, Func<string, TimeSpan, CancellationToken, Task<WorkerResult>>>
        {
            ["wait"] = Run("sleep 30"),
            ["denied"] = Run("rm -rf /")
        }, TimeSpan.FromSeconds(60), CancellationToken.None);
        async Task<WorkerResult> InvokeAsync(string name, int timeout, bool background) =>
            ((JsonElement)(await scope.Shell.InvokeAsync(new AIFunctionArguments
            { ["command"] = name, ["timeoutSeconds"] = timeout, ["background"] = background }))!)
            .Deserialize<WorkerResult>(JsonSerializerOptions.Web)!;

        var started = await InvokeAsync("wait", 60, true);
        await Assert.That(started.Status).IsEqualTo("started");
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var check = await InvokeAsync(started.Id, 1, false);
        await Assert.That(check.Status).IsEqualTo("running");
        await Assert.That(clock.Elapsed).IsLessThan(TimeSpan.FromSeconds(10));
        await Assert.That(async () => await InvokeAsync(started.Id, 61, false)).Throws<ArgumentOutOfRangeException>();

        var rejected = await InvokeAsync("denied", 5, true);
        clock.Restart();
        await scope.DisposeAsync();
        await Assert.That(clock.Elapsed).IsLessThan(TimeSpan.FromSeconds(30));
        await Assert.That(rejected.Status).IsEqualTo("started");
    }
}
#pragma warning restore MAAI001
