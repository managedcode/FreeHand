using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace ManagedCode.FreeHand.AgentFramework;

// MAF currently marks its mode and loop APIs as experimental.
#pragma warning disable MAAI001
public static class FreeHandAgent
{
    public const string Plan = "plan";
    public const string Execute = "execute";

    /// <summary>Keep custom providers, instructions, approval requirements, and history owned by the caller.</summary>
    public static AIAgent CreateAgent(this FreeHandChatClient client, ChatClientAgentOptions options,
        int maxIterations, string initialMode = Execute)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxIterations);
        if (initialMode is not (Plan or Execute)) throw new ArgumentOutOfRangeException(nameof(initialMode));
        var settings = options.Clone();
        var chat = settings.ChatOptions?.Clone() ?? new();
        chat.Tools = [.. chat.Tools ?? [], .. client.Tools];
        settings.ChatOptions = chat;
        settings.AIContextProviders =
        [
            ..settings.AIContextProviders ?? [],
            new TodoProvider(),
            new AgentModeProvider(new AgentModeProviderOptions
            {
                DefaultMode = initialMode,
                Modes =
                [
                    new(Plan, "Clarify the objective and prepare a todo list. Ask for approval before execution."),
                    new(Execute, "For multi-step work, track outstanding tasks and complete them after verifying results.")
                ],
                DisableModeSetTool = true
            })
        ];
        return client.AsAIAgent(settings).WithTodoLoop(maxIterations);
    }

    /// <summary>Compose over an existing agent with a TodoProvider, including MAF HarnessAgent.</summary>
    public static AIAgent WithTodoLoop(this AIAgent agent, int maxIterations)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxIterations);
        var loop = new LoopAgent(agent,
            new TodoCompletionLoopEvaluator(new() { Modes = [Execute] }),
            new LoopAgentOptions { MaxIterations = maxIterations });
        return loop.AsBuilder().UseOpenTelemetry(FreeHandChatClient.SourceName,
            configure: telemetry => telemetry.EnableSensitiveData = false).Build();
    }
}
#pragma warning restore MAAI001
