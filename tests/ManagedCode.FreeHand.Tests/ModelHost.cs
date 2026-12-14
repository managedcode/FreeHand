using System.ClientModel;
using System.ClientModel.Primitives;
using Anthropic;
using Microsoft.Extensions.DependencyInjection;
using ManagedCode.FreeHand.Providers;
using ManagedCode.LlmTestServer.Configuration;
using ManagedCode.LlmTestServer.Conversations;
using ManagedCode.LlmTestServer.Hosting;
using ManagedCode.LlmTestServer.Models;
using ManagedCode.LlmTestServer.Scenarios;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using OpenAI;

namespace ManagedCode.FreeHand.Tests;

internal sealed class ModelHost(WebApplication app, HttpClient http, List<string> requests, string modelId) : IAsyncDisposable
{
    internal const string Model = "gpt-4.1-mini";
    internal const string Claude = "claude-sonnet-4-5";
    internal IReadOnlyList<string> Requests => requests;

    internal static async Task<ModelHost> StartAsync(Action<LlmTestServerScenarioBuilder> scenario, string model = Model,
        Action? requestStarted = null)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddLlmTestServer(options => options.AddModel(model, LlmTestServerModelKind.Chat)
            .AddChatScenario("session", s => scenario(s.ForModel(model))));
        var server = builder.Build();
        var bodies = new List<string>();
        server.Use(async (context, next) =>
        {
            if (context.Request.Method == "POST")
            {
                context.Request.EnableBuffering();
                using var reader = new StreamReader(context.Request.Body, leaveOpen: true);
                bodies.Add(await reader.ReadToEndAsync());
                context.Request.Body.Position = 0;
            }
            var processing = next();
            if (context.Request.Method == "POST") requestStarted?.Invoke();
            await processing;
        });
        server.MapLlmTestServer();
        await server.StartAsync();
        var client = server.GetTestClient();
        client.DefaultRequestHeaders.Add(LlmTestServerConversationHeaders.Id, "test-conversation");
        return new(server, client, bodies, model);
    }

#pragma warning disable OPENAI001
    internal IChatClient OpenAI(bool responses = false)
    {
        var sdk = new OpenAIClient(new ApiKeyCredential("test-key"), new OpenAIClientOptions
        {
            Endpoint = new Uri(http.BaseAddress!, "/openai/v1"),
            Transport = new HttpClientPipelineTransport(http),
            RetryPolicy = new ClientRetryPolicy(0)
        });
        return responses ? sdk.GetResponsesClient().AsIChatClient(modelId) : sdk.GetChatClient(modelId).AsIChatClient();
    }
#pragma warning restore OPENAI001

    internal AnthropicClient Anthropic() => new(new global::Anthropic.Core.ClientOptions
    {
        HttpClient = http,
        BaseUrl = new Uri(http.BaseAddress!, "/anthropic").ToString(),
        ApiKey = "test-key",
        MaxRetries = 0
    });

    internal static FreeHandOptions Settings(ProviderProtocol protocol = ProviderProtocol.OpenAIChat) => new()
    {
        SessionScope = "test-tenant/test-agent/test-channel",
        ContextWindow = 128000,
        Provider = new ProviderPolicy(protocol)
    };

    public async ValueTask DisposeAsync()
    {
        http.Dispose();
        await app.DisposeAsync();
    }
}
