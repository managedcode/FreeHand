using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace ManagedCode.FreeHand;

public enum RequestFailure { Other, InvalidContext, ContextOverflow, RejectedImage, RejectedReasoning }
public enum RunEventKind { Calling, Usage, Retrying, Archived, Completed, Failed, Cancelled }

public sealed record RunUsage(int Requests, long Input, long CachedInput, long Output, long Total,
    long LastContext, decimal? CostUsd, TimeSpan Elapsed);

public sealed record RunEvent(RunEventKind Kind, RunUsage Usage, string? Code = null);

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
    /// <summary>Cumulative billed cost. An unknown or negative amount cannot authorize a priced run.</summary>
    public Func<decimal>? ReadCostUsd { get; init; }
    /// <summary>Signal from the billing host to interrupt a pending provider call as soon as the budget is spent.</summary>
    public CancellationToken CostLimitReached { get; init; }
    public TimeProvider Clock { get; init; } = TimeProvider.System;
    public IRequestPolicy? Provider { get; init; }
#pragma warning disable MAAI001 // AgentFileStore is an experimental Agent Framework abstraction.
    /// <summary>The caller's authorized store for complete tool outputs and for the conversation that recovery replaces
    /// with a summary. The model reads these files with the Agent Framework file access tools over the same store.</summary>
    public AgentFileStore? Files { get; init; }
#pragma warning restore MAAI001
    public int OutputCharacters { get; init; } = 40_000;
    /// <summary>Summarize once and retry after the provider rejects the context as too long. Recovery runs inside an
    /// Agent Framework session, whose compaction state keeps the summary for later requests.</summary>
    public bool RecoverOverflow { get; init; } = true;
    public Func<RunEvent, CancellationToken, ValueTask>? ObserveAsync { get; init; }
    /// <summary>Optional, already scoped peer context. Read access alone never exposes the publication tool.</summary>
    public ISharedContextReader? SharedContext { get; init; }
    public bool AllowSharing { get; init; }
    /// <summary>Opt in to a warning as a fraction of any configured request, time or monetary limit.</summary>
    public decimal? WrapUpFraction { get; init; }
    public bool AllowContextEditing { get; init; }
    /// <summary>Optional additional allowance shared by multiple clients, including summaries and retries.</summary>
    public FreeHandRequestBudget? SharedRequests { get; init; }
    public int MaxRequests { get; init; } = 64;
}

public enum RunLimit { Requests, Time, Cost, Context }

public sealed class FreeHandLimitException(RunLimit limit) : InvalidOperationException($"Run limit reached ({limit}).")
{
    public RunLimit Limit { get; } = limit;
}

public sealed class EmptyResponseException() : InvalidOperationException("The model returned no usable output after three retries.");
