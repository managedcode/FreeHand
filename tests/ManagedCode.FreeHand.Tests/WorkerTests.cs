using Microsoft.Agents.AI.Tools.Shell;
using System.Text.Json;
using Microsoft.Extensions.AI;

namespace ManagedCode.FreeHand.Tests;

public sealed class WorkerTests
{
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task LocalCommandCapturesItsOutputExactlyOnceAsync(bool background)
    {
        var archive = new SessionArchive();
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
            var reference = await archive.SaveOutputAsync(id, result.Stdout + result.Stderr, ct);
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
        await Assert.That(archive.Outputs.Single()).IsEqualTo(done.OutputReference);
        await Assert.That((await archive.ReadAsync(done.OutputReference!, 0, 100, default)).Trim()).IsEqualTo("42");
        await Assert.That(async () => await InvokeAsync("unknown", false)).Throws<UnauthorizedAccessException>();
        await Assert.That(archive.Outputs.Count()).IsEqualTo(1);
    }
}
