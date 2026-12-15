using System.Diagnostics;
using System.Text.Json;
using ManagedCode.FreeHand.AgentFramework;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace ManagedCode.FreeHand.Tests;

#pragma warning disable MAAI001
public sealed class AgentTests
{
    [Test]
    public async Task ToolLoopKeepsOneCachedToolListAndPreservesRunPropertiesAndSteeringAsync()
    {
        await using var host = await ModelHost.StartAsync(s => s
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
        using var model = host.OpenAI();
        var run = ModelHost.Settings() with
        {
            AllowContextEditing = true,
            ObserveAsync = async (e, ct) =>
            {
                if (e.Kind != RunEventKind.Usage || e.Usage.Requests != 1) return;
                var current = AIAgent.CurrentRunContext!;
                var injection = current.Agent.GetService<MessageInjectingChatClient>()!;
                await injection.EnqueueMessagesAsync(current.Session!, [new(ChatRole.User, "check the receipt")], ct);
            }
        };
        var options = Harness().WithTodoLoop(3);
        options.ChatOptions!.Instructions = string.Join(' ', Enumerable.Repeat("stable invoice policy", 1200));
        options.ChatOptions.Tools = [tool];
        var agent = model.AsFreeHandAgent(options, run);
        var session = await agent.CreateSessionAsync();
        var answer = await agent.RunAsync("look up the invoice", session, new AgentRunOptions
        {
            AdditionalProperties = new() { ["routing"] = "internal-tenant-reference" }
        });
        await Assert.That(answer.Text).Contains("verified");
        await Assert.That(actual).IsEqualTo("internal-tenant-reference");
        await Assert.That(host.Requests.Count).IsEqualTo(2);
        var tools = host.Requests.Select(r => JsonSerializer.Deserialize<JsonElement>(r).GetProperty("tools").GetRawText()).ToArray();
        await Assert.That(tools[1]).IsEqualTo(tools[0]);
        await Assert.That(tools[0]).Contains("invoice_status");
        await Assert.That(tools[0]).Contains("todos_add");
        await Assert.That(tools[0]).Contains("context_shorten");
        await Assert.That(host.Requests[1]).Contains("check the receipt");
        await Assert.That(host.Requests[1]).Contains("paid");
        await Assert.That(agent.GetService<FreeHandChatClient>()!.Usage.CachedInput).IsGreaterThan(0);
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
            "Use the delivery ledger.", JsonSerializerOptions.Web);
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
            .Responds("Objective: verify delivery").Responds("confirmed").Responds("second"));
        using var model = host.OpenAI();
        var files = new InMemoryAgentFileStore();
        var options = Harness();
        options.FileAccessStore = files;
        var agent = model.AsFreeHandAgent(options, ModelHost.Settings());
        var session = await agent.CreateSessionAsync();
        ChatMessage[] history = [new(ChatRole.User, "track old ticket"), new(ChatRole.Assistant, "looked it up"),
            new(ChatRole.User, "confirm the new address")];
        var result = await agent.RunAsync(history, session);
        await Assert.That(result.Text).Contains("confirmed");
        await Assert.That(host.Requests.Count).IsEqualTo(3);
        var saved = (await files.ListChildrenAsync("freehand/contexts")).Single();
        var archived = await files.ReadAsync($"freehand/contexts/{saved.Name}");
        await Assert.That(archived).Contains("track old ticket");
        await Assert.That(archived).DoesNotContain("confirm the new address");
        await Assert.That(host.Requests[1]).Contains("## Constraints");
        await Assert.That(host.Requests[1]).DoesNotContain("confirm the new address");
        await Assert.That(host.Requests[2]).Contains("Objective: verify delivery");
        await Assert.That(host.Requests[2]).Contains($"freehand/contexts/{saved.Name}");
        await Assert.That(host.Requests[2]).Contains("confirm the new address");
        await Assert.That(host.Requests[2]).DoesNotContain("track old ticket");

