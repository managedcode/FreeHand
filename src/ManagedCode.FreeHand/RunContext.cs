using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace ManagedCode.FreeHand;

#pragma warning disable MAAI001 // FileAccessProvider and AgentFileStore are experimental Agent Framework APIs.
internal sealed class RunContext(FreeHandOptions options, RunMeter meter, string cacheKey)
{
    internal const string Folder = "freehand";
    private readonly Dictionary<string, string> _saved = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> _pending = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _editable = new(StringComparer.Ordinal);
    private readonly string _editsKey = $"ManagedCode.FreeHand.Edits.{cacheKey}";
    private Dictionary<string, string>? _accepted;
    private bool _imagesRemoved, _reasoningRemoved;

    private static AgentSessionStateBag? State => AIAgent.CurrentRunContext?.Session?.StateBag;

    // Edits accepted in earlier runs of this session, or in this client when no session is active.
    private Dictionary<string, string> Accepted => _accepted ??=
        State?.TryGetValue(_editsKey, out Dictionary<string, string>? saved, FreeHandJsonContext.Default.Options) == true &&
        saved is not null ? new(saved, StringComparer.Ordinal) : new(StringComparer.Ordinal);

    internal IEnumerable<AITool> Tools()
    {
        if (options.SharedContext is { } reader)
            foreach (var tool in new SharedContextTools(reader, meter).Create(options.AllowSharing))
                yield return tool;
        if (!options.AllowContextEditing) yield break;
        yield return AIFunctionFactory.Create(ListEditable, "context_list",
            "List older assistant notes available to shorten in the working context.");
        yield return AIFunctionFactory.Create(Shorten, "context_shorten",
            "Shorten an older assistant note by id. An empty replacement removes the note from working context.");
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
        if (_pending.IsEmpty) return;
        foreach (var edit in _pending) Accepted[edit.Key] = edit.Value;
        _pending.Clear();
        State?.SetValue(_editsKey, new Dictionary<string, string>(Accepted, StringComparer.Ordinal),
            FreeHandJsonContext.Default.Options);
    }

    internal async ValueTask<List<ChatMessage>> PrepareAsync(IReadOnlyList<ChatMessage> history, bool canSave,
        CancellationToken token)
    {
        var messages = new List<ChatMessage>(history.Count);
        _editable.Clear();
        var notes = options.AllowContextEditing ? new Dictionary<string, int>(StringComparer.Ordinal) : null;
        for (int i = 0; i < history.Count; i++)
        {
            var message = history[i];
            if (notes is not null && i < history.Count - 1 &&
                message.Role == ChatRole.Assistant && message.Contents is [TextContent text])
            {
                // The id depends only on the note and its repeat count, so it stays valid across runs and compaction.
                var digest = Digest(text.Text)[..12];
                var occurrence = notes[digest] = notes.GetValueOrDefault(digest) + 1;
                var key = $"{digest}-{occurrence}";
                if (!_pending.TryGetValue(key, out var replacement)) Accepted.TryGetValue(key, out replacement);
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
                else if (canSave && content is FunctionResultContent result)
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
                if (item is FunctionCallContent { InformationalOnly: false } call)
                    (missing ??= new(StringComparer.Ordinal)).Add(call.CallId);
            if (missing is null) continue;
            // A provider that runs a call itself returns the result in the same message.
            foreach (var result in messages[i].Contents.OfType<FunctionResultContent>()) missing.Remove(result.CallId);
            while (i + 1 < messages.Count && messages[i + 1].Role == ChatRole.Tool)
                foreach (var result in messages[++i].Contents.OfType<FunctionResultContent>()) missing.Remove(result.CallId);
            if (missing.Count > 0)
                messages.Insert(++i, new(ChatRole.Tool, missing.Select(id => (AIContent)new FunctionResultContent(id,
                    FreeHandInstructions.MissingResult)).ToList()));
        }
    }

    private async ValueTask<FunctionResultContent> BoundAsync(FunctionResultContent result, CancellationToken token)
    {
        string? text = result.Result switch
        {
            string s => s,
            JsonElement json when json.ValueKind == JsonValueKind.String => json.GetString(),
            JsonElement json => json.GetRawText(),
            TextContent item => item.Text,
            _ => null
        };
        if (text is null || text.Length <= options.OutputCharacters) return result;
        var digest = Digest(result.CallId + "\n" + text);
        if (!_saved.TryGetValue(digest, out var path))
        {
            path = $"{Folder}/outputs/{digest[..32]}.txt";
            if (!await options.Files!.FileExistsAsync(path, token))
            {
                await options.Files.WriteAsync(path, text, token);
                await meter.NotifyAsync(RunEventKind.Archived, token, "output");
            }
            _saved[digest] = path;
        }
        string marker = $"\n[Full output {text.Length} characters saved to {path}. " +
            $"Read the lines you need with {FileAccessProvider.ReadLinesToolName}.]\n";
        int keep = (options.OutputCharacters - marker.Length) / 2;
        if (keep < 1) throw new InvalidOperationException("The saved output reference exceeds the output limit.");
        int head = char.IsHighSurrogate(text[keep - 1]) ? keep - 1 : keep;
        int tail = char.IsLowSurrogate(text[^keep]) ? keep - 1 : keep;
        return new(result.CallId, string.Concat(text.AsSpan(..head), marker, text.AsSpan(^tail..))) { Exception = result.Exception };
    }

    internal static string Digest(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
}
#pragma warning restore MAAI001
