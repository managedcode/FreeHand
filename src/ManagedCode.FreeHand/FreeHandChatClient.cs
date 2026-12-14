using System.Diagnostics;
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
        _context = new(options, _meter);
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
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        var token = linked.Token;
        var completed = false;
        try
        {
            await foreach (var update in ExecuteAsync(input.ToList(), options, stream, token))
                yield return update;
            completed = true;
        }
        finally
        {
            var status = completed ? RunEventKind.Completed :
                cancellationToken.IsCancellationRequested ? RunEventKind.Cancelled : RunEventKind.Failed;
            await _meter.NotifyAsync(status, CancellationToken.None, timeout.IsCancellationRequested ? "time" : null);
        }
    }

    private CancellationTokenSource Deadline()
    {
        if (_options.TimeLimit is not { } limit) return new();
        var remaining = limit - Usage.Elapsed;
        if (remaining <= TimeSpan.Zero) throw new FreeHandLimitException("time");
        return new(remaining, _options.Clock);
    }

    private async IAsyncEnumerable<ChatResponseUpdate> ExecuteAsync(List<ChatMessage> original,
        ChatOptions? options, bool stream, [EnumeratorCancellation] CancellationToken token)
    {
        int empty = 0;
        bool continued = false, compressed = false;
        var usage = new UsageDetails();
        bool reported = false;
        await _context.SteerAsync(token);
        while (true)
        {
            token.ThrowIfCancellationRequested();
            var messages = await _context.PrepareAsync(original, token);
            var request = PrepareOptions(options);
            using var activity = RunMeter.Source.StartActivity("freehand.request", ActivityKind.Internal);
            _meter.Begin();
            activity?.SetTag("freehand.step", Usage.Requests);
            await _meter.NotifyAsync(RunEventKind.Calling, token);
            messages.Add(new(ChatRole.User, _meter.Status()));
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
                        activity?.SetStatus(ActivityStatusCode.Error, ex.GetType().Name);
                        failure = _options.Provider?.Classify(ex) ?? RequestFailure.Other;
                        if (delivered || failure == RequestFailure.Other) throw;
                        if (_context.Pending)
                        {
                            _context.Rollback();
                            failure = RequestFailure.InvalidContext;
                        }
                        else if (failure == RequestFailure.ContextOverflow && !compressed && _options.Archive != null)
                        {
                            var summaryUsage = await CompactAsync(original, request, token);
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
            if (!continued && !tool && finish == ChatFinishReason.Length && partial.Length > 0)
            {
                continued = true;
                original.Add(new(ChatRole.Assistant, partial.ToString()));
                original.Add(new(ChatRole.User, "Continue exactly where the response ended. Do not repeat previous text."));
                await _meter.NotifyAsync(RunEventKind.Retrying, token, "length");
                await _context.SteerAsync(token);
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
        _options.Provider?.Prepare(request, _cacheKey);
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

    private async Task<UsageDetails?> CompactAsync(List<ChatMessage> original, ChatOptions request, CancellationToken token)
    {
        // Keep the latest request and its tool exchanges together. A single oversized request cannot be
        // shortened safely without losing user instructions.
        int preserve = original.FindLastIndex(m => m.Role == ChatRole.User);
        int start = 0;
        if (preserve <= 0 || original.Take(preserve).All(m => m.Role == ChatRole.System))
        {
            start = preserve + 1;
            preserve = original.FindLastIndex(m => m.Role == ChatRole.Assistant);
            if (preserve <= start || !original.Skip(start).Take(preserve - start).Any(m => m.Role == ChatRole.Assistant))
                throw new FreeHandLimitException("context");
        }

        string reference = await _options.Archive!.SaveContextAsync(original, token);
        ArgumentException.ThrowIfNullOrWhiteSpace(reference);
        await _meter.NotifyAsync(RunEventKind.Archived, token, "context");
        var transcript = new StringBuilder();
        foreach (var message in original.Take(preserve).Skip(start).Where(m => m.Role != ChatRole.System))
        {
            transcript.Append(message.Role).Append(' ');
            foreach (var content in message.Contents)
            {
                if (content is TextContent text) transcript.Append(text.Text);
                if (content is FunctionCallContent call) transcript.Append(call.Name).Append(' ').Append(call.CallId);
                if (content is FunctionResultContent result) transcript.Append(result.CallId).Append(' ').Append(result.Result);
            }
            transcript.AppendLine();
        }
        if (_options.ContextWindow is not { } window || window < 512)
            throw new FreeHandLimitException("context");
        var limit = Math.Min(2048, window / 4);
        var length = (window - limit - 128) / 2;
        var source = transcript.Length <= 2 * length ? transcript.ToString() :
            transcript.ToString(0, length) + "\n[…]\n" + transcript.ToString(transcript.Length - length, length);
        var summaryOptions = request.Clone();
        summaryOptions.Instructions = RunContext.SummaryInstructions;
        summaryOptions.Tools = null;
        summaryOptions.ToolMode = null;
        summaryOptions.ResponseFormat = null;
        summaryOptions.ConversationId = null;
        summaryOptions.MaxOutputTokens = limit;
        _meter.Begin();
        await _meter.NotifyAsync(RunEventKind.Calling, token, "summary");
        var summary = await InnerClient.GetResponseAsync([new ChatMessage(ChatRole.User, source)], summaryOptions, token);
        _meter.Record(summary.Usage);
        await _meter.NotifyAsync(RunEventKind.Usage, token, "summary");
        if (string.IsNullOrWhiteSpace(summary.Text) || summary.FinishReason == ChatFinishReason.Length)
            throw new InvalidOperationException("The summary was empty or incomplete.");
        _context.Compact(original, summary.Text, start, preserve);
        return summary.Usage;
    }
}
