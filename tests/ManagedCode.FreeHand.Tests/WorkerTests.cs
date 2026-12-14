using System.Text;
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
        var command = OperatingSystem.IsWindows()
            ? new WorkerCommand("version", Path.Combine(Environment.SystemDirectory, "cmd.exe"),
                ["/d", "/c", "echo 42"], Environment.CurrentDirectory, new Dictionary<string, string>())
            : new WorkerCommand("version", "/bin/echo", ["42"], Environment.CurrentDirectory, new Dictionary<string, string>());
        await using var scope = new WorkerCommands([command], TimeSpan.FromSeconds(15), async (id, output, error, ct) =>
        {
            using var stdout = new StreamReader(output, Encoding.UTF8);
            using var stderr = new StreamReader(error, Encoding.UTF8);
            var values = await Task.WhenAll(stdout.ReadToEndAsync(ct), stderr.ReadToEndAsync(ct));
            return await archive.SaveOutputAsync(id, string.Concat(values), ct);
        }, CancellationToken.None);
        async Task<WorkerResult> InvokeAsync(string name, bool detached)
        {
            var result = (JsonElement)(await scope.Shell.InvokeAsync(new AIFunctionArguments
            { ["command"] = name, ["timeoutSeconds"] = 10, ["background"] = detached }))!;
            return result.Deserialize<WorkerResult>(JsonSerializerOptions.Web)!;
        }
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
