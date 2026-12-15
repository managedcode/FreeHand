using System.Text.Json;
using ManagedCode.FreeHand.Providers;
using Microsoft.Extensions.AI;

namespace ManagedCode.FreeHand.Tests;

public sealed class ProtocolTests
{
    [Test]
    [Arguments(false, false)]
    [Arguments(false, true)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public async Task CachedPrefixHasOneOpaqueKeyAndUsageAsync(bool responses, bool stream)
    {
        await using var host = await ModelHost.StartAsync(s => s.Responds("ok").Responds("next"));
        var policy = responses ? ProviderProtocol.OpenAIResponses : ProviderProtocol.OpenAIChat;
        using var client = new FreeHandChatClient(host.OpenAI(responses), ModelHost.Settings(policy));
        var options = new ChatOptions { Instructions = string.Join(' ', Enumerable.Repeat("stable analytical prefix", 1200)) };
        var first = await SendAsync(client, options, stream);
        var second = await SendAsync(client, options, stream);
        await Assert.That(first.Text).IsEqualTo("ok");
        await Assert.That(second.Text).IsEqualTo("next");
        await Assert.That(client.Usage.Requests).IsEqualTo(2);
        await Assert.That(client.Usage.CachedInput).IsGreaterThan(0);
        await Assert.That(client.Usage.Total).IsEqualTo(first.Usage!.TotalTokenCount!.Value + second.Usage!.TotalTokenCount!.Value);
        var keys = host.Requests.Select(r => JsonSerializer.Deserialize<JsonElement>(r)
            .GetProperty("prompt_cache_key").GetString()).ToArray();
        await Assert.That(keys[0]!.Length).IsEqualTo(64);
        await Assert.That(keys[1]).IsEqualTo(keys[0]);
        await Assert.That(host.Requests[1]).DoesNotContain("test-tenant");
        await Assert.That(host.Requests[1]).Contains("Step 2/");
        await Assert.That(options.RawRepresentationFactory).IsNull();
    }

    [Test]
    public async Task RemoteResponsesHistoryDoesNotAccumulateLocalMetersAsync()
    {
        await using var host = await ModelHost.StartAsync(s => s.Responds("first").Responds("second"));
        using var client = new FreeHandChatClient(host.OpenAI(true), ModelHost.Settings(ProviderProtocol.OpenAIResponses));
#pragma warning disable OPENAI001
        var first = await client.GetResponseAsync("start", new ChatOptions
        {
            RawRepresentationFactory = _ => new OpenAI.Responses.CreateResponseOptions { StoredOutputEnabled = true }
        });
#pragma warning restore OPENAI001
        await Assert.That(first.ConversationId).IsNotNull();
        var next = await client.GetResponseAsync("finish", new ChatOptions { ConversationId = first.ConversationId });
        await Assert.That(next.Text).Contains("second");
        await Assert.That(host.Requests.Last()).Contains("previous_response_id");
        await Assert.That(host.Requests.Last()).DoesNotContain("[Step ");
    }

    [Test]
    public async Task AnthropicUsesNativeCacheBoundaryAndConfiguredClientBudgetAsync()
    {
        await using var host = await ModelHost.StartAsync(s => s.Responds("ok"), ModelHost.Claude);
        using var sdk = host.Anthropic();
        using var client = new FreeHandChatClient(sdk.AsIChatClient(ModelHost.Claude, 64),
            ModelHost.Settings(ProviderProtocol.AnthropicMessages));
        var answer = await SendAsync(client, new() { ModelId = ModelHost.Claude }, true);
        await Assert.That(answer.Text).IsEqualTo("ok");
        var wire = JsonSerializer.Deserialize<JsonElement>(host.Requests.Single());
        await Assert.That(wire.GetProperty("max_tokens").GetInt32()).IsEqualTo(64);
        var content = wire.GetProperty("messages")[0].GetProperty("content")[0];
        await Assert.That(content.GetProperty("cache_control").GetProperty("type").GetString()).IsEqualTo("ephemeral");
        await Assert.That(content.GetProperty("text").GetString()).IsEqualTo("work");
    }

    private static Task<ChatResponse> SendAsync(IChatClient client, ChatOptions options, bool stream) =>
        stream ? client.GetStreamingResponseAsync("work", options).ToChatResponseAsync() : client.GetResponseAsync("work", options);

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task EmptyResponsesNeverPolluteHistoryAndAllCostsCountAsync(bool stream)
    {
        await using var host = await ModelHost.StartAsync(s => s.Responds(" ").Responds(" ").Responds(" ").Responds("done"));
        var events = new List<RunEvent>();
        using var client = new FreeHandChatClient(host.OpenAI(), ModelHost.Settings() with
        {
            ObserveAsync = (item, _) => { events.Add(item); return ValueTask.CompletedTask; }
        });
        var result = await SendAsync(client, new(), stream);
        await Assert.That(result.Text).IsEqualTo("done");
        await Assert.That(host.Requests.Count).IsEqualTo(4);
        await Assert.That(host.Requests.Last()).DoesNotContain("assistant");
        await Assert.That(events.Count(e => e.Code == "empty")).IsEqualTo(3);
        await Assert.That(result.Usage!.TotalTokenCount).IsEqualTo(client.Usage.Total);
        await Assert.That(client.Usage.Input).IsGreaterThan(0);
    }

    [Test]
    public async Task CannotSpendAgainAfterBudgetRunsOutAsync()
    {
        await using var host = await ModelHost.StartAsync(s => s.Responds(" ").Responds("excess"));
        using var client = new FreeHandChatClient(host.OpenAI(), ModelHost.Settings() with
        {
            CostLimitUsd = .02m,
            ReadCostUsd = () => .02m * host.Requests.Count
        });
        await Assert.That(async () => await client.GetResponseAsync("work")).Throws<FreeHandLimitException>();
        await Assert.That(host.Requests.Count).IsEqualTo(1);
    }

    [Test]
    public async Task DeadlineCancelsActiveHttpRequestAsync()
    {
        var clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider();
        await using var host = await ModelHost.StartAsync(s => s.Responds("late").DelaysBy(9000),
            requestStarted: () => clock.Advance(TimeSpan.FromSeconds(2)));
        using var client = new FreeHandChatClient(host.OpenAI(), ModelHost.Settings() with
        {
            Clock = clock,
            TimeLimit = TimeSpan.FromSeconds(1)
        });
        var timeout = await Assert.That(async () => await client.GetResponseAsync("work")).Throws<FreeHandLimitException>();
        await Assert.That(timeout?.Limit).IsEqualTo(RunLimit.Time);
        await Assert.That(host.Requests.Count).IsEqualTo(1);
    }

    [Test]
    public async Task RejectedEffortFailsWithoutRemovingReasoningAsync()
    {
        await using var host = await ModelHost.StartAsync(s => s
            .Fails(400, "invalid_request_error", "Unsupported value: 'reasoning_effort' does not support 'minimal' with this model.")
            .Responds("unexpected"));
        using var client = new FreeHandChatClient(host.OpenAI(), ModelHost.Settings());
        var earlier = new ChatMessage(ChatRole.Assistant, [new TextReasoningContent("trace"), new TextContent("decision")]);
        await Assert.That(async () => await client.GetResponseAsync([earlier, new ChatMessage(ChatRole.User, "continue")]))
            .Throws<System.ClientModel.ClientResultException>();
        await Assert.That(host.Requests.Count).IsEqualTo(1);
    }

    [Test]
    public async Task RejectsInvalidCredentialsWithoutAnyRetryAsync()
    {
        await using var host = await ModelHost.StartAsync(s => s.Fails(401, "unauthorized", "invalid image token"));
        using var client = new FreeHandChatClient(host.OpenAI(), ModelHost.Settings());
        await Assert.That(async () => await client.GetResponseAsync("work")).Throws<System.ClientModel.ClientResultException>();
        await Assert.That(host.Requests.Count).IsEqualTo(1);
    }
    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task LengthLimitContinuesOnlyUnstructuredTextAsync(bool structured)
    {
        var firstPart = structured ? """{"part":1}""" : "part one";
        await using var host = await ModelHost.StartAsync(s => s.Responds(firstPart).Responds(" part two"));
        // LlmTestServer Chat Completions always sends stop for text. Apply a local output cap
        // at the MEAI boundary to exercise continuation through the real HTTP client.
        using var provider = host.OpenAI().AsBuilder().Use(getResponseFunc: async (messages, options, next, token) =>
        {
            var response = await next.GetResponseAsync(messages, options, token);
            response.FinishReason = ChatFinishReason.Length;
            return response;
        }, getStreamingResponseFunc: null).Build();
        using var client = new FreeHandChatClient(provider, ModelHost.Settings());
        var options = new ChatOptions { ResponseFormat = structured ? ChatResponseFormat.Json : ChatResponseFormat.Text };
        var result = await client.GetResponseAsync("finish this", options);
        await Assert.That(string.Concat(result.Messages.Select(m => m.Text))).IsEqualTo(structured ? firstPart : "part one part two");
        await Assert.That(host.Requests.Count).IsEqualTo(structured ? 1 : 2);
        if (!structured) await Assert.That(host.Requests[1]).Contains("part one");
        await Assert.That(result.FinishReason).IsEqualTo(ChatFinishReason.Length);
    }

}
