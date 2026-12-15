using System.ClientModel;
using Anthropic.Exceptions;
using CacheControlEphemeral = Anthropic.Models.Messages.CacheControlEphemeral;
using Microsoft.Extensions.AI;
using ChatCompletionOptions = OpenAI.Chat.ChatCompletionOptions;
using OpenAI.Responses;

namespace ManagedCode.FreeHand.Providers;

public enum ProviderProtocol { OpenAIChat, OpenAIResponses, AnthropicMessages }

/// <summary>Apply to the actual SDK client, after transport routing. Existing provider options are preserved.</summary>
public sealed class ProviderPolicy(ProviderProtocol protocol) : IRequestPolicy
{
    // The OpenAI SDK exposes the Chat Completions extension field through JSON Patch.
#pragma warning disable OPENAI001, SCME0001
    public void Prepare(ChatOptions options, IList<ChatMessage> messages, string cacheKey)
    {
        if (protocol == ProviderProtocol.AnthropicMessages)
        {
            // Cache the last real block, before the changing meter. The SDK keeps ownership of model and output limits.
            for (int i = messages.Count - 1; i >= 0; --i)
            {
                if (messages[i].Contents.Count == 0) continue;
                var block = messages[i].Contents[^1];
                if (block.AdditionalProperties?.Values.Any(value => value is CacheControlEphemeral) == true) return;
                AIContent? copy = block switch
                {
                    TextContent text => new TextContent(text.Text),
                    FunctionResultContent result => new FunctionResultContent(result.CallId, result.Result)
                    { Exception = result.Exception },
                    _ => null
                };
                if (copy is null) continue;
                copy.AdditionalProperties = block.AdditionalProperties?.Clone();
                var message = messages[i].Clone();
                message.RawRepresentation = null;
                message.Contents = [.. message.Contents];
                message.Contents[^1] = copy.WithCacheControl(new CacheControlEphemeral());
                messages[i] = message;
                break;
            }
            return;
        }
        var existing = options.RawRepresentationFactory;
        options.RawRepresentationFactory = client =>
        {
            object? previous = existing?.Invoke(client);
            switch (protocol)
            {
                case ProviderProtocol.OpenAIResponses when previous is null or CreateResponseOptions:
                    var response = (CreateResponseOptions?)previous ?? new();
                    response.PromptCacheKey = cacheKey;
                    if (previous is null && options.ConversationId is null) response.StoredOutputEnabled = false;
                    return response;
                case ProviderProtocol.OpenAIChat when previous is null or ChatCompletionOptions:
                    var chat = (ChatCompletionOptions?)previous ?? new();
                    chat.Patch.Set("$.prompt_cache_key"u8, cacheKey);
                    return chat;
                default:
                    throw new InvalidOperationException("Native request options do not match the provider protocol.");
            }
        };
    }
#pragma warning restore OPENAI001, SCME0001

    public RequestFailure Classify(Exception error)
    {
        int? status = error switch
        {
            ClientResultException sdk => sdk.Status,
            AnthropicApiException api => (int)api.StatusCode,
            HttpRequestException http => (int?)http.StatusCode,
            _ => null
        };
        if (status is not (400 or 413 or 422)) return RequestFailure.Other;
        bool Has(string value) => error.Message.Contains(value, StringComparison.OrdinalIgnoreCase);
        if (Has("context_length_exceeded") || Has("maximum context length") || Has("prompt is too long") ||
            Has("context window") || Has("too many input tokens")) return RequestFailure.ContextOverflow;
        // A rejected effort setting is a configuration error. Removing earlier content cannot repair it.
        if (Has("effort")) return RequestFailure.Other;
        if (Has("image") || Has("vision")) return RequestFailure.RejectedImage;
        if (Has("reasoning") || Has("thinking block") || Has("thinking.signature")) return RequestFailure.RejectedReasoning;
        if (Has("invalid context") || Has("invalid message") || Has("invalid role")) return RequestFailure.InvalidContext;
        return RequestFailure.Other;
    }
}
