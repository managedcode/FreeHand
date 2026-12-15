using System.Security.Cryptography;
using System.Text;
using ManagedCode.FreeHand.AgentFramework;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace ManagedCode.FreeHand.Tests;

#pragma warning disable MAAI001
public sealed class ContextTests
{
    [Test]
    public async Task RestoredSessionKeepsTheRecoveredSummaryAsync()
    {
        await using var host = await ModelHost.StartAsync(s => s
            .Fails(400, "context_length_exceeded", "maximum context length exceeded")
            .Responds("Checkpoint 19").Responds("confirmed").Responds("done"));
        using var model = host.OpenAI();
        var files = new InMemoryAgentFileStore();
        var options = AgentTests.Harness().WithTodoLoop(3);
        options.FileAccessStore = files;
        var agent = model.AsFreeHandAgent(options, ModelHost.Settings());
        var session = await agent.CreateSessionAsync();
        ChatMessage[] history = [new(ChatRole.User, "initial ticket"),
            new(ChatRole.Assistant, "replied") { AdditionalProperties = new() { ["field"] = "untouched" } },
            new(ChatRole.User, "check the receipt")];
        var reply = new StringBuilder();
        await foreach (var update in agent.RunStreamingAsync(history, session)) reply.Append(update.Text);
        await Assert.That(reply.ToString()).Contains("confirmed");
        await Assert.That(history[1].AdditionalProperties!["field"]).IsEqualTo("untouched");
        await Assert.That(host.Requests[1]).Contains("initial ticket");
        await Assert.That(host.Requests[1]).Contains("## Goal");
        await Assert.That(host.Requests[2]).DoesNotContain("initial ticket");

        // Store the session as a host would, then continue it with a new agent and client.
        var stored = await agent.SerializeSessionAsync(session);
        var next = model.AsFreeHandAgent(options, ModelHost.Settings());
        var restored = await next.DeserializeSessionAsync(stored);
        await Assert.That((await next.RunAsync("finish", restored)).Text).Contains("done");
        await Assert.That(host.Requests.Count).IsEqualTo(4);
        await Assert.That(host.Requests[3]).Contains("Checkpoint 19");
        await Assert.That(host.Requests[3]).Contains("finish");
        await Assert.That(host.Requests[3]).DoesNotContain("initial ticket");
        var saved = (await files.ListChildrenAsync("freehand/contexts")).Single();
        await Assert.That(await files.ReadAsync($"freehand/contexts/{saved.Name}")).Contains("initial ticket");
    }

    [Test]
    public async Task OutputStaysWholeWhenTheModelCannotReadSavedFilesAsync()
    {
        await using var host = await ModelHost.StartAsync(s => s.Responds("received"));
        var files = new InMemoryAgentFileStore();
        using var client = new FreeHandChatClient(host.OpenAI(),
            ModelHost.Settings() with { Files = files, OutputCharacters = 256 });
        ChatMessage[] input = [new(ChatRole.User, "read the full result"),
            new(ChatRole.Assistant, [new FunctionCallContent("call_text", "read")]),
            new(ChatRole.Tool, [new FunctionResultContent("call_text", new string('a', 500) + "middle" + new string('b', 500))])];
        await client.GetResponseAsync(input);
        await Assert.That((await files.ListChildrenAsync("freehand/outputs")).Count).IsEqualTo(0);
        await Assert.That(host.Requests.Single()).Contains("middle");
        await Assert.That(host.Requests.Single()).DoesNotContain(FileAccessProvider.ReadLinesToolName);
    }

    [Test]
    public async Task SavesCompleteToolOutputForTheFileReaderAsync()
    {
        string output = "head\n" + new string('a', 25000) + "\nmiddle\n" + new string('b', 25000) + "\ntail";
        var files = new InMemoryAgentFileStore();
        string path;
        await using (var host = await ModelHost.StartAsync(s => s.CallsTool("get", "{}", "call_get").Responds("stored")))
        {
            using var model = host.OpenAI();
            var options = Readable(files);
            options.ChatOptions!.Tools = [AIFunctionFactory.Create(() => output, "get")];
            var agent = model.AsFreeHandAgent(options, ModelHost.Settings());
            await Assert.That((await agent.RunAsync("inspect", await agent.CreateSessionAsync())).Text).Contains("stored");
            var saved = (await files.ListChildrenAsync("freehand/outputs")).Single();
            path = $"freehand/outputs/{saved.Name}";
            await Assert.That(await files.ReadAsync(path)).IsEqualTo(output);
            await Assert.That(host.Requests[1]).Contains(path);
            await Assert.That(host.Requests[1]).Contains("head");
            await Assert.That(host.Requests[1]).Contains("tail");
            await Assert.That(host.Requests[1]).DoesNotContain("middle");
        }

        // A later run reads only the line it needs through the Agent Framework file tool.
        await using (var host = await ModelHost.StartAsync(s => s
            .CallsTool(FileAccessProvider.ReadLinesToolName, $$"""{"fileName":"{{path}}","startLine":3,"endLine":3}""", "call_read")
            .Responds("read")))
        {
            using var model = host.OpenAI();
            var agent = model.AsFreeHandAgent(Readable(files), ModelHost.Settings());
            await Assert.That((await agent.RunAsync("find the marker", await agent.CreateSessionAsync())).Text).Contains("read");
            await Assert.That(host.Requests[1]).Contains("middle");
            await Assert.That(host.Requests[1]).DoesNotContain("aaaa");
        }
    }

