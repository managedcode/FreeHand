using Microsoft.Extensions.AI;

namespace ManagedCode.FreeHand;

/// <summary>A bounded, volatile archive for a single local session. Persistent hosts supply their own IRunArchive.</summary>
public sealed class SessionArchive(int maxEntries = 32, int maxOutputCharacters = 4_000_000) : IRunArchive
{
    private readonly Dictionary<string, string> _outputs = new(StringComparer.Ordinal);
    private readonly Dictionary<string, IReadOnlyList<ChatMessage>> _contexts = new(StringComparer.Ordinal);
    private int _characters;

    public IReadOnlyDictionary<string, IReadOnlyList<ChatMessage>> Contexts => _contexts;
    public IEnumerable<string> Outputs => _outputs.Keys;

    public ValueTask<string> SaveContextAsync(IReadOnlyList<ChatMessage> messages, CancellationToken cancellationToken)
    {
        var id = NewId(cancellationToken);
        _contexts.Add(id, messages.Select(m => m.Clone()).ToArray());
        return ValueTask.FromResult(id);
    }

    public ValueTask<string> SaveOutputAsync(string callId, string text, CancellationToken cancellationToken)
    {
        var id = NewId(cancellationToken);
        if (text.Length > maxOutputCharacters - _characters) throw new InvalidOperationException("archive size");
        _outputs.Add(id, text);
        _characters += text.Length;
        return ValueTask.FromResult(id);
    }

    public ValueTask<string> ReadAsync(string reference, int offset, int count, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var output = _outputs[reference];
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(offset, output.Length);
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        return ValueTask.FromResult(output.Substring(offset, Math.Min(count, output.Length - offset)));
    }

    private string NewId(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_contexts.Count + _outputs.Count >= maxEntries) throw new InvalidOperationException("archive entries");
        return Guid.NewGuid().ToString("N");
    }
}
