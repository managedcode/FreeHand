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
        using var model = host.OpenAI();
        var run = ModelHost.Settings() with
        {
            ObserveAsync = async (e, ct) =>
            {
                if (e.Kind != RunEventKind.Usage || e.Usage.Requests != 1) return;
                var current = AIAgent.CurrentRunContext!;
                var injection = current.Agent.GetService<MessageInjectingChatClient>()!;
                await injection.EnqueueMessagesAsync(current.Session!, [new(ChatRole.User, "check the receipt")], ct);
            }
        };
        var agent = model.AsFreeHandAgent(Harness().WithTodoLoop(3), run, discovery: catalog);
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
        await Assert.That(traces.Any(a => a.GetTagItem("gen_ai.operation.name") is "invoke_agent" &&
            a.GetTagItem("gen_ai.agent.id") as string == agent.Id)).IsTrue();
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
        using var model = host.OpenAI();
        var agent = model.AsFreeHandAgent(Harness().WithTodoLoop(3), ModelHost.Settings());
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

    [Test]
    public async Task HarnessLoadsOnlyTheRequestedSkillAndResourceAsync()
    {
        await using var host = await ModelHost.StartAsync(s => s
            .CallsTool("load_skill", """{"skillName":"delivery"}""", "call_load")
            .CallsTool("read_skill_resource", """{"skillName":"delivery","resourceName":"status.md"}""", "call_resource")
            .Responds("confirmed"));
        using var model = host.OpenAI();
        var skill = new AgentInlineSkill(new AgentSkillFrontmatter("delivery", "Inspect delivery status", null),
            "Use the delivery ledger.", System.Text.Json.JsonSerializerOptions.Web);
        skill.AddResource("status.md", "Delivery code 7741", "status.md");
        var options = Harness();
        options.DisableAgentSkillsProvider = false;
        options.AgentSkillsSource = new AgentInMemorySkillsSource([skill]);
        options.ToolApprovalAgentOptions = new() { AutoApprovalRules = [AgentSkillsProvider.ReadOnlyToolsAutoApprovalRule] };
        var agent = model.AsFreeHandAgent(options, ModelHost.Settings());
        var result = await agent.RunAsync("confirm delivery", await agent.CreateSessionAsync());
        await Assert.That(result.Text).Contains("confirmed");
        await Assert.That(host.Requests.Count).IsEqualTo(3);
        await Assert.That(host.Requests[0]).Contains("load_skill");
        await Assert.That(host.Requests[0]).DoesNotContain("Use the delivery ledger.");
        await Assert.That(host.Requests[1]).Contains("Use the delivery ledger.");
        await Assert.That(host.Requests[1]).DoesNotContain("Delivery code 7741");
        await Assert.That(host.Requests[2]).Contains("Delivery code 7741");
    }

    [Test]
    public async Task HarnessSummarizesOnceAfterOverflowAndPreservesTheCurrentRequestAsync()
    {
        await using var host = await ModelHost.StartAsync(s => s
            .Fails(400, "context_length_exceeded", "maximum context length exceeded")
            .Responds("Objective: verify delivery").Responds("confirmed"));
        using var model = host.OpenAI();
        var archive = new SessionArchive();
        var agent = model.AsFreeHandAgent(Harness(), ModelHost.Settings() with { Archive = archive });
        ChatMessage[] history = [new(ChatRole.User, "track old ticket"), new(ChatRole.Assistant, "looked it up"),
            new(ChatRole.User, "confirm the new address")];
        var result = await agent.RunAsync(history, await agent.CreateSessionAsync());
        await Assert.That(result.Text).Contains("confirmed");
        await Assert.That(host.Requests.Count).IsEqualTo(3);
        await Assert.That(archive.Contexts.Single().Value.First(m => m.Role == ChatRole.User).Text).IsEqualTo("track old ticket");
        await Assert.That(host.Requests[1]).Contains("## Constraints");
        await Assert.That(host.Requests[1]).DoesNotContain("confirm the new address");
        await Assert.That(host.Requests[2]).Contains("Objective: verify delivery");
        await Assert.That(host.Requests[2]).Contains("confirm the new address");
        await Assert.That(host.Requests[2]).DoesNotContain("track old ticket");
    }

    [Test]
    public async Task DiscoveryCannotBypassAnApprovalRequiredFunctionAsync()
    {
        await using var host = await ModelHost.StartAsync(s => s
            .CallsTool("tool_search", """{"query":"publish"}""", "call_search")
            .CallsTool("publish", "{}", "call_write").Responds("done"));
        using var model = host.OpenAI();
        var effects = 0;
        var write = new ApprovalRequiredAIFunction(AIFunctionFactory.Create(() => ++effects, "publish"));
        var options = Harness();
        options.DisableToolAutoApproval = true;
        var agent = model.AsFreeHandAgent(options, ModelHost.Settings(), discovery: new ToolDiscovery([write]));
        var session = await agent.CreateSessionAsync();
        var pending = await agent.RunAsync("publish the document", session);
        var approval = pending.Messages.SelectMany(m => m.Contents).OfType<ToolApprovalRequestContent>().Single();
        await Assert.That(effects).IsEqualTo(0);
        await Assert.That(host.Requests.Count).IsEqualTo(2);
        var result = await agent.RunAsync(new ChatMessage(ChatRole.User, [approval.CreateResponse(true)]), session);
        await Assert.That(result.Text).Contains("done");
        await Assert.That(effects).IsEqualTo(1);
    }

    [Test]
    public async Task HostedSearchUsesTheNativeResponsesProtocolAsync()
    {
        await using var host = await ModelHost.StartAsync(s => s.CallsTool("invoice_status", "{}", "call_status").Responds("ready"), "gpt-5.4");
        using var model = host.OpenAI(responses: true);
        var options = Harness();
#pragma warning disable MEAI001
        options.ChatOptions!.Tools = [AIFunctionFactory.Create(() => "paid", "invoice_status"),
            new HostedToolSearchTool { DeferredTools = ["invoice_status"] }];
#pragma warning restore MEAI001
        var agent = model.AsFreeHandAgent(options,
            ModelHost.Settings(ManagedCode.FreeHand.Providers.ProviderProtocol.OpenAIResponses));
        var result = await agent.RunAsync("check readiness", await agent.CreateSessionAsync());
        await Assert.That(result.Text).Contains("ready");
        await Assert.That(host.Requests.Count).IsEqualTo(2);
        await Assert.That(host.Requests.Last()).Contains("paid");
        await Assert.That(host.Requests.First()).Contains("defer_loading");
        await Assert.That(host.Requests.First()).Contains("tool_search");
        await Assert.That(host.Requests.First()).DoesNotContain("Matching tools become callable");
    }

    [Test]
    [Arguments((string?)null)]
    [Arguments("Use the configured service desk workflow.")]
    [Arguments("")]
    public async Task HarnessComposesTheStablePromptExactlyOnceAsync(string? instructions)
    {
        await using var host = await ModelHost.StartAsync(s => s.Responds("checked"));
        using var model = host.OpenAI();
        var options = Harness();
        options.HarnessInstructions = instructions;
        var agent = model.AsFreeHandAgent(options, ModelHost.Settings());
        var result = await agent.RunAsync("Verify order 927.", await agent.CreateSessionAsync());
        await Assert.That(result.Text).Contains("checked");

        using var request = System.Text.Json.JsonDocument.Parse(host.Requests.Single());
        var messages = request.RootElement.GetProperty("messages").EnumerateArray().ToArray();
        var prefix = string.Join("\n", messages.TakeWhile(m =>
            m.GetProperty("role").GetString() is "system" or "developer").Select(m => m.GetProperty("content").ToString()));
        const string application = "Inspect the record.";
        var expected = instructions ?? FreeHandInstructions.Default;
        await Assert.That(prefix.Split(application).Length).IsEqualTo(2);
        if (instructions is not null)
            await Assert.That(prefix).DoesNotContain(FreeHandInstructions.Default);
        if (expected.Length > 0)
        {
            await Assert.That(prefix.Split(expected).Length).IsEqualTo(2);
            await Assert.That(prefix.IndexOf(expected, StringComparison.Ordinal))
                .IsLessThan(prefix.IndexOf(application, StringComparison.Ordinal));
        }
        await Assert.That(prefix).DoesNotContain("Verify order 927.");
        await Assert.That(prefix).DoesNotContain("[Step ");
    }

    [Test]
    public async Task OriginalCodingPromptReachesTheModelWithTheConfiguredTranscriptAsync()
    {
        await using var host = await ModelHost.StartAsync(s => s.Responds("done"));
        using var model = host.OpenAI();
        var options = Harness();
        const string template = FreeHandInstructions.Original;
        var digest = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(template));
        await Assert.That(Convert.ToHexStringLower(digest)).IsEqualTo("aea7a9a804c2c1fa32fc42b90b36dd4cc49cc320afddf1f8ea624766e010802c");
        options.HarnessInstructions = FreeHandInstructions.Coding("/work/transcript.json", "an input_image block");
        var agent = model.AsFreeHandAgent(options, ModelHost.Settings());
        await agent.RunAsync("inspect the workspace", await agent.CreateSessionAsync());
        var request = host.Requests.Single();
        await Assert.That(request).Contains("You are a coding agent.");
        await Assert.That(request).Contains("Tool: bash.");
        await Assert.That(request).Contains("/work/transcript.json");
        await Assert.That(request).Contains("an input_image block");
        await Assert.That(request).DoesNotContain("{transcript_path}");
        await Assert.That(request).DoesNotContain("{image_part}");
    }

    [Test]
    public async Task ReusingHarnessSettingsDoesNotShareRunToolsAsync()
    {
        await using var host = await ModelHost.StartAsync(s => s.Responds("one").Responds("two"));
        using var model = host.OpenAI();
        var settings = Harness();
        var first = model.AsFreeHandAgent(settings, ModelHost.Settings() with { Archive = new SessionArchive() });
        await first.RunAsync("first", await first.CreateSessionAsync());
        var second = model.AsFreeHandAgent(settings, ModelHost.Settings() with { SessionScope = "other" });
        await second.RunAsync("second", await second.CreateSessionAsync());
        await Assert.That(host.Requests[0]).Contains("read_run_output");
        await Assert.That(host.Requests[1]).DoesNotContain("read_run_output");
        await Assert.That(settings.ChatOptions!.Tools).IsNull();
    }

    [Test]
    public async Task OverflowAfterAFunctionCallPreservesThePairWithoutRepeatingTheEffectAsync()
    {
        await using var host = await ModelHost.StartAsync(s => s
            .CallsTool("send_receipt", "{}", "call_receipt")
            .Fails(400, "context_length_exceeded", "maximum context length exceeded")
            .Responds("The user requested a receipt.").Responds("receipt verified"));
        using var model = host.OpenAI();
        var settings = Harness();
        int effects = 0;
        settings.ChatOptions!.Tools = [AIFunctionFactory.Create(() => $"sent-{++effects}", "send_receipt")];
        var agent = model.AsFreeHandAgent(settings, ModelHost.Settings() with { Archive = new SessionArchive() });
        ChatMessage[] history = [new(ChatRole.User, "old order"), new(ChatRole.Assistant, "completed"),
            new(ChatRole.User, "send a receipt")];
        var answer = await agent.RunAsync(history, await agent.CreateSessionAsync());
        await Assert.That(answer.Text).Contains("receipt verified");
        await Assert.That(effects).IsEqualTo(1);
        await Assert.That(host.Requests.Count).IsEqualTo(4);
        var replay = host.Requests.Last();
        await Assert.That(replay.Split("call_receipt").Length).IsEqualTo(3);
        await Assert.That(replay).Contains("sent-1");
        await Assert.That(replay).DoesNotContain("old order");
    }

    private static HarnessAgentOptions Harness() => new()
    {
        DisableFileMemory = true,
        DisableWebSearch = true,
        DisableAgentSkillsProvider = true,
        ChatOptions = new() { Instructions = "Inspect the record." }
    };
}
#pragma warning restore MAAI001
