using Microsoft.Extensions.AI;

namespace ManagedCode.FreeHand.Tests;

public sealed class ContextTests
{
    [Test]
    public async Task RecreatedClientRestoresOnlyTheMatchingCompactedPrefixAsync()
    {
        await using var host = await ModelHost.StartAsync(s => s
            .Fails(400, "context_length_exceeded", "maximum context length exceeded")
            .Responds("Checkpoint 19").Responds("confirmed").Responds("done").Responds("different"));
        var archive = new SessionArchive();
        var run = ModelHost.Settings() with { Archive = archive, SessionState = new() };
        List<ChatMessage> history = [new(ChatRole.User, "initial ticket"),
            new(ChatRole.Assistant, "replied") { AdditionalProperties = new() { ["field"] = "untouched" } },
            new(ChatRole.User, "check the receipt")];
        using var first = new FreeHandChatClient(host.OpenAI(), run);
        var response = await first.GetResponseAsync(history);
        history.AddRange(response.Messages);
        history.Add(new(ChatRole.User, "finish"));
        using var second = new FreeHandChatClient(host.OpenAI(), run);
        await second.GetResponseAsync(history);
        await Assert.That(history[1].AdditionalProperties!.Count).IsEqualTo(1);
        await Assert.That(archive.Contexts.Count).IsEqualTo(1);
        await Assert.That(host.Requests.Last()).Contains("Checkpoint 19");
        await Assert.That(host.Requests.Last()).DoesNotContain("initial ticket");
        await Assert.That(host.Requests.Last()).Contains("finish");
        history[0] = new(ChatRole.User, "another ticket");
        await second.GetResponseAsync(history);
        await Assert.That(host.Requests.Last()).DoesNotContain("Checkpoint 19");
        await Assert.That(host.Requests.Last()).Contains("another ticket");
    }

    [Test]
    public async Task ArchiveRequiresAnAccessibleReaderBeforeClippingAsync()
    {
        await using var host = await ModelHost.StartAsync(s => s.Responds("received"));
        var archive = new SessionArchive();
        using var client = new FreeHandChatClient(host.OpenAI(),
            ModelHost.Settings() with { Archive = archive, OutputCharacters = 256 });
        ChatMessage[] input = [new(ChatRole.User, "read the full result"),
            new(ChatRole.Assistant, [new FunctionCallContent("call_text", "read")]),
            new(ChatRole.Tool, [new FunctionResultContent("call_text", new string('a', 500) + "middle" + new string('b', 500))])];
        await client.GetResponseAsync(input);
        await Assert.That(archive.Outputs.Any()).IsFalse();
        await Assert.That(host.Requests.Single()).Contains("middle");
        await Assert.That(host.Requests.Single()).DoesNotContain("read_run_output");
    }

    [Test]
    public async Task AChargedSummaryCannotStartAnUnaffordableReplayAsync()
    {
        await using var host = await ModelHost.StartAsync(s => s
            .Fails(400, "context_length_exceeded", "maximum context length")
            .Responds("shortened").Responds("over budget"));
        using var client = new FreeHandChatClient(host.OpenAI(), ModelHost.Settings() with
        {
            Archive = new SessionArchive(),
            CostLimitUsd = .02m,
            ReadCostUsd = () => .01m * host.Requests.Count
        });
        ChatMessage[] input = [new(ChatRole.User, "old work"), new(ChatRole.Assistant, "done"), new(ChatRole.User, "continue")];
        var failure = await Assert.That(async () => await client.GetResponseAsync(input)).Throws<FreeHandLimitException>();
        await Assert.That(failure?.Limit).IsEqualTo(RunLimit.Cost);
        await Assert.That(host.Requests.Count).IsEqualTo(2);
        await Assert.That(host.Requests.Last()).Contains("## Goal");
    }

