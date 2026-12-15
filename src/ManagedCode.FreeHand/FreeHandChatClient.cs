using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace ManagedCode.FreeHand;

#pragma warning disable MAAI001 // FileAccessProvider is an experimental Agent Framework API.
/// <summary>Install below function invocation and above the billed provider. Scope to one active run.</summary>
public sealed class FreeHandChatClient : DelegatingChatClient
{
    public const string SourceName = "ManagedCode.FreeHand";
    private readonly FreeHandOptions _options;
    private readonly RunContext _context;
    private readonly RunMeter _meter;
    private readonly OverflowRecovery _recovery;
    private readonly string _cacheKey;

    public FreeHandChatClient(IChatClient innerClient, FreeHandOptions options)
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
        _meter = new(options);
        _context = new(options, _meter, _cacheKey);
        _recovery = new(options, _meter, innerClient, _cacheKey);
        Tools = _context.Tools().ToArray();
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
        var budget = _options.CostLimitReached;
        using var linked = budget.CanBeCanceled || timeout is not null
            ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, budget, timeout?.Token ?? default) : null;
        var token = linked?.Token ?? cancellationToken;
        string? failureCode = null;
        var completed = false;
        try
        {
            await using var updates = ExecuteAsync(input.ToList(), options, stream, token).GetAsyncEnumerator(token);
            while (true)
            {
                try
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    _meter.CheckCost();
                    if (!await updates.MoveNextAsync()) break;
                }
                catch (FreeHandLimitException ex) when (ex.Limit == RunLimit.Cost)
                {
                    failureCode = "cost";
                    throw;
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested &&
                    (budget.IsCancellationRequested || timeout?.IsCancellationRequested == true))
                {
                    failureCode = budget.IsCancellationRequested ? "cost" : "time";
                    throw new FreeHandLimitException(budget.IsCancellationRequested ? RunLimit.Cost : RunLimit.Time);
                }
                yield return updates.Current;
            }
            completed = true;
        }
        finally
        {
            var status = completed ? RunEventKind.Completed :
                cancellationToken.IsCancellationRequested ? RunEventKind.Cancelled : RunEventKind.Failed;
            await _meter.NotifyAsync(status, CancellationToken.None, failureCode);
        }
    }

    private CancellationTokenSource? Deadline()
    {
        if (_options.TimeLimit is not { } limit) return null;
        var remaining = limit - Usage.Elapsed;
        if (remaining <= TimeSpan.Zero) throw new FreeHandLimitException(RunLimit.Time);
        return new(remaining, _options.Clock);
    }

    private async IAsyncEnumerable<ChatResponseUpdate> ExecuteAsync(List<ChatMessage> input,
        ChatOptions? options, bool stream, [EnumeratorCancellation] CancellationToken token)
    {
        int empty = 0;
        bool compressed = false;
        // A continued reply belongs to this request only. Keep it out of the history the session compacts.
        var continuation = new List<ChatMessage>(2);
        var usage = new UsageDetails();
        bool reported = false;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            var request = options?.Clone() ?? new();
            var remote = !string.IsNullOrEmpty(request.ConversationId);
            var canSave = _options.Files is not null &&
                request.Tools?.Any(t => t.Name == FileAccessProvider.ReadLinesToolName) == true;
            List<ChatMessage> messages;
            if (remote) messages = new(input);
            else
            {
                var history = await _recovery.ApplyAsync(input, token);
                messages = await _context.PrepareAsync(continuation.Count == 0 ? history : [.. history, .. continuation],
                    canSave, token);
            }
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
                        else if (failure == RequestFailure.ContextOverflow && !compressed && _options.RecoverOverflow)
                        {
                            var summaryUsage = await _recovery.RecoverAsync(input, request, canSave, token);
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

                    // A tool call or partial reply must not cross a budget boundary while streaming.
                    _meter.CheckCost();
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
                _meter.CheckCost();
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
            if (!remote && continuation.Count == 0 && !tool && request.ResponseFormat is null or ChatResponseFormatText &&
                finish == ChatFinishReason.Length && visible && partial.Length > 0)
            {
                continuation.Add(new(ChatRole.Assistant, partial.ToString()));
                continuation.Add(new(ChatRole.User, FreeHandInstructions.Continue));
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
}
#pragma warning restore MAAI001
