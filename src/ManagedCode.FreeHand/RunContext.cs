using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace ManagedCode.FreeHand;

internal sealed class RunContext(FreeHandOptions options, RunMeter meter, string cacheKey)
{
    private readonly Dictionary<string, string> _outputLinks = new(StringComparer.Ordinal);
    private readonly HashSet<string> _links = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> _pending = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _accepted = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _editable = new(StringComparer.Ordinal);
    private sealed record Summary(string[] Prefix, ChatMessage Message);
    private readonly string _summaryKey = $"ManagedCode.FreeHand.Summary.{cacheKey}";
    private readonly AgentSessionStateBag _localState = options.SessionState ?? new();
    private AgentSessionStateBag State => AIAgent.CurrentRunContext?.Session?.StateBag ?? _localState;
    internal AIFunction? Reader { get; private set; }
    private bool _imagesRemoved, _reasoningRemoved;

    internal IEnumerable<AITool> Tools()
    {
        if (options.Archive is not null)
            yield return Reader = AIFunctionFactory.Create(ReadOutputAsync, "read_run_output",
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

    internal async ValueTask<List<ChatMessage>> PrepareAsync(List<ChatMessage> original, bool canRead, CancellationToken token)
    {
        var messages = new List<ChatMessage>(original.Count);
        _editable.Clear();
        if (State.TryGetValue<Summary>(_summaryKey, out var saved) && saved is not null &&
            original.Where(m => m.Role != ChatRole.System).Take(saved.Prefix.Length).Select(Key).SequenceEqual(saved.Prefix))
        {
            var skipped = 0;
            var current = new List<ChatMessage>(original.Count);
            foreach (var item in original)
            {
                if (item.Role == ChatRole.System || skipped >= saved.Prefix.Length) current.Add(item);
                else if (++skipped == saved.Prefix.Length) current.Add(saved.Message);
            }
            original = current;
        }
        for (int i = 0; i < original.Count; i++)
        {
            var message = original[i];
            if (options.AllowContextEditing && i < original.Count - 1 &&
                message.Role == ChatRole.Assistant && message.Contents is [TextContent text])
            {
                string key = $"{i}-{Key(message)[..12]}";
                if (!_pending.TryGetValue(key, out var replacement)) _accepted.TryGetValue(key, out replacement);
                if (replacement is "") continue;
                _editable[key] = replacement ?? text.Text;
                if (replacement != null) message = new(ChatRole.Assistant, replacement);
            }

            // Most messages pass through unchanged. Copy only when a block actually changes.
            List<AIContent>? contents = null;
            for (var index = 0; index < message.Contents.Count; index++)
            {
                var content = message.Contents[index];
                AIContent? replacement = content;
                if ((_imagesRemoved && IsImage(content)) || (_reasoningRemoved && content is TextReasoningContent))
                    replacement = null;
                else if (canRead && content is FunctionResultContent result)
                    replacement = await BoundAsync(result, token);
                if (contents is null && !ReferenceEquals(content, replacement))
                    contents = [.. message.Contents.Take(index)];
                if (replacement is not null) contents?.Add(replacement);
            }
            if (contents is { Count: 0 }) continue;
            if (contents is not null)
            {
                message = message.Clone();
                message.Contents = contents;
                message.RawRepresentation = null;
            }
            messages.Add(message);
        }
        RepairPairs(messages);
        if (_imagesRemoved) messages.Add(new(ChatRole.User, FreeHandInstructions.RejectedImage));
        return messages;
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
            HashSet<string>? missing = null;
            foreach (var item in messages[i].Contents)
                if (item is FunctionCallContent call) (missing ??= new(StringComparer.Ordinal)).Add(call.CallId);
            if (missing is null) continue;
            while (i + 1 < messages.Count && messages[i + 1].Role == ChatRole.Tool)
                foreach (var result in messages[++i].Contents.OfType<FunctionResultContent>()) missing.Remove(result.CallId);
            if (missing.Count > 0)
                messages.Insert(++i, new(ChatRole.Tool, missing.Select(id => (AIContent)new FunctionResultContent(id,
                    FreeHandInstructions.MissingResult)).ToList()));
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
        int head = char.IsHighSurrogate(text[keep - 1]) ? keep - 1 : keep;
        int tail = char.IsLowSurrogate(text[^keep]) ? keep - 1 : keep;
        return new(result.CallId, string.Concat(text.AsSpan(..head), marker, text.AsSpan(^tail..))) { Exception = result.Exception };
    }

    internal void Compact(List<ChatMessage> original, ChatMessage[] reduced)
    {
        // Persist only the replaced prefix's fingerprints and native summary. Preserve fresh context providers.
        var included = reduced.Where(m => m.Role != ChatRole.System).ToArray();
        var prefix = original.Where(m => m.Role != ChatRole.System).SkipLast(included.Length - 1).Select(Key).ToArray();
        if (prefix.Length == 0) throw new FreeHandLimitException(RunLimit.Context);
        State.SetValue(_summaryKey, new Summary(prefix, included[0]));
    }

    private static string Key(ChatMessage message) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(message, AIJsonUtilities.DefaultOptions)));

    private static string Digest(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
}
