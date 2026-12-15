# ManagedCode.FreeHand for .NET

**This repository is an independent C# fork of [microsoft/FreeHand](https://github.com/microsoft/FreeHand).**
ManagedCode develops and publishes the .NET packages here. Microsoft maintains the upstream project.
This fork is unaffiliated with Microsoft and keeps the original [MIT license](LICENSE).

This C# implementation adapts the [original project](https://github.com/microsoft/FreeHand/tree/a5e3ebefb17393649549ff855551e4fd74bccadc)
for **Microsoft Agent Framework (MAF)** and **Microsoft.Extensions.AI (MEAI)**. The packages add prompt caching,
context recovery, saved tool outputs and request metering to existing .NET applications.

[![Build and test](https://github.com/managedcode/FreeHand/actions/workflows/dotnet.yml/badge.svg)](https://github.com/managedcode/FreeHand/actions/workflows/dotnet.yml)
[![NuGet](https://img.shields.io/nuget/v/ManagedCode.FreeHand)](https://www.nuget.org/packages/ManagedCode.FreeHand)

## Packages for .NET 10

| Package | What it provides |
| --- | --- |
| ManagedCode.FreeHand | A run-scoped Microsoft.Extensions.AI client, recovery, usage, saved outputs and context editing |
| ManagedCode.FreeHand.Providers | Native OpenAI Chat, Responses and Anthropic Messages request policies |
| ManagedCode.FreeHand.AgentFramework | Extensions for MAF HarnessAgentOptions and IChatClient |

## System prompt

The core package exposes [built-in C# constants](https://github.com/managedcode/FreeHand/blob/main/src/ManagedCode.FreeHand/FreeHandInstructions.cs)
with no runtime file or resource loading.

| Constant | Purpose |
| --- | --- |
| `FreeHandInstructions.Original` | [Original Microsoft coding prompt](https://github.com/microsoft/FreeHand/blob/a5e3ebefb17393649549ff855551e4fd74bccadc/src/freehand/prompt.md), verbatim including both placeholders |
| `FreeHandInstructions.Default` | Hosted agents with the tools and skills supplied by the application |
| `FreeHandInstructions.Summary` | Structured checkpoint for MAF compaction, from the same upstream revision |

For a coding host that supplies bash and the editable transcript, set
`HarnessInstructions = FreeHandInstructions.Coding(transcriptPath, imagePart)`.
It substitutes the two original placeholders. Loading a prompt never grants access to the machine.

`AsFreeHandAgent` sets `HarnessAgentOptions.HarnessInstructions` when the host leaves it null.
MAF combines that prefix with the agent's `ChatOptions.Instructions`. Set `HarnessInstructions` to your own
prompt to replace the prefix, or to an empty string to omit it. The host supplies tools, skills and permissions
independently. The MEAI-only example below passes the same instructions explicitly.

## Run an agent

Install the AgentFramework and Providers packages. Pass an authenticated SDK client as `model`.
Build a new client per active run and retain the same opaque cache scope for turns in the same conversation.
The scope should include the tenant, agent and conversation. The cache key is a digest. Use an opaque random session id. Hashing does not anonymize predictable identifiers.

```csharp
using ManagedCode.FreeHand;
using ManagedCode.FreeHand.AgentFramework;
using ManagedCode.FreeHand.Providers;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

var run = new FreeHandOptions
{
    SessionScope = scope,
    ContextWindow = modelWindow,
    Files = authorizedFiles,
    Provider = new ProviderPolicy(ProviderProtocol.OpenAIChat)
};

var options = new HarnessAgentOptions
{
    DisableFileMemory = true,
    DisableWebSearch = true,
    DisableCompaction = true,
    FileAccessStore = authorizedFiles,
    FileAccessProviderOptions = new() { DisableWriteTools = true },
    AgentSkillsSource = new AgentInMemorySkillsSource(authorizedSkills),
    ChatOptions = new() { Instructions = "Verify the order and summarize the outcome." }
};
var agent = model.AsFreeHandAgent(options.WithTodoLoop(4), run);
var session = await agent.CreateSessionAsync();
var result = await agent.RunAsync(question, session);
Console.WriteLine(result.Text);
```

Supply fresh options for each active run. [HarnessAgent](https://learn.microsoft.com/en-us/agent-framework/concepts/harness)
owns the tool loop, approvals, history, agent modes, skills, message injection and OpenTelemetry.
`WithTodoLoop` opts into its todo evaluator. Choose your approval policy on the harness.
Pass only authorized skills and functions. For mid-run input call
`agent.GetService<MessageInjectingChatClient>()!.EnqueueMessagesAsync(session, messages, cancellationToken)`.

For plain MEAI, use the same provider middleware on the existing builder.

```csharp
using var client = model.AsBuilder().UseFunctionInvocation().UseFreeHand(run).Build();
var middleware = client.GetRequiredService<FreeHandChatClient>();
var response = await client.GetResponseAsync(question, new ChatOptions
{
    Instructions = FreeHandInstructions.Default,
    Tools = [..middleware.Tools]
});
Console.WriteLine(middleware.Usage);
```

For large tool catalogs use MEAI's `HostedToolSearchTool` when the provider and model support hosted search.
For other providers add the [ManagedCode.MCPGateway](https://github.com/managedcode/MCPGateway) meta-tools
(`gateway_tools_search`, `gateway_tool_invoke`) through `IMcpGateway`. The tool list then stays the same on every step,
so the provider keeps the cached prompt prefix. Keep tools that need approval in the direct tool list.
FreeHand never changes the tools a request carries.

## Context and resource limits

- Keep stable instructions at the beginning. Supply application metadata through MAF
  `AgentRunOptions.AdditionalProperties` and read it from `AIAgent.CurrentRunContext` inside tools.
  Use `AgentSession.StateBag` for conversation state. Steering is appended as user input.
- Set `Provider` at the SDK boundary. Anthropic uses its native content cache extension and preserves SDK defaults.
  Cache hits depend on the provider and the matching prefix. Usage uses provider counts, including retries.
- Set `CostLimitUsd` and supply cumulative charges through `ReadCostUsd`. The client stops the run at or above
  the limit, including during streaming and before tool execution or recovery. Missing or negative spend blocks a priced run.
  Pass the billing host's `CostLimitReached` cancellation token to interrupt a stalled request without waiting for another update.
  The host must reserve each request before sending it to bound charges and pause the conversation on `RunLimit.Cost`.
- Set the actual model context window. After the provider rejects a context as too long, FreeHand summarizes once
  with the native MAF `SummarizationCompactionStrategy` through a MAF `CompactionProvider`, which keeps the compacted
  history in the session state for every later request and run. Recovery needs an Agent Framework session. Without one,
  or when nothing older than the current request is left to summarize, the overflow ends the run with
  `FreeHandLimitException(RunLimit.Context)`. A host that configures proactive MAF compaction keeps that strategy
  as the sole compaction. Summary failures surface to the host.
- Supply `Files`, an Agent Framework `AgentFileStore` such as the ManagedCode.FileContext
  `ManagedCodeStorageFileStore`, and give the model the MAF file access tools over the same store, for example through
  `HarnessAgentOptions.FileAccessStore`, which `AsFreeHandAgent` uses when `Files` is not set. Then outputs larger than
  `OutputCharacters` (40,000 by default) keep their head and tail in context, and the complete text is saved under
  `freehand/outputs/`. The conversation that recovery replaces is saved under `freehand/contexts/`, and the summary names
  that file. The model reads the lines it needs with `file_access_read_lines`. Without such a reader, outputs stay whole.
- Editing is opt-in. The model can shorten older assistant notes only. Rejected edits roll back.
  Accepted edits are kept in the Agent Framework session, so later runs send the shortened notes.
- The client repairs calls left without a result (calls the provider ran itself keep their own results), removes rejected images or reasoning on a classified request error,
  retries empty replies up to three times, and continues truncated text once. It never retries a partially
  delivered stream or invokes a failed tool on its own.
- Subscribe to the MAF OpenTelemetry source and retry meter named `ManagedCode.FreeHand`.
  Leave sensitive data disabled. Use `ObserveAsync` for structured per-request events.
  `Completed` describes a model step. The host owns the final task outcome.

## Optional local worker commands

`WorkerCommands` adds per-run background jobs, status checks and timeout selection to a host's
named command delegates. It never starts processes. See [the executable example](tests/ManagedCode.FreeHand.Tests/WorkerTests.cs)
for [MAF LocalShellExecutor](https://learn.microsoft.com/en-us/agent-framework/integrations/by-component/tools/shell-tools?pivots=programming-language-csharp)
with a clean environment and an exact local policy. The host sets the executor timeout, controls output retention
and disposes the scope at task end. A status check waits for the job at most `timeoutSeconds` and reports `running`
when the job continues. Disposal cancels every job and waits for them at most the configured maximum duration. Only supply authorized commands for the current workspace.
The host owns isolation. The model chooses a name and cannot supply executable text or environment variables.

## Build and verify

```sh
dotnet build ManagedCode.FreeHand.slnx
dotnet test --solution ManagedCode.FreeHand.slnx --no-build
dotnet pack ManagedCode.FreeHand.slnx -c Release -o artifacts
```

TUnit exercises the SDK clients over HTTP with ManagedCode.LlmTestServer. No cloud API keys are needed.
To measure request overhead, run the focused Release test on an otherwise idle machine.

```sh
dotnet test --solution ManagedCode.FreeHand.slnx -c Release --no-build --treenode-filter '/*/*/PerformanceTests/*' --output Detailed
```

The test warms up both clients and measures 32 requests each with a 101-message history. The samples
include the local HTTP server and SDK. Allocation counts cover the entire test process. Compare several
runs before attributing any difference to the library.