    [Test]
    public async Task OverflowArchivesThenSummarizesAndKeepsTheNextTurnCompactAsync()
    {
        await using var host = await ModelHost.StartAsync(s => s
            .Fails(400, "context_length_exceeded", "maximum context length exceeded")
            .Responds("Objective: invoice. Completed work: verified. Remaining: confirm.")
            .Responds("confirmed").Responds("done"));
        var archive = new SessionArchive();
        using var pipeline = host.OpenAI().AsBuilder().UseFreeHand(ModelHost.Settings() with { Archive = archive }).Build();
        var client = pipeline.GetRequiredService<FreeHandChatClient>();
        List<ChatMessage> input = [new(ChatRole.User, "original ticket"), new(ChatRole.Assistant, "verified"),
            new(ChatRole.User, "please confirm")];
        var first = await client.GetStreamingResponseAsync(input).ToChatResponseAsync();
        await Assert.That(first.Text).IsEqualTo("confirmed");
        await Assert.That(input[1].AdditionalProperties).IsNull();
        input.AddRange(first.Messages);
        input.Add(new(ChatRole.User, "finish"));
        var last = await client.GetResponseAsync(input);
        await Assert.That(last.Text).IsEqualTo("done");
        await Assert.That(archive.Contexts.Single().Value.First().Text).IsEqualTo("original ticket");
        await Assert.That(host.Requests[1]).Contains("original ticket");
        await Assert.That(host.Requests[1]).Contains("## Constraints");
        await Assert.That(host.Requests[2]).Contains("please confirm");
        await Assert.That(host.Requests[3]).DoesNotContain("original ticket");
        await Assert.That(host.Requests[3]).Contains("Objective: invoice");
        await Assert.That(client.Usage.Requests).IsEqualTo(4);
    }

    [Test]
    public async Task FailedSummaryNeverResendsTheOriginalOrLosesTheArchiveAsync()
    {
        await using var host = await ModelHost.StartAsync(s => s
            .Fails(400, "context_length_exceeded", "maximum context length exceeded").Responds(" "));
        var archive = new SessionArchive();
        using var client = host.OpenAI().AsBuilder().UseFreeHand(ModelHost.Settings() with { Archive = archive }).Build();
        ChatMessage[] history = [new(ChatRole.User, "first ticket"), new(ChatRole.Assistant, "verified"), new(ChatRole.User, "next")];
        await Assert.That(async () => await client.GetResponseAsync(history)).Throws<InvalidOperationException>();
        await Assert.That(host.Requests.Count).IsEqualTo(2);
        await Assert.That(archive.Contexts.Count).IsEqualTo(1);
    }

    [Test]
    public async Task OverflowCannotLoopOrDiscardSingleUserInstructionAsync()
    {
        await using var host = await ModelHost.StartAsync(s => s.Fails(400, "context_length_exceeded", "maximum context length"));
        using var client = new FreeHandChatClient(host.OpenAI(), ModelHost.Settings() with { Archive = new SessionArchive() });
        await Assert.That(async () => await client.GetResponseAsync("unique request")).Throws<FreeHandLimitException>();
        await Assert.That(host.Requests.Count).IsEqualTo(1);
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
    public async Task ArchivesCompleteToolResultAndProvidesAuthorizedRangeReadAsync()
    {
        await using var host = await ModelHost.StartAsync(s => s.Responds("stored").Responds("read"));
        var archive = new SessionArchive();
        using var client = new FreeHandChatClient(host.OpenAI(), ModelHost.Settings() with { Archive = archive });
        string output = "head" + new string('a', 25000) + "middle" + new string('b', 25000) + "tail";
        ChatMessage[] input =
        [
            new(ChatRole.User, "inspect"),
            new(ChatRole.Assistant, [new FunctionCallContent("call_get", "get")]),
            new(ChatRole.Tool, [new FunctionResultContent("call_get", output)])
        ];
        var options = new ChatOptions { Tools = [.. client.Tools] };
        await client.GetResponseAsync(input, options);
        await client.GetResponseAsync(input, options);
        var reference = archive.Outputs.Single();
        await Assert.That(host.Requests.First()).Contains(reference);
        await Assert.That(host.Requests.First()).Contains("head");
        await Assert.That(host.Requests.First()).Contains("tail");
        await Assert.That(host.Requests.First()).DoesNotContain("middle");
        await Assert.That(await archive.ReadAsync(reference, 0, output.Length, default)).IsEqualTo(output);
        var read = client.Tools.OfType<AIFunction>().Single(f => f.Name == "read_run_output");
        var slice = await read.InvokeAsync(new() { ["reference"] = reference, ["offset"] = 25004, ["count"] = 6 });
        await Assert.That(slice!.ToString()).IsEqualTo("middle");
        await Assert.That(async () => await read.InvokeAsync(new()
        {
            ["reference"] = "alien",
            ["offset"] = 0,
            ["count"] = 1
        })).Throws<UnauthorizedAccessException>();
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

}
