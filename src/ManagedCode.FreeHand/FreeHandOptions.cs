using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace ManagedCode.FreeHand;

public enum RequestFailure { Other, InvalidContext, ContextOverflow, RejectedImage, RejectedReasoning }
public enum RunEventKind { Calling, Usage, Retrying, Archived, Completed, Failed, Cancelled }

public sealed record RunUsage(int Requests, long Input, long CachedInput, long Output, long Total,
    long LastContext, decimal? CostUsd, TimeSpan Elapsed);

public sealed record RunEvent(RunEventKind Kind, RunUsage Usage, string? Code = null);

/// <summary>Implement using the caller's authorized storage. References must be opaque and scoped to this run.</summary>
public interface IRunArchive
{
    ValueTask<string> SaveContextAsync(IReadOnlyList<ChatMessage> messages, CancellationToken cancellationToken);
    ValueTask<string> SaveOutputAsync(string callId, string text, CancellationToken cancellationToken);
    ValueTask<string> ReadAsync(string reference, int offset, int count, CancellationToken cancellationToken);
}

public interface IRequestPolicy
{
    void Prepare(ChatOptions options, IList<ChatMessage> messages, string cacheKey);
    RequestFailure Classify(Exception error);
}

/// <summary>One instance of the client per active run. Reuse the same opaque scope across turns for cache affinity.</summary>
public sealed record FreeHandOptions
{
    public required string SessionScope { get; init; }
    public int? ContextWindow { get; init; }
    public TimeSpan? TimeLimit { get; init; }
    public decimal? CostLimitUsd { get; init; }
    public Func<decimal>? ReadCostUsd { get; init; }
    public TimeProvider Clock { get; init; } = TimeProvider.System;
    public IRequestPolicy? Provider { get; init; }
    public IRunArchive? Archive { get; init; }
    public int OutputCharacters { get; init; } = 40_000;
    public bool RecoverOverflow { get; init; } = true;
    /// <summary>For standalone MEAI callers that reconstruct clients. MAF supplies its own AgentSession.StateBag.</summary>
    public AgentSessionStateBag? SessionState { get; init; }
    public Func<RunEvent, CancellationToken, ValueTask>? ObserveAsync { get; init; }
    public bool AllowContextEditing { get; init; }
    public int MaxRequests { get; init; } = 64;
}

public enum RunLimit { Requests, Time, Cost, Context }

public sealed class FreeHandLimitException(RunLimit limit) : InvalidOperationException($"Run limit reached ({limit}).")
{
    public RunLimit Limit { get; } = limit;
}

public sealed class EmptyResponseException() : InvalidOperationException("The model returned no usable output after three retries.");
