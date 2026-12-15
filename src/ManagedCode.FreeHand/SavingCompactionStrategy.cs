using Microsoft.Agents.AI;
using Microsoft.Agents.AI.Compaction;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace ManagedCode.FreeHand;

#pragma warning disable MAAI001
/// <summary>Runs the inner strategy, then saves the messages its new summary replaced and names that file in the summary,
/// so the model can read the original wording again.</summary>
internal sealed class SavingCompactionStrategy(CompactionStrategy inner,
    Func<IReadOnlyList<ChatMessage>, CancellationToken, ValueTask<string>>? save) : CompactionStrategy(CompactionTriggers.Always)
{
    protected override async ValueTask<bool> CompactCoreAsync(CompactionMessageIndex index, ILogger logger,
        CancellationToken cancellationToken)
    {
        var included = index.Groups.Where(g => !g.IsExcluded).ToHashSet();
        if (!await inner.CompactAsync(index, logger, cancellationToken)) return false;
        var summary = index.Groups.FirstOrDefault(g => g.Kind == CompactionGroupKind.Summary && !included.Contains(g));
        if (save is null || summary is null) return true;
        var replaced = index.Groups.Where(g => g.IsExcluded && included.Contains(g)).SelectMany(g => g.Messages).ToArray();
        var path = await save(replaced, cancellationToken);
        summary.Messages[^1].Contents.Add(new TextContent($"\n[The conversation this summary replaces is saved to {path}. " +
            $"Read the lines you need with {FileAccessProvider.ReadLinesToolName}.]"));
        return true;
    }
}
#pragma warning restore MAAI001
