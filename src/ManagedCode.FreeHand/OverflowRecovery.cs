using System.Runtime.ExceptionServices;
using System.Text.Json;
using Microsoft.Agents.AI;
using Microsoft.Agents.AI.Compaction;
using Microsoft.Extensions.AI;

namespace ManagedCode.FreeHand;

#pragma warning disable MAAI001
/// <summary>Summarizes after a provider context overflow through the Agent Framework compaction provider, which keeps the
/// compacted history in the session state for every later request.</summary>
internal sealed class OverflowRecovery(FreeHandOptions options, RunMeter meter, IChatClient model, string cacheKey)
{
    private static readonly JsonSerializerOptions Indented = new(AIJsonUtilities.DefaultOptions) { WriteIndented = true };
    private readonly string _stateKey = $"ManagedCode.FreeHand.Recovery.{cacheKey}";

    private string ActiveKey => $"{_stateKey}.Active";

    /// <summary>Apply the summary an earlier recovery stored in the current session. Other requests pass through.</summary>
    internal async ValueTask<List<ChatMessage>> ApplyAsync(List<ChatMessage> history, CancellationToken token)
    {
        if (AIAgent.CurrentRunContext is not { Session: { } session } run ||
            !session.StateBag.TryGetValue(ActiveKey, out string? active, FreeHandJsonContext.Default.Options) || active is null)
            return history;
        var (conversation, transient) = Split(history);
        var provider = new CompactionProvider(new SummarizationCompactionStrategy(model, CompactionTriggers.Never), _stateKey);
        var context = await provider.InvokingAsync(new(run.Agent, session, new AIContext { Messages = conversation }), token);
        return context.Messages is { } compacted ? Merge(compacted, conversation, transient) : history;
    }

    /// <summary>Summarize everything except the current request and keep the result in the session.</summary>
    internal async Task<UsageDetails?> RecoverAsync(List<ChatMessage> history, ChatOptions request, bool canSave,
        CancellationToken token)
    {
        var (conversation, _) = Split(history);
        var turns = conversation.Where(m => m.Role != ChatRole.System).ToList();
        var preserve = Math.Max(1, turns.AsEnumerable().Reverse().TakeWhile(m => m.Role == ChatRole.User).Count());
        if (AIAgent.CurrentRunContext is not { Session: { } session } run || options.ContextWindow is not { } window ||
            window < 512 || turns.Count <= preserve)
            throw new FreeHandLimitException(RunLimit.Context);

        ChatResponse? summary = null;
        ExceptionDispatchInfo? failure = null;
        var summarizer = model.AsBuilder().Use(
            getResponseFunc: async (messages, _, next, ct) =>
            {
                try
                {
                    meter.Begin();
                    await meter.NotifyAsync(RunEventKind.Calling, ct, "summary");
                    var settings = request.Clone();
                    settings.Tools = null;
                    settings.ToolMode = null;
                    settings.Instructions = null;
                    settings.ResponseFormat = null;
                    settings.ConversationId = null;
                    settings.MaxOutputTokens = Math.Min(2048, window / 4);
                    summary = await next.GetResponseAsync(messages, settings, ct);
                    meter.Record(summary.Usage);
                    await meter.NotifyAsync(RunEventKind.Usage, ct, "summary");
                    if (string.IsNullOrWhiteSpace(summary.Text) || summary.FinishReason == ChatFinishReason.Length)
                        throw new InvalidOperationException("The summary was empty or incomplete.");
                    return summary;
                }
                catch (Exception ex)
                {
                    // MAF restores the excluded groups when summarization fails. Propagate the original failure.
                    failure = ExceptionDispatchInfo.Capture(ex);
                    throw;
                }
            }, getStreamingResponseFunc: null).Build();
        // MAF keeps each tool call and its results atomic. Only the summary input is bounded proactively.
        var bounded = summarizer.AsBuilder().UseChatReducer(new ContextWindowCompactionStrategy(
            window, Math.Min(window / 4, 2048), toolEvictionThreshold: 1, truncationThreshold: 1).AsChatReducer()).Build();
        var summarize = new SummarizationCompactionStrategy(bounded, CompactionTriggers.Always,
            minimumPreservedGroups: preserve, summarizationPrompt: FreeHandInstructions.Summary, target: CompactionTriggers.Never);
        var provider = new CompactionProvider(new SavingCompactionStrategy(summarize, canSave ? SaveAsync : null), _stateKey);
        await provider.InvokingAsync(new(run.Agent, session, new AIContext { Messages = conversation }), token);
        failure?.Throw();
        if (summary is null) throw new FreeHandLimitException(RunLimit.Context);
        session.StateBag.SetValue(ActiveKey, _stateKey, FreeHandJsonContext.Default.Options);
        return summary.Usage;
    }

    // Context providers add transient messages, such as the todo list, to every request. They are not chat history,
    // so the compaction index holds only the conversation. The provider also marks each indexed message as chat
    // history, so it indexes copies: the run's new request messages keep their source and the session still stores them.
    private static (List<ChatMessage> Conversation, List<(int Before, ChatMessage Message)> Transient) Split(
        List<ChatMessage> history)
    {
        List<ChatMessage> conversation = new(history.Count);
        List<(int Before, ChatMessage Message)> transient = [];
        foreach (var message in history)
        {
            if (message.GetAgentRequestMessageSourceType() == AgentRequestMessageSourceType.AIContextProvider)
            {
                transient.Add((conversation.Count, message));
                continue;
            }
            var copy = message.Clone();
            copy.AdditionalProperties = message.AdditionalProperties?.Clone();
            conversation.Add(copy);
        }
        return (conversation, transient);
    }

    // Return each transient message to its place: before the first conversation message that followed it.
    private static List<ChatMessage> Merge(IEnumerable<ChatMessage> compacted, List<ChatMessage> conversation,
        List<(int Before, ChatMessage Message)> transient)
    {
        var positions = new Dictionary<ChatMessage, int>(ReferenceEqualityComparer.Instance);
        for (var i = 0; i < conversation.Count; i++) positions[conversation[i]] = i;
        var result = new List<ChatMessage>(conversation.Count + transient.Count);
        var next = 0;
        foreach (var message in compacted)
        {
            if (positions.TryGetValue(message, out var position))
                while (next < transient.Count && transient[next].Before <= position) result.Add(transient[next++].Message);
            result.Add(message);
        }
        while (next < transient.Count) result.Add(transient[next++].Message);
        return result;
    }

    private async ValueTask<string> SaveAsync(IReadOnlyList<ChatMessage> replaced, CancellationToken token)
    {
        var json = JsonSerializer.Serialize(replaced.ToArray(), Indented);
        var path = $"{RunContext.Folder}/contexts/{RunContext.Digest(json)[..32]}.json";
        await options.Files!.WriteAsync(path, json, token);
        await meter.NotifyAsync(RunEventKind.Archived, token, "context");
        return path;
    }
}
#pragma warning restore MAAI001
