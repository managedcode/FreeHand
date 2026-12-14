using Microsoft.Agents.AI.Compaction;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.AI;

namespace ManagedCode.FreeHand;

/// <summary>Install below function invocation and above the billed provider. Scope to one active run.</summary>
public sealed class FreeHandChatClient : DelegatingChatClient
{
    public const string SourceName = "ManagedCode.FreeHand";
    private readonly FreeHandOptions _options;
    private readonly RunContext _context;
    private readonly RunMeter _meter;
    private readonly ToolDiscovery? _discovery;
    private readonly string _cacheKey;

    public FreeHandChatClient(IChatClient innerClient, FreeHandOptions options, ToolDiscovery? discovery = null)
        : base(innerClient)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.SessionScope);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(options.MaxRequests);
        ArgumentOutOfRangeException.ThrowIfLessThan(options.OutputCharacters, 256);
        if (options.TimeLimit <= TimeSpan.Zero || options.CostLimitUsd <= 0 || options.ContextWindow <= 0)
            throw new ArgumentOutOfRangeException(nameof(options));
        if (options.CostLimitUsd.HasValue && options.ReadCostUsd is null)
            throw new ArgumentException("Cost limits require authoritative pricing.", nameof(options));
        _cacheKey = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(options.SessionScope)));
        _options = options;
        _discovery = discovery;
        _meter = new(options);
        _context = new(options, _meter, _cacheKey);
        Tools = _context.Tools().Concat(discovery?.Tools ?? []).ToArray();
    }

    public RunUsage Usage => _meter.Usage;
    public IReadOnlyList<AITool> Tools { get; }

    public override Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages,
        ChatOptions? options = null, CancellationToken cancellationToken = default) =>
        RunAsync(messages, options, false, cancellationToken).ToChatResponseAsync(cancellationToken);

    public override IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
        ChatOptions? options = null, CancellationToken cancellationToken = default) =>
        RunAsync(messages, options, true, cancellationToken);

    private async IAsyncEnumerable<ChatResponseUpdate> RunAsync(IEnumerable<ChatMessage> input,
        ChatOptions? options, bool stream, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        using var timeout = Deadline();
        using var linked = timeout is not null && cancellationToken.CanBeCanceled
            ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token) : null;
        var token = linked?.Token ?? timeout?.Token ?? cancellationToken;
        var completed = false;
        try
        {
            await using var updates = ExecuteAsync(input.ToList(), options, stream, token).GetAsyncEnumerator(token);
            while (true)
            {
                try
                {
                    if (!await updates.MoveNextAsync()) break;
                }
                catch (OperationCanceledException) when (timeout?.IsCancellationRequested == true && !cancellationToken.IsCancellationRequested)
                {
                    throw new FreeHandLimitException(RunLimit.Time);
                }
                yield return updates.Current;
            }
            completed = true;
        }
        finally
        {
            var status = completed ? RunEventKind.Completed :
                cancellationToken.IsCancellationRequested ? RunEventKind.Cancelled : RunEventKind.Failed;
            await _meter.NotifyAsync(status, CancellationToken.None, timeout?.IsCancellationRequested == true ? "time" : null);
        }
    }

    private CancellationTokenSource? Deadline()
    {
        if (_options.TimeLimit is not { } limit) return null;
        var remaining = limit - Usage.Elapsed;
        if (remaining <= TimeSpan.Zero) throw new FreeHandLimitException(RunLimit.Time);
        return new(remaining, _options.Clock);
    }

    private async IAsyncEnumerable<ChatResponseUpdate> ExecuteAsync(List<ChatMessage> original,
        ChatOptions? options, bool stream, [EnumeratorCancellation] CancellationToken token)
    {
        int empty = 0;
        bool continued = false, compressed = false;
        var usage = new UsageDetails();
        bool reported = false;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            var request = PrepareOptions(options);
            var remote = !string.IsNullOrEmpty(request.ConversationId);
            var canRead = _context.Reader is { } reader && request.Tools?.Contains(reader) == true;
            var messages = remote ? new List<ChatMessage>(original) :
                await _context.PrepareAsync(original, canRead, token);
            _options.Provider?.Prepare(request, messages, _cacheKey);
            _meter.Begin();
            await _meter.NotifyAsync(RunEventKind.Calling, token);
            if (!remote) messages.Add(new(ChatRole.User, _meter.Status()));
            var partial = new StringBuilder();
            bool visible = false, tool = false, delivered = false;
            ChatFinishReason? finish = null;
            UsageDetails? callUsage = null;
            RequestFailure failure = RequestFailure.Other;
            var preamble = new List<ChatResponseUpdate>();
            await using (var iterator = SendAsync(messages, request, stream, token).GetAsyncEnumerator(token))
            {
                while (true)
                {
                    ChatResponseUpdate update;
                    try
                    {
                        if (!await iterator.MoveNextAsync()) break;
                        update = iterator.Current;
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException && !token.IsCancellationRequested)
                    {
                        failure = _options.Provider?.Classify(ex) ?? RequestFailure.Other;
                        if (remote || delivered || failure == RequestFailure.Other) throw;
                        if (failure == RequestFailure.InvalidContext && _context.Pending)
                        {
                            _context.Rollback();
                        }
                        else if (failure == RequestFailure.ContextOverflow && !compressed && _options.RecoverOverflow && _options.Archive != null)
                        {
                            var summaryUsage = await CompactAsync(original, messages, request, token);
                            if (summaryUsage != null)
                            {
                                usage.Add(summaryUsage);
                                reported = true;
                            }
                            compressed = true;
                        }
                        else if (!_context.RemoveRejectedContent(failure, messages)) throw;
                        break;
                    }

                    finish = update.FinishReason ?? finish;
                    foreach (var item in update.Contents)
                    {
                        if (item is UsageContent counts)
                        {
                            (callUsage ??= new()).Add(counts.Details);
                            continue;
                        }
                        if (item is TextContent text)
                        {
                            partial.Append(text.Text);
                            visible |= !string.IsNullOrWhiteSpace(text.Text);
                        }
                        else if (item is not TextReasoningContent)
                        {
                            visible = true;
                            tool |= item is FunctionCallContent;
                        }
                    }
                    var output = update.Clone();
                    output.FinishReason = null;
                    output.Contents = update.Contents.Where(c => c is not UsageContent).ToList();
                    if (!visible)
                    {
                        preamble.Add(output);
                        continue;
                    }
                    if (!delivered)
                    {
                        foreach (var first in preamble) yield return first;
                        preamble.Clear();
                        delivered = true;
                    }
                    yield return output;
                }
            }

            if (callUsage is not null)
            {
                reported = true;
                usage.Add(callUsage);
            }
            if (failure != RequestFailure.Other)
            {
                if (callUsage is not null) _meter.Record(callUsage);
                await _meter.NotifyAsync(RunEventKind.Retrying, token, failure.ToString());
                continue;
            }

            _meter.Record(callUsage);
            await _meter.NotifyAsync(RunEventKind.Usage, token);
            _context.Commit();
            if (!visible && (finish is null || finish == ChatFinishReason.Stop))
            {
                if (++empty > 3) throw new EmptyResponseException();
                await _meter.NotifyAsync(RunEventKind.Retrying, token, "empty");
                continue;
            }
            if (!remote && !continued && !tool && request.ResponseFormat is null or ChatResponseFormatText &&
                finish == ChatFinishReason.Length && visible && partial.Length > 0)
            {
                continued = true;
                original.Add(new(ChatRole.Assistant, partial.ToString()));
                original.Add(new(ChatRole.User, FreeHandInstructions.Continue));
                await _meter.NotifyAsync(RunEventKind.Retrying, token, "length");
                continue;
            }
            if (!delivered) foreach (var item in preamble) yield return item;
            yield return new ChatResponseUpdate
            {
                FinishReason = finish,
                Contents = reported ? [new UsageContent(usage)] : []
            };
            yield break;
        }
    }

    private ChatOptions PrepareOptions(ChatOptions? source)
    {
        var request = source?.Clone() ?? new();
        if (request.Tools is not null && _discovery is not null)
            request.Tools = request.Tools.Where(_discovery.Visible).ToList();
        return request;
    }

    private async IAsyncEnumerable<ChatResponseUpdate> SendAsync(List<ChatMessage> messages, ChatOptions request,
        bool stream, [EnumeratorCancellation] CancellationToken token)
    {
        if (stream)
        {
            await foreach (var update in InnerClient.GetStreamingResponseAsync(messages, request, token))
                yield return update;
        }
        else
        {
            var response = await InnerClient.GetResponseAsync(messages, request, token);
            foreach (var update in response.ToChatResponseUpdates()) yield return update;
        }
    }

    private async Task<UsageDetails?> CompactAsync(List<ChatMessage> original, List<ChatMessage> prepared,
        ChatOptions request, CancellationToken token)
    {
        // Only the context view changes. Never send the run meter or the unbounded archive to the reducer.
        prepared.RemoveAt(prepared.Count - 1);
        // MAF providers append user-role context (e.g. the todo list) after the actual request.
        var trailing = prepared.AsEnumerable().Reverse().Where(m => m.Role != ChatRole.System)
            .TakeWhile(m => m.Role == ChatRole.User).Count();
        var preserve = Math.Max(1, trailing);
        if (_options.ContextWindow is not { } window || window < 512 ||
            prepared.Count(m => m.Role != ChatRole.System) <= preserve)
            throw new FreeHandLimitException(RunLimit.Context);

        var reference = await _options.Archive!.SaveContextAsync(original, token);
        ArgumentException.ThrowIfNullOrWhiteSpace(reference);
        await _meter.NotifyAsync(RunEventKind.Archived, token, "context");
        ChatResponse? summary = null;
        System.Runtime.ExceptionServices.ExceptionDispatchInfo? failure = null;
        var summaryClient = InnerClient.AsBuilder().Use(
            getResponseFunc: async (messages, _, next, ct) =>
            {
                try
                {
                    _meter.Begin();
                    await _meter.NotifyAsync(RunEventKind.Calling, ct, "summary");
                    var settings = request.Clone();
                    settings.Tools = null;
                    settings.ToolMode = null;
                    settings.Instructions = null;
                    settings.ResponseFormat = null;
                    settings.ConversationId = null;
                    settings.MaxOutputTokens = Math.Min(2048, window / 4);
                    summary = await next.GetResponseAsync(messages, settings, ct);
                    _meter.Record(summary.Usage);
                    await _meter.NotifyAsync(RunEventKind.Usage, ct, "summary");
                    if (string.IsNullOrWhiteSpace(summary.Text) || summary.FinishReason == ChatFinishReason.Length)
                        throw new InvalidOperationException("The summary was empty or incomplete.");
                    return summary;
                }
                catch (Exception ex)
                {
                    // MAF restores excluded groups when summarization fails. Propagate the original failure.
                    failure = System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex);
                    throw;
                }
            }, getStreamingResponseFunc: null).Build();
#pragma warning disable MAAI001
        // MAF keeps each tool call and its results atomic. Only the summary input is bounded proactively.
        var bounded = summaryClient.AsBuilder().UseChatReducer(new ContextWindowCompactionStrategy(
            window, Math.Min(window / 4, 2048), toolEvictionThreshold: 1, truncationThreshold: 1)
            .AsChatReducer()).Build();
        var reducer = new SummarizationCompactionStrategy(bounded, CompactionTriggers.Always,
            minimumPreservedGroups: preserve, summarizationPrompt: FreeHandInstructions.Summary,
            target: CompactionTriggers.Never).AsChatReducer();
        var reduced = (await reducer.ReduceAsync(prepared, token)).ToArray();
#pragma warning restore MAAI001
        failure?.Throw();
        if (summary is null) throw new FreeHandLimitException(RunLimit.Context);
        _context.Compact(original, reduced);
        return summary.Usage;
    }
}
