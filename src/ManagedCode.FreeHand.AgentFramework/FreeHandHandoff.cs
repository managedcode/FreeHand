using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace ManagedCode.FreeHand.AgentFramework;

/// <summary>The host admits the next run and carries forward cost, deadline and effect receipts.
/// No task starts until the caller explicitly runs the agent.</summary>
public static class FreeHandHandoff
{
    public static async Task<(AgentSession Session, ChatMessage Evidence)> StartFromHandoffAsync(
        this AIAgent successor, ISharedContextReader reader, string key, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(successor);
        ArgumentNullException.ThrowIfNull(reader);
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        var note = await reader.UnfoldAsync(key, cancellationToken).ConfigureAwait(false);
        if (note.Entry.Kind != FindingKind.Handoff || note.Entry.Key != key ||
            string.IsNullOrWhiteSpace(note.Entry.Evidence) || string.IsNullOrWhiteSpace(note.Detail))
            throw new InvalidOperationException("The selected handoff is unavailable or incomplete.");
        var session = await successor.CreateSessionAsync(cancellationToken).ConfigureAwait(false);
        return (session, new ChatMessage(ChatRole.User, string.Join(Environment.NewLine,
            FreeHandInstructions.Handoff, note.Entry.Summary, note.Entry.Evidence, note.Detail)));
    }
}