    [Test]
    public async Task AChargedSummaryCannotStartAnUnaffordableReplayAsync()
    {
        await using var host = await ModelHost.StartAsync(s => s
            .Fails(400, "context_length_exceeded", "maximum context length")
            .Responds("shortened").Responds("over budget"));
        using var model = host.OpenAI();
        var agent = model.AsFreeHandAgent(AgentTests.Harness(), ModelHost.Settings() with
        {
            CostLimitUsd = .02m,
            ReadCostUsd = () => .01m * host.Requests.Count
        });
        ChatMessage[] input = [new(ChatRole.User, "old work"), new(ChatRole.Assistant, "done"), new(ChatRole.User, "continue")];
        var session = await agent.CreateSessionAsync();
        var failure = await Assert.That(async () => await agent.RunAsync(input, session)).Throws<FreeHandLimitException>();
        await Assert.That(failure?.Limit).IsEqualTo(RunLimit.Cost);
        await Assert.That(host.Requests.Count).IsEqualTo(2);
        await Assert.That(host.Requests.Last()).Contains("## Goal");
    }

    [Test]
    public async Task FailedSummaryNeverResendsTheOriginalOrSavesAReplacementAsync()
    {
        await using var host = await ModelHost.StartAsync(s => s
            .Fails(400, "context_length_exceeded", "maximum context length exceeded").Responds(" "));
        using var model = host.OpenAI();
        var files = new InMemoryAgentFileStore();
        var agent = model.AsFreeHandAgent(Readable(files), ModelHost.Settings());
        ChatMessage[] history = [new(ChatRole.User, "first ticket"), new(ChatRole.Assistant, "verified"), new(ChatRole.User, "next")];
        await Assert.That(async () => await agent.RunAsync(history, await agent.CreateSessionAsync())).Throws<InvalidOperationException>();
        await Assert.That(host.Requests.Count).IsEqualTo(2);
        await Assert.That((await files.ListChildrenAsync("freehand/contexts")).Count).IsEqualTo(0);
    }

    [Test]
    public async Task OverflowCannotLoopOrDiscardSingleUserInstructionAsync()
    {
        await using var host = await ModelHost.StartAsync(s => s
            .Fails(400, "context_length_exceeded", "maximum context length")
            .Fails(400, "context_length_exceeded", "maximum context length"));
        using var model = host.OpenAI();
        var agent = model.AsFreeHandAgent(AgentTests.Harness(), ModelHost.Settings());
        var limit = await Assert.That(async () => await agent.RunAsync("unique request", await agent.CreateSessionAsync()))
            .Throws<FreeHandLimitException>();
        await Assert.That(limit?.Limit).IsEqualTo(RunLimit.Context);
        await Assert.That(host.Requests.Count).IsEqualTo(1);

        // Without an Agent Framework session there is nowhere to keep a summary, so the overflow is final.
        using var client = new FreeHandChatClient(model, ModelHost.Settings());
        ChatMessage[] history = [new(ChatRole.User, "old"), new(ChatRole.Assistant, "done"), new(ChatRole.User, "next")];
        limit = await Assert.That(async () => await client.GetResponseAsync(history)).Throws<FreeHandLimitException>();
        await Assert.That(limit?.Limit).IsEqualTo(RunLimit.Context);
        await Assert.That(host.Requests.Count).IsEqualTo(2);
    }

    [Test]
    public async Task OmitsRejectedImagesAndRepairsMissingResultsWithoutInvokingThemAsync()
    {
        await using var host = await ModelHost.StartAsync(s => s.Fails(400, "invalid_image", "invalid image format").Responds("fixed"));
        using var client = new FreeHandChatClient(host.OpenAI(), ModelHost.Settings());
        ChatMessage[] messages =
        [
            new(ChatRole.Assistant, [new FunctionCallContent("call_verify", "verify")]),
            new(ChatRole.User, [new TextContent("status"), new UriContent("https://example.invalid/photo.png", "image/png")])
        ];
        var result = await client.GetResponseAsync(messages);
        await Assert.That(result.Text).IsEqualTo("fixed");
        await Assert.That(host.Requests[0]).Contains("photo.png");
        await Assert.That(host.Requests[1]).DoesNotContain("photo.png");
        await Assert.That(host.Requests[1]).Contains("no result was recorded");
        await Assert.That(host.Requests[1]).Contains("rejected image");
        await Assert.That(messages[1].Contents.Count).IsEqualTo(2);
    }

