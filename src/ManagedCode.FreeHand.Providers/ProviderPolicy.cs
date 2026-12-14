using System.ClientModel;
using Anthropic.Exceptions;
using Anthropic.Models.Messages;
using Microsoft.Extensions.AI;
using OpenAI.Chat;
using OpenAI.Responses;

namespace ManagedCode.FreeHand.Providers;

public enum ProviderProtocol { OpenAIChat, OpenAIResponses, AnthropicMessages }

/// <summary>Apply to the actual SDK client, after transport routing. Existing provider options are preserved.</summary>
public sealed class ProviderPolicy(ProviderProtocol protocol) : IRequestPolicy
{
    // The OpenAI SDK exposes the Chat Completions extension field through JSON Patch.
#pragma warning disable OPENAI001, SCME0001
    public void Prepare(ChatOptions options, string cacheKey)
    {
        var existing = options.RawRepresentationFactory;
        options.RawRepresentationFactory = client =>
        {
            object? previous = existing?.Invoke(client);
            switch (protocol)
            {
                case ProviderProtocol.OpenAIResponses when previous is null or CreateResponseOptions:
                    var response = (CreateResponseOptions?)previous ?? new();
                    response.PromptCacheKey = cacheKey;
                    return response;
                case ProviderProtocol.OpenAIChat when previous is null or ChatCompletionOptions:
                    var chat = (ChatCompletionOptions?)previous ?? new();
                    chat.Patch.Set("$.prompt_cache_key"u8, cacheKey);
                    return chat;
                case ProviderProtocol.AnthropicMessages when previous is MessageCreateParams parameters:
                    return parameters with { CacheControl = parameters.CacheControl ?? new CacheControlEphemeral() };
                case ProviderProtocol.AnthropicMessages when previous is null:
                    return new MessageCreateParams
                    {
                        CacheControl = new CacheControlEphemeral(),
                        Messages = [],
                        Model = options.ModelId ?? client.GetService<ChatClientMetadata>()?.DefaultModelId
                            ?? throw new InvalidOperationException("Anthropic requires a model."),
                        MaxTokens = options.MaxOutputTokens
                            ?? throw new InvalidOperationException("Anthropic requires an output token limit.")
                    };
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
        if (Has("image") || Has("vision")) return RequestFailure.RejectedImage;
        if (Has("reasoning") || Has("thinking block") || Has("thinking.signature")) return RequestFailure.RejectedReasoning;
        if (Has("invalid_request_error") || Has("messages") || Has("invalid context")) return RequestFailure.InvalidContext;
        return RequestFailure.Other;
    }
}
