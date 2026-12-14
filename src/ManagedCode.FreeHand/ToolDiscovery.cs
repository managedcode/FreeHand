using System.Collections.Concurrent;
using Microsoft.Extensions.AI;

namespace ManagedCode.FreeHand;

/// <summary>Include the returned tools above function invocation. Only the provider-facing schema list is filtered.</summary>
public sealed class ToolDiscovery
{
    private readonly ConcurrentDictionary<string, byte> _selected = new(StringComparer.Ordinal);
    private readonly HashSet<string> _deferred;
    private readonly AIFunction[] _functions;

    public ToolDiscovery(IEnumerable<AIFunction> functions)
    {
        _functions = functions.OrderBy(f => f.Name, StringComparer.Ordinal).ToArray();
        _deferred = _functions.Select(f => f.Name).ToHashSet(StringComparer.Ordinal);
        if (_deferred.Count != _functions.Length || _deferred.Contains("tool_search"))
            throw new ArgumentException("Discovery requires unique tool names and reserves tool_search.", nameof(functions));
        Search = AIFunctionFactory.Create(SearchTools, "tool_search",
            "Find available actions by name or purpose. Matching tools become callable directly on the next step. " +
            "Pass an empty query and an offset to browse.");
    }

    public AIFunction Search { get; }
    public IEnumerable<AITool> Tools => _functions.Append(Search);

    private string[] SearchTools(string query, int offset = 0)
    {
        var words = query.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var matches = _functions.Where(f => words.All(word =>
                f.Name.Contains(word, StringComparison.OrdinalIgnoreCase) ||
                f.Description.Contains(word, StringComparison.OrdinalIgnoreCase)))
            .Skip(Math.Max(0, offset)).Take(8).ToArray();
        foreach (var match in matches) _selected.TryAdd(match.Name, 0);
        return matches.Select(m => $"{m.Name} — {m.Description}").ToArray();
    }

    internal bool Visible(AITool tool) => !_deferred.Contains(tool.Name) || _selected.ContainsKey(tool.Name);
}
