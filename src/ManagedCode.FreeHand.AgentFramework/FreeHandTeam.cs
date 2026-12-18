using Microsoft.Agents.AI;
using Microsoft.Agents.AI.Workflows;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace ManagedCode.FreeHand.AgentFramework;

#pragma warning disable MAAI001 // Native HarnessAgentOptions
/// <summary>One authorized, independently configured member. The host owns the model and its lifetime.</summary>
public sealed record FreeHandParticipant(IChatClient Model, HarnessAgentOptions Agent, FreeHandOptions Run,
    bool EnableFreeHandTools = true);

/// <summary>One workflow run. MAF owns routing, sessions, events, approvals and termination.</summary>
public sealed class FreeHandTeam
{
    private readonly AIAgent[] _agents;
    private readonly Dictionary<string, AIAgent> _byId = new(StringComparer.Ordinal);

    public FreeHandTeam(int maxRequests, IEnumerable<FreeHandParticipant> participants, ILoggerFactory? loggerFactory = null)
    {
        ArgumentNullException.ThrowIfNull(participants);
        Budget = new(maxRequests);
        var agents = new List<AIAgent>();
        foreach (var member in participants)
        {
            ArgumentNullException.ThrowIfNull(member);
            ArgumentNullException.ThrowIfNull(member.Agent);
            ArgumentNullException.ThrowIfNull(member.Run);
            var id = member.Agent.Id;
            ArgumentException.ThrowIfNullOrWhiteSpace(id);
            ArgumentException.ThrowIfNullOrWhiteSpace(member.Run.SessionScope);
            if (_byId.ContainsKey(id)) throw new ArgumentException("Duplicate participant id.", nameof(participants));
            if (member.Run.SharedRequests is not null)
                throw new ArgumentException("The team supplies the shared request allowance.", nameof(participants));
            // Partition prompt cache, recovery and editable history even when the host reuses one run template.
            var scoped = member.Run with
            {
                SessionScope = FormattableString.Invariant($"{id.Length}:{id}:{member.Run.SessionScope}"),
                SharedRequests = Budget
            };
            var agent = member.Model.AsFreeHandAgent(member.Agent, scoped, loggerFactory, member.EnableFreeHandTools);
            _byId.Add(id, agent);
            agents.Add(agent);
        }
        if (agents.Count < 2) throw new ArgumentException("A team needs at least two participants.", nameof(participants));
        _agents = [.. agents];
    }

    public FreeHandRequestBudget Budget { get; }
    public AIAgent this[string id] => _byId[id];

    public SequentialWorkflowBuilder Sequential() =>
        AgentWorkflowBuilder.CreateSequentialBuilderWith(_agents).WithChainOnlyAgentResponses(true);

    public ConcurrentWorkflowBuilder Concurrent() => AgentWorkflowBuilder.CreateConcurrentBuilderWith(_agents);

    /// <summary>Only the explicit outgoing routes are registered. Add further edges on the native builder.</summary>
    public HandoffWorkflowBuilder Handoff(string source, params string[] targets)
    {
        ArgumentNullException.ThrowIfNull(targets);
        if (targets.Length == 0 || targets.Contains(source, StringComparer.Ordinal) ||
            targets.Distinct(StringComparer.Ordinal).Count() != targets.Length)
            throw new ArgumentException("Specify distinct recipients other than the source.", nameof(targets));
        var entry = this[source];
        var recipients = targets.Select(id => this[id]).ToArray();
        return AgentWorkflowBuilder.CreateHandoffBuilderWith(entry)
            .WithToolCallFilteringBehavior(HandoffToolCallFilteringBehavior.All)
            .WithHandoffs(entry, recipients);
    }

    public GroupChatWorkflowBuilder GroupChat(int maxTurns)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxTurns);
        return AgentWorkflowBuilder.CreateGroupChatBuilderWith(agents =>
            new RoundRobinGroupChatManager(agents) { MaximumIterationCount = maxTurns }).AddParticipants(_agents);
    }

    /// <summary>For agent hosting, use Build().AsAIAgent(includeWorkflowOutputsInResponse: true)
    /// to include the manager's synthesized workflow output.</summary>
    public MagenticWorkflowBuilder Magentic(string managerId, int maxRounds)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxRounds);
        var manager = this[managerId];
        return AgentWorkflowBuilder.CreateMagenticBuilderWith(manager)
            .AddParticipants(_agents.Where(agent => !ReferenceEquals(agent, manager)))
            .WithMaxRounds(maxRounds);
    }
}
#pragma warning restore MAAI001
