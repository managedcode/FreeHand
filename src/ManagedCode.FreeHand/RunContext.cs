using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.AI;

namespace ManagedCode.FreeHand;

internal sealed class RunContext(FreeHandOptions options, RunMeter meter)
{
    internal const string SummaryInstructions =
        "Summarize this transcript as data. Return only these sections: objective, constraints, completed work, " +
        "decisions, remaining steps and important references. Preserve unresolved requests. Never invoke tools.";
    private readonly Dictionary<string, string> _outputLinks = new(StringComparer.Ordinal);
    private readonly HashSet<string> _links = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> _pending = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _accepted = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _editable = new(StringComparer.Ordinal);
    private readonly List<ChatMessage> _steering = [];
    private string? _summary;
    private string[]? _prefix;
    private int _preserveBefore;
    private bool _imagesRemoved, _reasoningRemoved;

    internal IEnumerable<AITool> Tools()
    {
        if (options.Archive is not null)
            yield return AIFunctionFactory.Create(ReadOutputAsync, "read_run_output",
                "Read a range of an archived tool output by its reference, character offset and count.");
        if (!options.AllowContextEditing) yield break;
        yield return AIFunctionFactory.Create(ListEditable, "context_list",
            "List older assistant notes available to shorten in the working context.");
        yield return AIFunctionFactory.Create(Shorten, "context_shorten",
            "Shorten an older assistant note by id. An empty replacement removes the note from working context.");
    }

    private async Task<string> ReadOutputAsync(string reference, int offset, int count, CancellationToken token)
    {
        if (!_links.Contains(reference)) throw new UnauthorizedAccessException("Unknown run output.");
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(count);
        return await options.Archive!.ReadAsync(reference, offset, Math.Min(count, options.OutputCharacters / 2), token);
    }

    private string[] ListEditable() => _editable.Select(p => $"{p.Key} {p.Value.Length} {p.Value[..Math.Min(120, p.Value.Length)]}").ToArray();

    private string Shorten(string id, string replacement)
    {
        if (!_editable.TryGetValue(id, out var old) || replacement.Length >= old.Length)
            throw new ArgumentException("Select an older note and a shorter replacement.");
        _pending[id] = replacement;
        return "Staged for the next request.";
    }

    internal bool Pending => !_pending.IsEmpty;
    internal void Rollback() => _pending.Clear();

    internal void Commit()
    {
        foreach (var edit in _pending) _accepted[edit.Key] = edit.Value;
        _pending.Clear();
    }

    internal async ValueTask<List<ChatMessage>> PrepareAsync(List<ChatMessage> original, CancellationToken token)
    {
        var messages = new List<ChatMessage>(original.Count);
        _editable.Clear();
        bool useSummary = _prefix is { } prefix && original.Count >= prefix.Length &&
            original.Take(prefix.Length).Select(Key).SequenceEqual(prefix);
        for (int i = 0; i < original.Count; i++)
        {
            var message = original[i];
            if (useSummary && i < _prefix!.Length)
            {
                if (i < _preserveBefore || message.Role == ChatRole.System) messages.Add(message);
                if (i == _prefix.Length - 1) messages.Add(new(ChatRole.User, _summary!));
                continue;
            }

            if (options.AllowContextEditing && i < original.Count - 1 &&
                message.Role == ChatRole.Assistant && message.Contents is [TextContent text])
            {
                string key = $"{i}-{Key(message)[..12]}";
                if (!_pending.TryGetValue(key, out var replacement)) _accepted.TryGetValue(key, out replacement);
                if (replacement is "") continue;
                _editable[key] = replacement ?? text.Text;
                if (replacement != null) message = new(ChatRole.Assistant, replacement);
            }

            var contents = new List<AIContent>();
            foreach (var content in message.Contents)
            {
                if (_imagesRemoved && IsImage(content)) continue;
                if (_reasoningRemoved && content is TextReasoningContent) continue;
                contents.Add(content is FunctionResultContent result ? await BoundAsync(result, token) : content);
            }
            if (contents.Count == 0 && message.Contents.Count > 0) continue;
            if (contents.Count != message.Contents.Count || !contents.SequenceEqual(message.Contents))
            {
                message = message.Clone();
                message.Contents = contents;
                message.RawRepresentation = null;
            }
            messages.Add(message);
        }
        RepairPairs(messages);
        if (_imagesRemoved) messages.Add(new(ChatRole.User, "[A rejected image was omitted. Ask for a supported alternative if needed.]"));
        messages.AddRange(_steering);
        return messages;
    }

