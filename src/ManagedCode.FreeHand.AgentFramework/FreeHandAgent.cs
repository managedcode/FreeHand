using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace ManagedCode.FreeHand.AgentFramework;

#pragma warning disable MAAI001, MEAI001
public static class FreeHandAgent
{
    public const string Execute = "execute";

    /// <summary>Opt in to the built-in execute mode and todo evaluator on a fresh harness configuration.</summary>
    public static HarnessAgentOptions WithTodoLoop(this HarnessAgentOptions options, int maxIterations)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxIterations);
        options.DisableTodoProvider = false;
        options.DisableAgentModeProvider = false;
        options.AgentModeProviderOptions ??= new() { DefaultMode = Execute, DisableModeSetTool = true };
        var evaluators = options.LoopEvaluators?.ToList() ?? [];
        if (!evaluators.OfType<TodoCompletionLoopEvaluator>().Any())
            evaluators.Add(new TodoCompletionLoopEvaluator(new() { Modes = [Execute] }));
        options.LoopEvaluators = evaluators;
        options.LoopAgentOptions ??= new();
        options.LoopAgentOptions.MaxIterations = maxIterations;
        return options;
    }

    /// <summary>Configure a fresh, run-scoped HarnessAgentOptions. MAF owns sessions, skills, approval,
    /// injection, tool invocation, loop evaluation and telemetry. Supply an explicit skills source on servers.</summary>
    public static AIAgent AsFreeHandAgent(this IChatClient model, HarnessAgentOptions options, FreeHandOptions run,
        ILoggerFactory? loggerFactory = null, bool enableTools = true, ToolDiscovery? discovery = null)
    {
        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(run);
        if (!enableTools && discovery is not null)
            throw new ArgumentException("Discovery requires tools.", nameof(discovery));

        // The host may select its own proactive strategy. Never summarize the same request twice.
        var proactive = options.DisableCompaction is not true && (options.CompactionStrategy is not null ||
            options.MaxContextWindowTokens.HasValue && options.MaxOutputTokens.HasValue);
        run = run with
        {
            ContextWindow = run.ContextWindow ?? options.MaxContextWindowTokens,
            RecoverOverflow = run.RecoverOverflow && !proactive
        };
        if (discovery is not null && options.ChatOptions?.Tools?.OfType<HostedToolSearchTool>().Any() is true)
            throw new ArgumentException("Choose native hosted search or local discovery, never both.", nameof(discovery));
        var client = model.AsBuilder().UseFreeHand(run, discovery).Build();
        // HarnessAgent copies its settings at construction. Keep run-bound functions out of the host template.
        var original = (options.ChatOptions, options.HarnessInstructions, options.OpenTelemetrySourceName);
        try
        {
            options.HarnessInstructions ??= FreeHandInstructions.Default;
            options.OpenTelemetrySourceName ??= FreeHandChatClient.SourceName;
            if (enableTools)
            {
                var chat = options.ChatOptions?.Clone() ?? new();
                var helpers = client.GetRequiredService<FreeHandChatClient>().Tools;
                chat.Tools = [.. chat.Tools ?? [], .. helpers];
                options.ChatOptions = chat;
            }
            return client.AsHarnessAgent(options, loggerFactory);
        }
        finally
        {
            (options.ChatOptions, options.HarnessInstructions, options.OpenTelemetrySourceName) = original;
        }
    }
}
#pragma warning restore MAAI001, MEAI001
