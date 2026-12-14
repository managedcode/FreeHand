using System.Diagnostics;
using ManagedCode.FreeHand.AgentFramework;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace ManagedCode.FreeHand.Tests;

#pragma warning disable MAAI001
public sealed class AgentTests
{
    [Test]
    public async Task ToolDiscoveryPreservesNativeRunPropertiesAndSteeringAsync()
    {
        await using var host = await ModelHost.StartAsync(s => s
            .CallsTool("tool_search", """{"query":"invoice"}""", "call_search")
            .CallsTool("invoice_status", "{}", "call_status")
            .Responds("verified"));
        var traces = new System.Collections.Concurrent.ConcurrentBag<Activity>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == FreeHandChatClient.SourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity => { traces.Add(activity); }
        };
        ActivitySource.AddActivityListener(listener);
        string? actual = null;
        var tool = AIFunctionFactory.Create(() =>
        {
            actual = AIAgent.CurrentRunContext?.RunOptions?.AdditionalProperties?["routing"] as string;
            return "paid";
        }, "invoice_status", "Read the authorized invoice.");
        var catalog = new ToolDiscovery([tool]);
        using var client = new FreeHandChatClient(host.OpenAI(), ModelHost.Settings() with
        {
            ReadSteeringAsync = _ => ValueTask.FromResult<IReadOnlyList<ChatMessage>>(
                host.Requests.Count == 1 ? [new(ChatRole.User, "check the receipt")] : [])
        }, catalog);
        var agent = client.CreateAgent(new() { ChatOptions = new() { Instructions = "Inspect the record." } }, 3);
        var session = await agent.CreateSessionAsync();
        var answer = await agent.RunAsync("look up the invoice", session, new AgentRunOptions
        {
            AdditionalProperties = new() { ["routing"] = "internal-tenant-reference" }
        });
        await Assert.That(answer.Text).Contains("verified");
        await Assert.That(actual).IsEqualTo("internal-tenant-reference");
        await Assert.That(host.Requests.Count).IsEqualTo(3);
        await Assert.That(host.Requests[0]).Contains("tool_search");
        await Assert.That(host.Requests[0]).DoesNotContain("invoice_status");
        await Assert.That(host.Requests[0]).Contains("todos_add");
        await Assert.That(host.Requests[1]).Contains("invoice_status");
        await Assert.That(host.Requests[1]).Contains("check the receipt");
        await Assert.That(host.Requests[2]).Contains("paid");
        await Assert.That(string.Join(" ", host.Requests)).DoesNotContain("internal-tenant-reference");
        await Assert.That(traces.Any(a => a.OperationName == "freehand.request")).IsTrue();
        await Assert.That(traces.SelectMany(t => t.Tags).Any(t => t.Value?.Contains("internal-tenant-reference") == true)).IsFalse();
    }
    [Test]
    public async Task TodoLoopContinuesUntilTheOutstandingItemHasEvidenceAsync()
    {
        await using var host = await ModelHost.StartAsync(s => s
            .CallsTool("todos_add", """{"todos":[{"title":"Verify delivery"}]}""", "call_plan")
            .Responds("checking")
            .CallsTool("todos_complete", """{"items":[{"id":1,"reason":"delivery recorded"}]}""", "call_done")
            .Responds("delivered"));
        using var client = new FreeHandChatClient(host.OpenAI(), ModelHost.Settings());
        var agent = client.CreateAgent(new(), 3);
        var session = await agent.CreateSessionAsync();
        var result = await agent.RunAsync("confirm delivery", session);
        await Assert.That(result.Text).Contains("delivered");
        await Assert.That(host.Requests.Count).IsEqualTo(4);
        await Assert.That(host.Requests[2]).Contains("Verify delivery");
        var todos = agent.GetService<TodoProvider>() ?? throw new InvalidOperationException("Missing todo provider.");
        var items = await todos.GetAllTodosAsync(session);
        await Assert.That(items.Single().IsComplete).IsTrue();
        await Assert.That((await todos.GetRemainingTodosAsync(session)).Count).IsEqualTo(0);
    }

}
#pragma warning restore MAAI001