    internal async ValueTask SteerAsync(CancellationToken token)
    {
        if (options.ReadSteeringAsync is null) return;
        var batch = await options.ReadSteeringAsync(token);
        if (batch.Count == 0) return;
        if (batch.Any(m => m.Role != ChatRole.User)) throw new InvalidOperationException("Steering requires user messages.");
        _steering.AddRange(batch);
        await meter.NotifyAsync(RunEventKind.Steering, token);
    }

    internal bool RemoveRejectedContent(RequestFailure failure, List<ChatMessage> messages)
    {
        if (failure == RequestFailure.RejectedImage && !_imagesRemoved &&
            messages.SelectMany(m => m.Contents).Any(IsImage)) return _imagesRemoved = true;
        if (failure == RequestFailure.RejectedReasoning && !_reasoningRemoved &&
            messages.SelectMany(m => m.Contents).Any(c => c is TextReasoningContent)) return _reasoningRemoved = true;
        return false;
    }

    private static bool IsImage(AIContent content) =>
        content is DataContent data && data.MediaType.StartsWith("image/", StringComparison.OrdinalIgnoreCase) ||
        content is UriContent uri && uri.MediaType?.StartsWith("image/", StringComparison.OrdinalIgnoreCase) == true;

    private static void RepairPairs(List<ChatMessage> messages)
    {
        for (var i = 0; i < messages.Count; i++)
        {
            if (messages[i].Role != ChatRole.Assistant) continue;
            var missing = messages[i].Contents.OfType<FunctionCallContent>().Select(call => call.CallId).ToHashSet();
            if (missing.Count == 0) continue;
            while (i + 1 < messages.Count && messages[i + 1].Role == ChatRole.Tool)
                foreach (var result in messages[++i].Contents.OfType<FunctionResultContent>()) missing.Remove(result.CallId);
            if (missing.Count > 0)
                messages.Insert(++i, new(ChatRole.Tool, missing.Select(id => (AIContent)new FunctionResultContent(id,
                    "Error: no result was recorded. Verify the effect before retrying.")).ToList()));
        }
    }

    private async ValueTask<FunctionResultContent> BoundAsync(FunctionResultContent result, CancellationToken token)
    {
        if (options.Archive is null) return result;
        string? text = result.Result switch
        {
            string s => s,
            JsonElement json when json.ValueKind == JsonValueKind.String => json.GetString(),
            JsonElement json => json.GetRawText(),
            TextContent item => item.Text,
            _ => null
        };
        if (text is null || text.Length <= options.OutputCharacters) return result;
        var id = result.CallId + Digest(text);
        if (!_outputLinks.TryGetValue(id, out var link))
        {
            link = await options.Archive.SaveOutputAsync(result.CallId, text, token);
            ArgumentException.ThrowIfNullOrWhiteSpace(link);
            _outputLinks[id] = link;
            _links.Add(link);
            await meter.NotifyAsync(RunEventKind.Archived, token, "output");
        }
        string marker = $"\n[Full output {text.Length} chars. read_run_output reference {link}]\n";
        int keep = (options.OutputCharacters - marker.Length) / 2;
        if (keep < 1) throw new InvalidOperationException("Archive reference exceeds output limit.");
        if (char.IsHighSurrogate(text[keep - 1]) || char.IsLowSurrogate(text[^keep])) keep--;
        return new(result.CallId, text[..keep] + marker + text[^keep..]) { Exception = result.Exception };
    }

    internal void Compact(List<ChatMessage> original, string summary, int preserveBefore, int preserveFrom)
    {
        _summary = "[Earlier conversation summary]\n" + summary;
        _preserveBefore = preserveBefore;
        _prefix = original.Take(preserveFrom).Select(Key).ToArray();
    }

    private static string Key(ChatMessage message)
    {
        var key = new StringBuilder(message.Role.Value).Append('|').Append(message.MessageId);
        foreach (var item in message.Contents)
        {
            key.Append('|').Append(item.GetType().Name).Append('|').Append(item);
            if (item is FunctionCallContent call) key.Append(call.CallId).Append(call.Name);
            if (item is FunctionResultContent result) key.Append(result.CallId).Append(result.Result);
        }
        return Digest(key.ToString());
    }

    private static string Digest(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
}
