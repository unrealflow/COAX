using System.Text;
using System.Text.Json.Nodes;
using Avalonia;

namespace Coax.Desktop.Services.Ui;

/// <summary>
/// Snapshot diffing and settle detection. All comparisons are id based and field based;
/// geometry is excluded unless the caller explicitly asked for bounds.
/// </summary>
internal static class UiObserver
{
    /// <summary>State fields carried by a delta <c>changed</c> item.</summary>
    private static IEnumerable<(string Name, JsonNode? Value)> State(UiNode node,
        bool includeValues)
    {
        yield return ("label", node.Label is null ? null : JsonValue.Create(node.Label));
        if (includeValues) yield return ("value", node.Value is null ? null : JsonValue.Create(node.Value));
        yield return ("enabled", JsonValue.Create(node.Enabled));
        yield return ("visible", JsonValue.Create(node.Visible));
        yield return ("focused", JsonValue.Create(node.Focused));
        yield return ("selected", node.Selected is null ? null : JsonValue.Create(node.Selected));
        yield return ("checked", node.Checked is null ? null : JsonValue.Create(node.Checked));
        yield return ("expanded", node.Expanded is null ? null : JsonValue.Create(node.Expanded));
        yield return ("scrollOffset", node.ScrollOffset is null
            ? null
            : JsonValue.Create(node.ScrollOffset.Value));
    }

    /// <summary>Full serialized node for <c>ui.tree</c>.</summary>
    public static JsonObject ToJson(UiNode node, bool includeBounds)
    {
        var json = new JsonObject
        {
            ["id"] = node.Id,
            ["topLevel"] = node.TopLevel,
            ["role"] = node.Role,
            ["label"] = node.Label,
            ["value"] = node.Value,
            ["enabled"] = node.Enabled,
            ["visible"] = node.Visible,
            ["focused"] = node.Focused,
            ["selected"] = node.Selected,
            ["checked"] = node.Checked,
            ["expanded"] = node.Expanded,
            ["scrollOffset"] = node.ScrollOffset,
            ["unstable"] = node.Unstable,
            ["interactive"] = true,
        };
        if (node.Peer is { } peer) json["peer"] = peer;
        if (includeBounds && node.Bounds is { } bounds)
        {
            json["bounds"] = new JsonArray(
                Math.Round(bounds.X, 1), Math.Round(bounds.Y, 1),
                Math.Round(bounds.Width, 1), Math.Round(bounds.Height, 1));
        }

        return json;
    }

    public static JsonObject Diff(UiSnapshot before, UiSnapshot after, bool includeValues = true,
        int limit = 40)
    {
        var oldById = Index(before);
        var newById = Index(after);
        var added = new JsonArray();
        var changed = new JsonArray();
        var removed = new JsonArray();
        var changedIds = new List<string>();
        var truncated = false;

        foreach (var (id, entry) in newById)
        {
            if (!oldById.TryGetValue(id, out var previous))
            {
                if (added.Count + changed.Count >= limit) truncated = true;
                else added.AddNode(Summary(entry.Node));
                continue;
            }

            var delta = ChangedFields(previous.Node, entry.Node, includeValues);
            if (delta is null) continue;
            if (added.Count + changed.Count >= limit)
            {
                truncated = true;
                continue;
            }

            changed.AddNode(delta);
            changedIds.Add(id);
        }

        foreach (var id in oldById.Keys)
        {
            if (newById.ContainsKey(id)) continue;
            if (removed.Count >= limit) truncated = true;
            else removed.AddValue(id);
        }

        return new JsonObject
        {
            ["counts"] = new JsonObject
            {
                ["added"] = added.Count,
                ["changed"] = changed.Count,
                ["removed"] = removed.Count,
                ["total"] = newById.Count,
            },
            ["changedIds"] = new JsonArray(changedIds.Select(id => (JsonNode?)id).ToArray()),
            ["diff"] = new JsonObject
            {
                ["added"] = added,
                ["changed"] = changed,
                ["removed"] = removed,
            },
            ["truncated"] = truncated,
        };
    }

    /// <summary>Cheap equality used by settle detection; values and labels are included.</summary>
    public static string Signature(UiSnapshot snapshot)
    {
        var builder = new StringBuilder(snapshot.Entries.Count * 32);
        foreach (var entry in snapshot.Entries)
        {
            var node = entry.Node;
            builder.Append(node.Id).Append('|')
                .Append(node.Enabled ? 1 : 0).Append(node.Visible ? 1 : 0)
                .Append(node.Focused ? 1 : 0).Append(node.Selected).Append(node.Checked)
                .Append(node.Expanded).Append('|')
                .Append(node.ScrollOffset?.ToString("0.0") ?? "-").Append('|')
                .Append(node.Text ?? "-").Append('|')
                .Append(node.Value ?? "-").Append('\n');
        }

        return builder.ToString();
    }

    /// <summary>Text patch mode: normalized one-line-per-node rendering with +/- prefixes.</summary>
    public static string Patch(UiSnapshot before, UiSnapshot after, int limit = 60)
    {
        var oldLines = before.Entries.Select(Line).ToList();
        var newLines = after.Entries.Select(Line).ToList();
        var oldSet = oldLines.ToHashSet();
        var newSet = newLines.ToHashSet();
        var builder = new StringBuilder();
        var lines = 0;
        foreach (var line in oldLines)
        {
            if (newSet.Contains(line)) continue;
            builder.Append("- ").AppendLine(line);
            if (++lines >= limit) return builder.ToString();
        }

        foreach (var line in newLines)
        {
            if (oldSet.Contains(line)) continue;
            builder.Append("+ ").AppendLine(line);
            if (++lines >= limit) return builder.ToString();
        }

        return builder.ToString();
    }

    private static string Line(UiEntry entry)
    {
        var node = entry.Node;
        var suffix = node.Value is { Length: > 0 } value ? $" value={value}" : "";
        return $"{node.Id}\t{node.Role}\t{node.Label}\t" +
               $"enabled={(node.Enabled ? 1 : 0)} visible={(node.Visible ? 1 : 0)} " +
               $"focus={(node.Focused ? 1 : 0)}{suffix}";
    }

    private static JsonObject? ChangedFields(UiNode before, UiNode after, bool includeValues)
    {
        var json = new JsonObject { ["id"] = after.Id };
        var any = false;
        foreach (var (name, value) in State(after, includeValues))
        {
            var previous = State(before, includeValues).First(p => p.Name == name).Value;
            if (JsonNode.DeepEquals(previous, value)) continue;
            json[name] = value?.DeepClone();
            any = true;
        }

        return any ? json : null;
    }

    private static JsonObject Summary(UiNode node) => new()
    {
        ["id"] = node.Id,
        ["role"] = node.Role,
        ["label"] = node.Label,
        ["topLevel"] = node.TopLevel,
    };

    private static Dictionary<string, UiEntry> Index(UiSnapshot snapshot)
    {
        var map = new Dictionary<string, UiEntry>(snapshot.Entries.Count, StringComparer.Ordinal);
        // Snapshot ids are already deduped; TryAdd keeps the first entry should a caller pass a
        // hand-built snapshot with duplicates.
        foreach (var entry in snapshot.Entries) map.TryAdd(entry.Node.Id, entry);
        return map;
    }
}
