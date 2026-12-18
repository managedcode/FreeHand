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
    private bool _costExhausted;

    internal RunUsage Usage => new(_requests, _usage.InputTokenCount ?? 0, _usage.CachedInputTokenCount ?? 0,
        _usage.OutputTokenCount ?? 0, _total, _last,
        options.ReadCostUsd?.Invoke(), options.Clock.GetElapsedTime(_start));

    internal void CheckCost()
    {
        if (!_costExhausted && !options.CostLimitReached.IsCancellationRequested)
        {
            if (options.CostLimitUsd is not { } limit) return;
            if (options.ReadCostUsd?.Invoke() is { } spent && spent >= 0 && spent < limit) return;
        }
        _costExhausted = true;
        throw new FreeHandLimitException(RunLimit.Cost);
    }

    internal CancellationTokenSource? Deadline()
    {
        if (options.TimeLimit is not { } limit) return null;
        var remaining = limit - options.Clock.GetElapsedTime(_start);
        if (remaining <= TimeSpan.Zero) throw new FreeHandLimitException(RunLimit.Time);
        return new(remaining, options.Clock);
    }

    internal CancellationTokenSource? Link(CancellationToken caller, CancellationTokenSource? timeout) =>
        options.CostLimitReached.CanBeCanceled || timeout is not null
            ? CancellationTokenSource.CreateLinkedTokenSource(caller, options.CostLimitReached, timeout?.Token ?? default)
            : null;

    internal void Begin()
    {
        CheckCost();
        if (_requests >= options.MaxRequests) throw new FreeHandLimitException(RunLimit.Requests);
        if (options.TimeLimit is { } time && Usage.Elapsed >= time) throw new FreeHandLimitException(RunLimit.Time);
        options.SharedRequests?.Acquire();
        _requests++;
    }

    internal void Record(UsageDetails? usage)
    {
        if (usage is null) return;
        _usage.Add(usage);
        _last = (usage.InputTokenCount ?? 0) + (usage.OutputTokenCount ?? 0);
        _total += usage.TotalTokenCount ?? _last;
    }

    internal async ValueTask NotifyAsync(RunEventKind kind, CancellationToken token, string? code = null)
    {
        if (kind == RunEventKind.Retrying)
            Retries.Add(1, new KeyValuePair<string, object?>("reason", code));
        if (options.ObserveAsync is { } observe) await observe(new(kind, Usage, code), token);
        if (kind is RunEventKind.Calling or RunEventKind.Usage) CheckCost();
    }

    internal string Status()
    {
        var current = Usage;
        static string Number(decimal? value) => value?.ToString("0.######", CultureInfo.InvariantCulture) ?? "?";
        string time = Number((decimal)current.Elapsed.TotalSeconds);
        string timeLimit = options.TimeLimit is { } limit ? Number((decimal)limit.TotalSeconds) : "-";
        string price = options.ReadCostUsd is null ? "" :
            $" USD {Number(current.CostUsd)}/{(options.CostLimitUsd is null ? "-" : Number(options.CostLimitUsd))}.";
        var wrapUp = options.WrapUpFraction is { } fraction &&
            (_requests >= fraction * options.MaxRequests ||
             options.SharedRequests is { } shared && shared.Used >= fraction * shared.Maximum ||
             options.CostLimitUsd is { } cap && current.CostUsd >= fraction * cap ||
             options.TimeLimit is { } duration && current.Elapsed.Ticks >= fraction * duration.Ticks);
        return $"[Step {_requests}/{options.MaxRequests}. Last context {_last}/{Number(options.ContextWindow)}. " +
            $"Tokens {_total} ({current.CachedInput} cached).{price} Seconds {time}/{timeLimit}.{(wrapUp ? FreeHandInstructions.WrapUp : string.Empty)}]";
    }
}