        // The next run builds a new client. The session keeps the summary in its compaction state.
        var next = model.AsFreeHandAgent(options, ModelHost.Settings());
        await Assert.That((await next.RunAsync("and the parcel?", session)).Text).Contains("second");
        await Assert.That(host.Requests.Count).IsEqualTo(4);
        await Assert.That(host.Requests[3]).Contains("Objective: verify delivery");
        await Assert.That(host.Requests[3]).Contains("and the parcel?");
        await Assert.That(host.Requests[3]).DoesNotContain("track old ticket");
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
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task ExhaustedModelCallCannotExecuteTheRequestedToolAsync(bool stream)
    {
        await using var host = await ModelHost.StartAsync(s => s
            .CallsTool("send_message", "{}", "call_send").Responds("unexpected"));
        using var model = host.OpenAI();
        var sends = 0;
        decimal spent = 0;
        var options = Harness();
        options.ChatOptions!.Tools = [AIFunctionFactory.Create(() => ++sends, "send_message")];
        var agent = model.AsFreeHandAgent(options, ModelHost.Settings() with
        {
            CostLimitUsd = .02m,
            ReadCostUsd = () => spent,
            ObserveAsync = (item, _) =>
            {
                if (item.Kind == RunEventKind.Usage) spent = .02m;
                return ValueTask.CompletedTask;
            }
        });
        var session = await agent.CreateSessionAsync();
        var failed = await Assert.That(async () =>
        {
            if (stream)
            {
                await foreach (var _ in agent.RunStreamingAsync("send", session)) { }
            }
            else
            {
                await agent.RunAsync("send", session);
            }
        }).Throws<FreeHandLimitException>();
        await Assert.That(failed?.Limit).IsEqualTo(RunLimit.Cost);
        await Assert.That(sends).IsEqualTo(0);
        await Assert.That(host.Requests.Count).IsEqualTo(1);
    }

    [Test]
    public async Task SilentCompletionEndsOneTurnAndKeepsTheSessionUsableAsync()
    {
        const string silentTool = "finish_silently";
        await using var host = await ModelHost.StartAsync(s => s
            .CallsTool(silentTool, "{}", "call_done")
            .Responds("Your order ships tomorrow."));
        using var model = host.OpenAI();
        var options = Harness();
        var silentCompletions = 0;
        options.ChatOptions!.Tools = [AIFunctionFactory.Create(() =>
        {
            FunctionInvokingChatClient.CurrentContext!.Terminate = true;
            silentCompletions++;
            return "Completed without a customer message.";
        }, silentTool, "End this exchange without contacting the customer.")];
        var agent = model.AsFreeHandAgent(options, ModelHost.Settings());
        var session = await agent.CreateSessionAsync();
        var done = await agent.RunAsync("Thank you, that is all.", session);
        await Assert.That(silentCompletions).IsEqualTo(1);
        await Assert.That(host.Requests.Count).IsEqualTo(1);
        using var request = JsonDocument.Parse(host.Requests.Single());
        var tools = request.RootElement.GetProperty("tools").EnumerateArray();
        await Assert.That(tools.Any(tool => tool.GetProperty("function").GetProperty("name").GetString() == silentTool)).IsTrue();
        await Assert.That(done.Text).IsEqualTo(string.Empty);

        var next = await agent.RunAsync("Thanks, when does the order ship?", session);
        await Assert.That(next.Text).Contains("tomorrow");
        await Assert.That(silentCompletions).IsEqualTo(1);
        await Assert.That(host.Requests.Count).IsEqualTo(2);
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

        using var request = JsonDocument.Parse(host.Requests.Single());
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
        var first = model.AsFreeHandAgent(settings, ModelHost.Settings() with { AllowContextEditing = true });
        await first.RunAsync("first", await first.CreateSessionAsync());
        var second = model.AsFreeHandAgent(settings, ModelHost.Settings() with { SessionScope = "other" });
        await second.RunAsync("second", await second.CreateSessionAsync());
        await Assert.That(host.Requests[0]).Contains("context_shorten");
        await Assert.That(host.Requests[1]).DoesNotContain("context_shorten");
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
        var agent = model.AsFreeHandAgent(settings, ModelHost.Settings());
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

    internal static HarnessAgentOptions Harness() => new()
    {
        DisableFileMemory = true,
        DisableWebSearch = true,
        DisableAgentSkillsProvider = true,
        ChatOptions = new() { Instructions = "Inspect the record." }
    };
}
#pragma warning restore MAAI001
