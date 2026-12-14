using Microsoft.Extensions.AI;

namespace ManagedCode.FreeHand.Tests;

public sealed class ContextTests
{
    [Test]
    public async Task OverflowArchivesThenSummarizesAndKeepsTheNextTurnCompactAsync()
    {
        await using var host = await ModelHost.StartAsync(s => s
            .Fails(400, "context_length_exceeded", "maximum context length exceeded")
            .Responds("Objective: invoice. Completed work: verified. Remaining: confirm.")
            .Responds("confirmed").Responds("done"));
        var archive = new SessionArchive();
        using var client = new FreeHandChatClient(host.OpenAI(), ModelHost.Settings() with { Archive = archive });
        List<ChatMessage> input = [new(ChatRole.User, "original ticket"), new(ChatRole.Assistant, "verified"),
            new(ChatRole.User, "please confirm")];
        var first = await client.GetStreamingResponseAsync(input).ToChatResponseAsync();
        await Assert.That(first.Text).IsEqualTo("confirmed");
        input.AddRange(first.Messages);
        input.Add(new(ChatRole.User, "finish"));
        var last = await client.GetResponseAsync(input);
        await Assert.That(last.Text).IsEqualTo("done");
        await Assert.That(archive.Contexts.Single().Value.First().Text).IsEqualTo("original ticket");
        await Assert.That(host.Requests[1]).Contains("original ticket");
        await Assert.That(host.Requests[1]).Contains("constraints");
        await Assert.That(host.Requests[2]).Contains("please confirm");
        await Assert.That(host.Requests[3]).DoesNotContain("original ticket");
        await Assert.That(host.Requests[3]).Contains("Objective: invoice");
        await Assert.That(client.Usage.Requests).IsEqualTo(4);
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
        await client.GetResponseAsync(input);
        await client.GetResponseAsync(input);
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
