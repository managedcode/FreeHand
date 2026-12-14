using System.Diagnostics.Metrics;
using System.Globalization;
using Microsoft.Extensions.AI;

namespace ManagedCode.FreeHand;

internal sealed class RunMeter(FreeHandOptions options)
{
    private static readonly Meter Metrics = new(FreeHandChatClient.SourceName);
    private static readonly Counter<long> Retries = Metrics.CreateCounter<long>("freehand.retries", "{retry}");
    private readonly long _start = options.Clock.GetTimestamp();
    private readonly UsageDetails _usage = new();
    private long _last, _total;
    private int _requests;

    internal RunUsage Usage => new(_requests, _usage.InputTokenCount ?? 0, _usage.CachedInputTokenCount ?? 0,
        _usage.OutputTokenCount ?? 0, _total, _last,
        options.ReadCostUsd?.Invoke(), options.Clock.GetElapsedTime(_start));

    internal void Begin()
    {
        if (_requests >= options.MaxRequests) throw new FreeHandLimitException(RunLimit.Requests);
        if (options.TimeLimit is { } time && Usage.Elapsed >= time) throw new FreeHandLimitException(RunLimit.Time);
        if (options.CostLimitUsd is { } cost && Usage.CostUsd >= cost) throw new FreeHandLimitException(RunLimit.Cost);
        _requests++;
    }

    internal void Record(UsageDetails? usage)
    {
        if (usage is null) return;
        _usage.Add(usage);
        _last = (usage.InputTokenCount ?? 0) + (usage.OutputTokenCount ?? 0);
        _total += usage.TotalTokenCount ?? _last;
    }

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
            $"Tokens {_total} ({current.CachedInput} cached).{price} Seconds {time}/{timeLimit}.]";
    }
}
