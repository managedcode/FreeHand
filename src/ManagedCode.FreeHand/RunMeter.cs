using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Globalization;
using Microsoft.Extensions.AI;

namespace ManagedCode.FreeHand;

internal sealed class RunMeter(FreeHandOptions options)
{
    internal static readonly ActivitySource Source = new(FreeHandChatClient.SourceName);
    private static readonly Meter Metrics = new(FreeHandChatClient.SourceName);
    private static readonly Counter<long> Tokens = Metrics.CreateCounter<long>("freehand.tokens", "{token}");
    private static readonly Counter<long> Calls = Metrics.CreateCounter<long>("freehand.requests", "{request}");
    private static readonly Counter<long> Retries = Metrics.CreateCounter<long>("freehand.retries", "{retry}");
    private static readonly Histogram<double> Elapsed = Metrics.CreateHistogram<double>("freehand.request.duration", "s");
    private readonly long _start = options.Clock.GetTimestamp();
    private long _input, _output, _cached, _total, _last;
    private int _requests;
    private long _requestStart;

    internal RunUsage Usage => new(_requests, _input, _cached, _output, _total, _last,
        options.ReadCostUsd?.Invoke(), options.Clock.GetElapsedTime(_start));

    internal void Begin()
    {
        if (_requests >= options.MaxRequests) throw new FreeHandLimitException("requests");
        if (options.TimeLimit is { } time && Usage.Elapsed >= time) throw new FreeHandLimitException("time");
        if (options.CostLimitUsd is { } cost && Usage.CostUsd >= cost) throw new FreeHandLimitException("cost");
        _requestStart = options.Clock.GetTimestamp();
        _requests++;
        Calls.Add(1);
    }

    internal void Record(UsageDetails? usage)
    {
        Elapsed.Record(options.Clock.GetElapsedTime(_requestStart).TotalSeconds);
        if (usage is null) return;
        long input = usage.InputTokenCount ?? 0;
        long output = usage.OutputTokenCount ?? 0;
        long cached = usage.CachedInputTokenCount ?? 0;
        _input += input;
        _output += output;
        _cached += cached;
        _total += usage.TotalTokenCount ?? input + output;
        _last = input + output;
        RecordTokens("input", Math.Max(0, input - cached));
        RecordTokens("cached_input", cached);
        RecordTokens("output", output);
        Activity.Current?.SetTag("gen_ai.usage.input_tokens", input)
            .SetTag("gen_ai.usage.output_tokens", output)
            .SetTag("gen_ai.usage.cache_read.input_tokens", cached);
    }

    private static void RecordTokens(string kind, long value) =>
        Tokens.Add(value, new KeyValuePair<string, object?>("gen_ai.token.type", kind));

    internal ValueTask NotifyAsync(RunEventKind kind, CancellationToken token, string? code = null)
    {
        if (kind == RunEventKind.Retrying)
            Retries.Add(1, new KeyValuePair<string, object?>("reason", code));
        return options.ObserveAsync?.Invoke(new(kind, Usage, code), token) ?? ValueTask.CompletedTask;
    }

    internal string Status()
    {
        var current = Usage;
        static string Number(decimal? value) => value?.ToString("0.######", CultureInfo.InvariantCulture) ?? "?";
        string time = Number((decimal)current.Elapsed.TotalSeconds);
        string timeLimit = options.TimeLimit is { } limit ? Number((decimal)limit.TotalSeconds) : "-";
        string price = options.ReadCostUsd is null ? "" :
            $" USD {Number(current.CostUsd)}/{(options.CostLimitUsd is null ? "-" : Number(options.CostLimitUsd))}.";
        return $"[Step {_requests}/{options.MaxRequests}. Last context {_last}/{Number(options.ContextWindow)}. " +
            $"Tokens {_total} ({_cached} cached).{price} Seconds {time}/{timeLimit}.]";
    }
}