    [Test]
    public async Task ServerHandledCallsKeepTheirOwnResultsAsync()
    {
        await using var host = await ModelHost.StartAsync(s => s.Responds("checked"));
        using var client = new FreeHandChatClient(host.OpenAI(), ModelHost.Settings());
        ChatMessage[] messages =
        [
            new(ChatRole.User, "check the order"),
            new(ChatRole.Assistant, [new FunctionCallContent("call_search", "search") { InformationalOnly = true },
                new FunctionResultContent("call_search", "found by the provider")]),
            new(ChatRole.Assistant, [new FunctionCallContent("call_lookup", "lookup"),
                new FunctionResultContent("call_lookup", "answered in the same message")]),
            new(ChatRole.Assistant, [new FunctionCallContent("call_verify", "verify")]),
            new(ChatRole.User, "continue")
        ];
        await client.GetResponseAsync(messages);
        var request = host.Requests.Single();
        await Assert.That(request.Split("no result was recorded").Length).IsEqualTo(2);
        await Assert.That(request).Contains("call_verify");
    }

    [Test]
    public async Task RejectedContextEditIsRolledBackToLastAcceptedNoteAsync()
    {
        await using var host = await ModelHost.StartAsync(s => s
            .Responds("ready").Responds("accepted").Fails(400, "invalid_request_error", "invalid context").Responds("restored"));
        using var client = new FreeHandChatClient(host.OpenAI(), ModelHost.Settings() with { AllowContextEditing = true });
        ChatMessage[] messages =
        [
            new(ChatRole.User, "original user requirement"),
            new(ChatRole.Assistant, "a long old note for verification"), new(ChatRole.User, "keep working")
        ];
        await client.GetResponseAsync(messages);
        var list = client.Tools.OfType<AIFunction>().Single(f => f.Name == "context_list");
        var edit = client.Tools.OfType<AIFunction>().Single(f => f.Name == "context_shorten");
        var notes = (System.Text.Json.JsonElement)(await list.InvokeAsync())!;
        string id = notes[0].GetString()!.Split(' ')[0];
        await edit.InvokeAsync(new() { ["id"] = id, ["replacement"] = "short version" });
        await client.GetResponseAsync(messages);
        await edit.InvokeAsync(new() { ["id"] = id, ["replacement"] = "bad" });
        var result = await client.GetResponseAsync(messages);
        await Assert.That(result.Text).IsEqualTo("restored");
        await Assert.That(host.Requests[2]).Contains("bad");
        await Assert.That(host.Requests[3]).Contains("short version");
        await Assert.That(host.Requests[3]).Contains("original user requirement");
        await Assert.That(messages[1].Text).IsEqualTo("a long old note for verification");
    }

    [Test]
    public async Task AcceptedNoteEditSurvivesAStoredSessionAsync()
    {
        const string note = "a long old note for verification";
        var id = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(note)))[..12] + "-1";
        await using var host = await ModelHost.StartAsync(s => s
            .CallsTool("context_shorten", $$"""{"id":"{{id}}","replacement":"short version"}""", "call_edit")
            .Responds("edited").Responds("continued"));
        using var model = host.OpenAI();
        var run = ModelHost.Settings() with { AllowContextEditing = true };
        var agent = model.AsFreeHandAgent(AgentTests.Harness(), run);
        var session = await agent.CreateSessionAsync();
        ChatMessage[] history = [new(ChatRole.User, "original requirement"), new(ChatRole.Assistant, note),
            new(ChatRole.User, "tidy your notes")];
        await Assert.That((await agent.RunAsync(history, session)).Text).Contains("edited");
        await Assert.That(host.Requests[0]).Contains(note);
        await Assert.That(host.Requests[1]).DoesNotContain(note);

        var stored = await agent.SerializeSessionAsync(session);
        var next = model.AsFreeHandAgent(AgentTests.Harness(), run);
        await Assert.That((await next.RunAsync("keep going", await next.DeserializeSessionAsync(stored))).Text).Contains("continued");
        await Assert.That(host.Requests[2]).Contains("short version");
        await Assert.That(host.Requests[2]).DoesNotContain(note);
        await Assert.That(host.Requests[2]).Contains("original requirement");
    }

    [Test]
    public async Task ReasoningRejectedAfterModelSwitchIsRemovedOnceAsync()
    {
        await using var host = await ModelHost.StartAsync(s => s
            .Fails(400, "invalid_request_error", "reasoning item rejected").Responds("recovered"));
        using var client = new FreeHandChatClient(host.OpenAI(), ModelHost.Settings());
        var earlier = new ChatMessage(ChatRole.Assistant,
            [new TextReasoningContent("synthetic trace"), new TextContent("decision")]);
        var result = await client.GetResponseAsync([earlier, new ChatMessage(ChatRole.User, "continue")]);
        await Assert.That(result.Text).IsEqualTo("recovered");
        await Assert.That(host.Requests.Count).IsEqualTo(2);
        await Assert.That(host.Requests.Last()).Contains("decision");
        await Assert.That(host.Requests.Last()).DoesNotContain("synthetic trace");
        await Assert.That(earlier.Contents.Count).IsEqualTo(2);
    }

    private static HarnessAgentOptions Readable(AgentFileStore files)
    {
        var options = AgentTests.Harness();
        options.FileAccessStore = files;
        options.FileAccessProviderOptions = new() { DisableWriteTools = true, DisableReadOnlyToolApproval = true };
        return options;
    }
}
#pragma warning restore MAAI001
