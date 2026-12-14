# ManagedCode.FreeHand for .NET

**This repository is an independent C# fork of [microsoft/FreeHand](https://github.com/microsoft/FreeHand).**
ManagedCode develops and publishes the .NET packages here. Microsoft maintains the upstream project.
This fork is unaffiliated with Microsoft and keeps the original [MIT license](LICENSE).

The upstream project is a Python coding agent with its own CLI and desktop UI.
This fork adapts its prompt caching, context recovery, resource meter and on-demand tools for applications
built with **Microsoft Agent Framework (MAF)** and **Microsoft.Extensions.AI (MEAI)**.
Use it in an existing .NET application to run an agent, track usage and recover from provider errors.
The .NET libraries run without Python. See the [original documentation](README.upstream.md)
for the upstream CLI and [the upstream source revision](https://github.com/microsoft/FreeHand/tree/a5e3ebefb17393649549ff855551e4fd74bccadc)
for the starting point of this fork.

[![Build and test](https://github.com/managedcode/FreeHand/actions/workflows/dotnet.yml/badge.svg)](https://github.com/managedcode/FreeHand/actions/workflows/dotnet.yml)
[![NuGet](https://img.shields.io/nuget/v/ManagedCode.FreeHand)](https://www.nuget.org/packages/ManagedCode.FreeHand)

## Packages for .NET 10

| Package | What it provides |
| --- | --- |
| ManagedCode.FreeHand | A run-scoped Microsoft.Extensions.AI client, recovery, usage, context editing and tool discovery |
| ManagedCode.FreeHand.Providers | Native OpenAI Chat, Responses and Anthropic Messages request policies |
| ManagedCode.FreeHand.AgentFramework | Microsoft Agent Framework planning, todo completion loops and OpenTelemetry |

## Run an agent

Install the AgentFramework and Providers packages. Pass an authenticated SDK client as `model`.
Build a new client per active run and retain the same opaque cache scope for turns in the same conversation.
The scope should include the tenant, agent and conversation. The cache key is a digest.

```csharp
using ManagedCode.FreeHand;
using ManagedCode.FreeHand.AgentFramework;
using ManagedCode.FreeHand.Providers;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

var discovery = new ToolDiscovery(authorizedFunctions);
using var client = new FreeHandChatClient(model, new FreeHandOptions
{
    SessionScope = scope,
    ContextWindow = modelWindow,
    TimeLimit = TimeSpan.FromMinutes(5),
    Provider = new ProviderPolicy(ProviderProtocol.OpenAIResponses),
    Archive = new SessionArchive(),
    AllowContextEditing = true
}, discovery);
var agent = client.CreateAgent(new ChatClientAgentOptions
{
    ChatOptions = new ChatOptions { Instructions = "Verify the order and summarize the outcome." }
}, maxIterations: 4);
var session = await agent.CreateSessionAsync();
var result = await agent.RunAsync(question, session);
Console.WriteLine(result.Text);
Console.WriteLine(client.Usage);
```

For plain MEAI, pass `client.Tools` to `ChatOptions.Tools` and use function invocation **outside**
the FreeHand client. For MAF, `CreateAgent` adds these tools to the agent. Search controls schema presentation.
Authorization, user approvals and idempotent writes remain the tool owner's responsibility. Never include a
function the caller cannot use. Plan mode provides guidance. Enforce permissions separately.

## Context and resource limits

- Keep stable instructions at the beginning. Supply application metadata through MAF
  `AgentRunOptions.AdditionalProperties` and read it from `AIAgent.CurrentRunContext` inside tools.
  Use `AgentSession.StateBag` for conversation state. Steering is appended as user input.
- Set `Provider` at the SDK boundary. Anthropic needs a model id and an explicit output budget.
  Cache hits depend on the provider and the matching prefix. Usage uses provider counts, including retries.
- Use `ReadCostUsd` for the host's priced cumulative usage. The client stops before the next request.
  The billing host must reserve the current request before sending it to guarantee a hard spending cap.
- Supply `IRunArchive` to preserve context on overflow and keep full tool text behind scoped references.
  `SessionArchive` is volatile. Use authorized persistent storage for recoverable runs. Set the actual
  model context window. A rejected request triggers at most one summary and replay. Earlier context is
  condensed with a bounded input, while the newest request and complete tool pairs stay together.
- Editing is opt-in. The model can shorten older assistant notes only. Rejected edits roll back.
  Outputs larger than 40,000 characters are reduced to the head and tail when an archive is configured.
- The client repairs unpaired calls, removes rejected images or reasoning on a classified request error,
  retries empty replies up to three times, and continues truncated text once. It never retries a partially
  delivered stream or invokes a failed tool on its own.
- Subscribe to the `ManagedCode.FreeHand` ActivitySource and Meter through OpenTelemetry.
  The instrumented agent disables sensitive data. Use `ObserveAsync` for structured per-request events.
  `Completed` describes a model step. The host owns the final task outcome.

## Optional local worker commands

`WorkerCommands` exposes one MEAI `shell` function. The local host supplies named commands with fixed
absolute executables, arguments, working directories, environment and a timeout ceiling. The model chooses
a command name, timeout and foreground or background operation. It can query a returned job id.
The host must drain stdout and stderr concurrently, honor cancellation and return a protected output reference.
Dispose the scope when the task ends. This process launcher is not a sandbox. Only supply commands authorized
for the active user and workspace. Do not pass credentials or load commands from a remote prompt.

## Build and verify

```sh
dotnet build ManagedCode.FreeHand.slnx
dotnet test --solution ManagedCode.FreeHand.slnx --no-build
dotnet pack ManagedCode.FreeHand.slnx -c Release -o artifacts
```

TUnit exercises the SDK clients over HTTP with ManagedCode.LlmTestServer. No cloud API keys are needed.
