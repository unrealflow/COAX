using System.Diagnostics;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Coax.Acp;
using Coax.Desktop.Services.Contracts;

namespace Coax.Desktop.Services.Ui;

/// <summary>
/// Routes <c>ui.*</c> actions to the attached main window. The host bridge belongs to a
/// per-workspace runtime, so the window registers itself here after construction; the bridge
/// only forwards. Every action runs serialized, on the UI thread, without activating the window.
/// </summary>
internal static class UiActionRouter
{
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static TopLevel? _window;
    private static Func<string>? _cwd;
    private static Action<string>? _log;
    private static UiRevisionStore _store = new();

    public static bool Attached => _window is not null;

    public static void Attach(TopLevel window, Func<string> cwd, Action<string>? log = null)
    {
        _window = window;
        _cwd = cwd;
        _log = log;
        _store = new UiRevisionStore();
    }

    public static void Detach(TopLevel window)
    {
        if (!ReferenceEquals(_window, window)) return;
        _window = null;
        _cwd = null;
        _store.Clear();
    }

    public static bool Enabled => SharedConfig.AgentsReadOnly.GetBool("ui", "enabled") ?? true;

    private static bool AllowDangerous => SharedConfig.AgentsReadOnly.GetBool("ui", "allowDangerous") ?? false;

    public static async Task<JsonObject> DispatchAsync(JsonObject args, CancellationToken ct)
    {
        var action = Str(args, "action") ?? throw new AcpException(
            "ui: missing action", "BAD_ARGUMENT");
        if (!UiActionContract.Actions.Contains(action, StringComparer.Ordinal))
            throw new AcpException($"ui: unknown action {action}", "BAD_ARGUMENT");
        if (!Enabled) throw new AcpException("ui: disabled by agents.json ui.enabled", "UI_DISABLED");
        if (_window is null) throw new AcpException("ui: window not attached", "UNAVAILABLE");

        await Gate.WaitAsync(ct).ConfigureAwait(false);
        var started = Stopwatch.StartNew();
        try
        {
            var result = action == UiActionContract.Tree
                ? await TreeAsync(args, ct).ConfigureAwait(false)
                : await WriteAsync(action, args, ct).ConfigureAwait(false);
            Audit(action, args, "ok", null, started.ElapsedMilliseconds);
            return result;
        }
        catch (Exception ex)
        {
            Audit(action, args, "error", ex is AcpException acp ? acp.Code : ex.GetType().Name,
                started.ElapsedMilliseconds);
            throw;
        }
        finally
        {
            Gate.Release();
        }
    }

    /// <summary>探针 / 旧 VM 回调的同步点击：调用方已在 UI 线程，仅走用户操作合成。</summary>
    internal static bool ClickSync(string target)
    {
        if (_window is null) return false;
        try
        {
            var snapshot = UiTreeReader.Capture(_window, true, true, false, 400, "all");
            var entry = Resolve(snapshot, _window, target, new JsonObject
            {
                ["action"] = UiActionContract.Click,
            });
            UiInputSimulator.Click(entry.Control, _window, MouseButton.Left, 1);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    // ── ui.tree ─────────────────────────────────────────────────────────

    private static async Task<JsonObject> TreeAsync(JsonObject args, CancellationToken ct)
    {
        var interactiveOnly = Bool(args, "interactiveOnly") ?? true;
        var includeBounds = Bool(args, "includeBounds") ?? false;
        var limit = Int(args, "limit") ?? 400;
        var scope = Str(args, "scope") ?? "all";
        var since = Long(args, "since");
        var waitMs = Math.Clamp(Int(args, "waitMs") ?? 0, 0, 120_000);
        var until = args["until"] as JsonObject;
        // `until` compares node values. Force values into the capture for value predicates so the
        // wait can actually match instead of always timing out on a null value.
        var includeValues = Bool(args, "includeValues") ?? false;
        if (until is not null && (until["valueEquals"] is not null || until["textContains"] is not null))
            includeValues = true;

        var capture = (Func<Task<UiSnapshot>>)(() => CaptureAsync(interactiveOnly, includeValues,
            includeBounds, limit, scope));

        if (since is { } cursor)
        {
            var baseline = _store.Find(cursor);
            if (baseline is null)
            {
                var current = await capture().ConfigureAwait(false);
                var nextRev = await OnUiAsync(() => _store.Record(current)).ConfigureAwait(false);
                var full = await OnUiAsync(() => BuildTree(current, nextRev, interactiveOnly,
                    includeValues, includeBounds)).ConfigureAwait(false);
                full["staleRev"] = true;
                full["since"] = cursor;
                return full;
            }

            var (latest, timeout) = await WaitUntilAsync(capture, until, waitMs, ct).ConfigureAwait(false);
            var diff = await OnUiAsync(() => UiObserver.Diff(baseline, latest, includeValues))
                .ConfigureAwait(false);
            var diffRev = await OnUiAsync(() => _store.Record(latest)).ConfigureAwait(false);
            diff["ok"] = true;
            diff["action"] = UiActionContract.Tree;
            diff["rev"] = diffRev;
            diff["since"] = cursor;
            diff["staleRev"] = false;
            diff["timeout"] = timeout;
            diff["settled"] = true;
            return diff;
        }

        var snapshot = await capture().ConfigureAwait(false);
        if (until is not null)
        {
            var (waited, timeout) = await WaitUntilAsync(capture, until, waitMs, ct).ConfigureAwait(false);
            snapshot = waited;
            if (timeout)
            {
                var timeoutRev = await OnUiAsync(() => _store.Record(snapshot)).ConfigureAwait(false);
                var full = await OnUiAsync(() => BuildTree(snapshot, timeoutRev, interactiveOnly,
                    includeValues, includeBounds)).ConfigureAwait(false);
                full["timeout"] = true;
                return full;
            }
        }

        var rev = await OnUiAsync(() => _store.Record(snapshot)).ConfigureAwait(false);
        return await OnUiAsync(() => BuildTree(snapshot, rev, interactiveOnly, includeValues,
            includeBounds)).ConfigureAwait(false);
    }

    private static JsonObject BuildTree(UiSnapshot snapshot, long rev, bool interactiveOnly,
        bool includeValues, bool includeBounds)
    {
        var nodes = new JsonArray();
        foreach (var entry in snapshot.Entries)
            nodes.AddNode(UiObserver.ToJson(entry.Node, includeBounds));
        return new JsonObject
        {
            ["ok"] = true,
            ["action"] = UiActionContract.Tree,
            ["rev"] = rev,
            ["interactiveOnly"] = interactiveOnly,
            ["includeValues"] = includeValues,
            ["topLevels"] = new JsonArray(snapshot.TopLevels.Select(t => (JsonNode?)t).ToArray()),
            ["count"] = snapshot.Entries.Count,
            ["total"] = snapshot.Total,
            ["truncated"] = snapshot.Truncated,
            ["settled"] = true,
            ["nodes"] = nodes,
        };
    }

    private static async Task<(UiSnapshot Snapshot, bool Timeout)> WaitUntilAsync(
        Func<Task<UiSnapshot>> capture, JsonObject? until, int waitMs, CancellationToken ct)
    {
        var snapshot = await capture().ConfigureAwait(false);
        if (until is null || waitMs <= 0) return (snapshot, false);
        var started = Environment.TickCount64;
        while (Environment.TickCount64 - started < waitMs)
        {
            if (UntilSatisfied(snapshot, until)) return (snapshot, false);
            await Task.Delay(100, ct).ConfigureAwait(false);
            snapshot = await capture().ConfigureAwait(false);
        }

        return (snapshot, !UntilSatisfied(snapshot, until));
    }

    private static bool UntilSatisfied(UiSnapshot snapshot, JsonObject until)
    {
        var id = Str(until, "id");
        if (string.IsNullOrWhiteSpace(id)) return true;
        var entry = snapshot.Find(id!);
        if (Bool(until, "appear") == true) return entry is not null;
        if (Bool(until, "disappear") == true) return entry is null;
        if (entry is null) return false;
        if (Bool(until, "enabled") is { } enabled) return entry.Node.Enabled == enabled;
        if (Str(until, "valueEquals") is { } expected) return entry.Node.Value == expected;
        if (Str(until, "textContains") is { } text)
            return (entry.Node.Value?.Contains(text, StringComparison.Ordinal) ?? false) ||
                   (entry.Node.Label?.Contains(text, StringComparison.Ordinal) ?? false);
        return true;
    }

    // ── write actions ──────────────────────────────────────────────────

    private static async Task<JsonObject> WriteAsync(string action, JsonObject args,
        CancellationToken ct)
    {
        var observe = Str(args, "observe") ?? UiActionContract.ObserveDelta;
        if (!UiActionContract.ObserveModes.Contains(observe, StringComparer.Ordinal))
            throw new AcpException($"ui: unknown observe mode {observe}", "BAD_ARGUMENT");
        var includeBounds = Bool(args, "includeBounds") ?? false;
        var quietMs = Math.Clamp(Int(args, "quietMs") ?? 100, 0, 1000);
        var maxMs = Math.Clamp(Int(args, "maxMs") ?? 800, 50, 5000);
        var target = Str(args, "target");
        var confirm = Str(args, "confirm");
        var started = Stopwatch.StartNew();

        var before = observe == UiActionContract.ObserveNone
            ? null
            : await CaptureAsync(true, true, includeBounds, 400, "all").ConfigureAwait(false);

        var executed = await OnUiAsync(() => Execute(action, args, target, confirm)).ConfigureAwait(false);
        // Stillness must see non-interactive text growth too (assistant body streaming), so the
        // settle captures the full tree; the returned delta stays on interactive nodes.
        var (settledSnapshot, settled) = await WaitSettledAsync(
            () => CaptureAsync(false, true, includeBounds, 600, "all"), quietMs, maxMs, ct)
            .ConfigureAwait(false);
        _ = settledSnapshot;
        var after = await CaptureAsync(true, true, includeBounds, 400, "all").ConfigureAwait(false);

        var rev = await OnUiAsync(() => _store.Record(after)).ConfigureAwait(false);
        var response = new JsonObject
        {
            ["ok"] = true,
            ["action"] = action,
            ["rev"] = rev,
            ["tookMs"] = started.ElapsedMilliseconds,
            ["settled"] = settled,
            ["target"] = target ?? executed.Id,
            ["focus"] = FocusId(after),
        };

        if (before is not null)
        {
            var diff = await OnUiAsync(() => UiObserver.Diff(before, after)).ConfigureAwait(false);
            switch (observe)
            {
                case UiActionContract.ObserveSummary:
                    response["counts"] = diff["counts"]?.DeepClone();
                    response["changedIds"] = diff["changedIds"]?.DeepClone();
                    break;
                case UiActionContract.ObservePatch:
                    response["patch"] = await OnUiAsync(() => UiObserver.Patch(before, after))
                        .ConfigureAwait(false);
                    break;
                default:
                    CopyFields(diff, response, "counts", "changedIds", "diff", "truncated");
                    break;
            }
        }

        return response;
    }

    /// <summary>Runs on the UI thread.</summary>
    private static (string Id, string? Label) Execute(string action, JsonObject args, string? target,
        string? confirm)
    {
        var window = _window ?? throw new AcpException("ui: window not attached", "UNAVAILABLE");
        // Interactive capture: named targets are interactive by contract, and a full-tree walk
        // would push deep controls past the node limit. The hit control is re-read from the same
        // snapshot below so its own id / label drives the danger check.
        var snapshot = UiTreeReader.Capture(window, true, true, false, 400, "all");
        var entry = Resolve(snapshot, window, target, args);

        switch (action)
        {
            case UiActionContract.Click:
            {
                var button = ParseButton(Str(args, "button"));
                var count = Math.Clamp(Int(args, "count") ?? 1, 1, 2);
                Control control;
                if (args["at"] is JsonObject at && TryPoint(at, out var point))
                {
                    // A popup node's bounds are relative to its own top level, not the main window.
                    var root = ResolveRoot(snapshot, window, Str(args, "topLevel")) ?? entry.Root;
                    var hit = HitControl(root, point) ?? throw new AcpException(
                        "ui: no control at point", "TARGET_NOT_FOUND");
                    // Clicking a TextBlock inside a button must target the button itself.
                    control = InteractiveAncestor(hit);
                    // Danger / interactivity follow the actual click target; never fall back to
                    // the (possibly harmless) named target when it differs.
                    entry = EntryFor(snapshot, control) ?? UiTreeReader.DescribeEntry(control, root);
                }
                else
                {
                    control = InteractiveAncestor(entry.Control);
                    entry = EntryFor(snapshot, control) ?? entry;
                }
                EnsureInteractive(entry);
                EnsureConfirmed(entry, confirm);
                UiInputSimulator.Click(control, TopLevel.GetTopLevel(control) ?? window, button, count);
                break;
            }
            case UiActionContract.Type:
            {
                var text = Str(args, "text") ?? throw new AcpException(
                    "ui.type: missing text", "BAD_ARGUMENT");
                if (text.Length > 8000) throw new AcpException(
                    "ui.type: text exceeds 8000 characters", "BAD_ARGUMENT");
                EnsureConfirmed(entry, confirm);
                EnsureInteractive(entry);
                if (entry.Control is not TextBox and not Controls.TerminalKeySink)
                    throw new AcpException(
                        $"ui.type: target '{entry.Node.Id}' does not accept text input",
                        "NOT_INTERACTIVE");
                if (!entry.Control.Focusable) throw new AcpException(
                    $"ui.type: target '{entry.Node.Id}' is not focusable", "NOT_FOCUSABLE");
                UiInputSimulator.Type(entry.Control, text);
                break;
            }
            case UiActionContract.Key:
            {
                var key = ParseKey(Str(args, "key") ??
                    throw new AcpException("ui.key: missing key", "BAD_ARGUMENT"));
                var modifiers = ParseModifiers(args["modifiers"] as JsonArray);
                EnsureConfirmed(entry, confirm);
                EnsureInteractive(entry);
                UiInputSimulator.SendKey(entry.Control, key, modifiers);
                break;
            }
            case UiActionContract.Scroll:
            {
                var dx = Number(args, "deltaX") ?? 0;
                var dy = Number(args, "deltaY") ?? 0;
                Point? at = args["at"] is JsonObject atNode && TryPoint(atNode, out var point)
                    ? point
                    : null;
                if (!UiInputSimulator.Scroll(entry.Control, entry.Root, dx, dy, at))
                    throw new AcpException($"ui.scroll: no scroll host for '{entry.Node.Id}'",
                        "NOT_INTERACTIVE");
                break;
            }
            case UiActionContract.Drag:
            {
                EnsureConfirmed(entry, confirm);
                EnsureInteractive(entry);
                if (!TryDragPoints(args, out var from, out var to))
                {
                    var center = UiInputSimulator.Center(entry.Control, entry.Root);
                    from = center;
                    to = new Point(center.X + 40, center.Y);
                }
                var steps = Math.Clamp(Int(args, "steps") ?? 12, 1, 120);
                UiInputSimulator.Drag(entry.Control, entry.Root, from, to, steps);
                break;
            }
        }

        return (entry.Node.Id, entry.Node.Label);
    }

    /// <summary>纯坐标点击可能命中按钮内部的 TextBlock；事件与危险检查都落在可交互祖先上。</summary>
    private static Control InteractiveAncestor(Control control)
    {
        for (var current = control; current is not null; current = current.GetVisualParent() as Control)
            if (UiTreeReader.IsInteractive(current)) return current;
        return control;
    }

    private static UiEntry? EntryFor(UiSnapshot snapshot, Control control) =>
        snapshot.Entries.FirstOrDefault(e => ReferenceEquals(e.Control, control));

    private static void EnsureConfirmed(UiEntry entry, string? confirm)
    {
        if (!IsDangerous(entry) || AllowDangerous) return;
        if (string.Equals(confirm, entry.Node.Id, StringComparison.Ordinal)) return;
        throw new AcpException(
            $"ui: target '{entry.Node.Id}' ({entry.Node.Label}) is dangerous; " +
            "send confirm:\"<target>\" or set agents.json ui.allowDangerous",
            "CONFIRM_REQUIRED");
    }

    /// <summary>设计契约 §8：禁用 / 隐藏控件一律 NOT_INTERACTIVE，不静默投递事件。</summary>
    private static void EnsureInteractive(UiEntry entry)
    {
        if (entry.Control.IsEffectivelyEnabled && entry.Control.IsEffectivelyVisible) return;
        throw new AcpException(
            $"ui: target '{entry.Node.Id}' is not interactive (disabled or hidden)",
            "NOT_INTERACTIVE");
    }

    private static UiEntry Resolve(UiSnapshot snapshot, TopLevel window, string? target, JsonObject args)
    {
        var at = args["at"] as JsonObject;
        if (string.IsNullOrWhiteSpace(target))
        {
            if (at is not null && TryPoint(at, out var point))
            {
                var root = ResolveRoot(snapshot, window, Str(args, "topLevel")) ?? window;
                var hit = HitControl(root, point) ?? throw new AcpException(
                    "ui: no control at point", "TARGET_NOT_FOUND");
                return new UiEntry(new UiNode("at", "main", hit.GetType().Name, null, null,
                    hit.IsEffectivelyEnabled, hit.IsEffectivelyVisible,
                    ReferenceEquals(root.FocusManager?.GetFocusedElement(), hit), null, null, null,
                    null, null, true), hit, root);
            }

            if (args["action"] is JsonValue actionNode &&
                actionNode.TryGetValue<string>(out var action) &&
                action is UiActionContract.Type or UiActionContract.Key)
            {
                var focused = window.FocusManager?.GetFocusedElement();
                var focusedEntry = focused is null
                    ? null
                    : snapshot.Entries.FirstOrDefault(e => ReferenceEquals(e.Control, focused));
                if (focusedEntry is not null) return focusedEntry;
                throw new AcpException("ui: no focused control", "NOT_FOCUSABLE");
            }

            if (args["action"] is JsonValue scrollNode &&
                scrollNode.TryGetValue<string>(out var scrollAction) &&
                scrollAction == UiActionContract.Scroll)
            {
                var transcript = snapshot.Entries.FirstOrDefault(e =>
                    string.Equals(e.Control.Name, "TranscriptScroll", StringComparison.Ordinal)) ??
                    snapshot.Entries.FirstOrDefault(e => e.Control is ScrollViewer);
                if (transcript is not null) return transcript;
            }

            // 设计文档允许拖拽只给 from/to：起点坐标就是寻址依据。
            if (args["action"] is JsonValue dragNode &&
                dragNode.TryGetValue<string>(out var dragAction) &&
                dragAction == UiActionContract.Drag &&
                TryDragPoints(args, out var dragFrom, out _))
            {
                var dragRoot = ResolveRoot(snapshot, window, Str(args, "topLevel")) ?? window;
                if (HitControl(dragRoot, dragFrom) is { } hit)
                {
                    var pressTarget = InteractiveAncestor(hit);
                    var hitEntry = EntryFor(snapshot, pressTarget);
                    if (hitEntry is not null) return hitEntry;
                    return new UiEntry(new UiNode("at", "main", pressTarget.GetType().Name, null, null,
                        pressTarget.IsEffectivelyEnabled, pressTarget.IsEffectivelyVisible,
                        ReferenceEquals(dragRoot.FocusManager?.GetFocusedElement(), pressTarget),
                        null, null, null, null, null, true), pressTarget, dragRoot);
                }

                // The point is the addressing basis here; report where it landed instead of
                // surfacing the generic missing-target error.
                throw new AcpException(
                    $"ui: no interactive control at drag origin ({dragFrom.X:0},{dragFrom.Y:0})",
                    "TARGET_NOT_FOUND");
            }

            throw new AcpException("ui: missing target", "BAD_ARGUMENT");
        }

        var matches = snapshot.Entries.Where(e =>
            string.Equals(e.Node.Id, target, StringComparison.Ordinal)).ToList();
        if (matches.Count == 0)
        {
            matches = snapshot.Entries.Where(e =>
                string.Equals(e.Control.Name, target, StringComparison.OrdinalIgnoreCase)).ToList();
        }
        if (matches.Count == 0)
        {
            matches = snapshot.Entries.Where(e =>
                string.Equals(e.Node.Label, target, StringComparison.Ordinal)).ToList();
        }
        if (matches.Count == 1) return matches[0];
        if (matches.Count > 1)
        {
            throw new AcpException(
                "ui: ambiguous target; candidates=" +
                string.Join(",", matches.Take(12).Select(m => m.Node.Id)),
                "AMBIGUOUS_TARGET");
        }

        throw new AcpException(
            "ui: target not found: " + target + "; candidates=" +
            string.Join(",", snapshot.Entries.Take(16).Select(e => e.Node.Id)),
            "TARGET_NOT_FOUND");
    }

    private static TopLevel? ResolveRoot(UiSnapshot snapshot, TopLevel window, string? topLevel)
    {
        if (string.IsNullOrWhiteSpace(topLevel) || topLevel == "main") return window;
        foreach (var entry in snapshot.Entries)
            if (entry.Node.IsPopupRoot && string.Equals(entry.Node.Id, topLevel, StringComparison.Ordinal))
                return entry.Root;
        return null;
    }

    private static Control? HitControl(TopLevel root, Point point)
    {
        var hit = root.InputHitTest(point) as Visual;
        while (hit is not null)
        {
            if (hit is Control control && UiTreeReader.IsInteractive(control) &&
                control.IsEffectivelyVisible && control.IsEffectivelyEnabled)
                return control;
            hit = hit.GetVisualParent() as Visual;
        }

        return null;
    }

    private static async Task<(UiSnapshot Snapshot, bool Settled)> WaitSettledAsync(
        Func<Task<UiSnapshot>> capture, int quietMs, int maxMs, CancellationToken ct)
    {
        var started = Environment.TickCount64;
        var last = await capture().ConfigureAwait(false);
        var signature = UiObserver.Signature(last);
        var quietSince = Environment.TickCount64;
        while (Environment.TickCount64 - started < maxMs)
        {
            await Task.Delay(Math.Min(40, Math.Max(1, maxMs)), ct).ConfigureAwait(false);
            var next = await capture().ConfigureAwait(false);
            var nextSignature = UiObserver.Signature(next);
            if (nextSignature == signature)
            {
                if (Environment.TickCount64 - quietSince >= quietMs) return (next, true);
            }
            else
            {
                signature = nextSignature;
                quietSince = Environment.TickCount64;
            }

            last = next;
        }

        return (last, false);
    }

    private static string? FocusId(UiSnapshot snapshot)
    {
        var focused = snapshot.Entries.FirstOrDefault(e => e.Node.Focused);
        return focused?.Node.Id;
    }

    private static Task<UiSnapshot> CaptureAsync(bool interactiveOnly, bool includeValues,
        bool includeBounds, int limit, string scope) =>
        Dispatcher.UIThread.InvokeAsync(() =>
        {
            var window = _window ?? throw new AcpException("ui: window not attached", "UNAVAILABLE");
            return UiTreeReader.Capture(window, interactiveOnly, includeValues, includeBounds, limit,
                scope);
        }).GetTask();

    private static Task<T> OnUiAsync<T>(Func<T> work) => Dispatcher.UIThread.InvokeAsync(work).GetTask();

    private static bool IsDangerous(UiEntry entry) =>
        UiActionContract.IsDangerousText(entry.Node.Id, entry.Node.Label);

    private static void Audit(string action, JsonObject args, string outcome, string? reason, long ms)
    {
        try
        {
            var (keys, chars) = McpAuditEntry.Summarize(args);
            var entry = new McpAuditEntry(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                "agent", UiActionContract.Tool, action, outcome, reason, keys, chars, ms);
            McpAuditLog.Append(_cwd?.Invoke() ?? Environment.CurrentDirectory, entry, _log);
        }
        catch
        {
            // Auditing is best-effort; never fail the UI action for it.
        }
    }

    private static void CopyFields(JsonObject from, JsonObject to, params string[] names)
    {
        foreach (var name in names)
            if (from[name] is { } value) to[name] = value.DeepClone();
    }

    private static MouseButton ParseButton(string? name) => name?.ToLowerInvariant() switch
    {
        "right" => MouseButton.Right,
        "middle" => MouseButton.Middle,
        _ => MouseButton.Left,
    };

    private static Key ParseKey(string name)
    {
        var normalized = name.Trim();
        if (normalized.Equals("return", StringComparison.OrdinalIgnoreCase)) normalized = "Enter";
        if (normalized.Equals("esc", StringComparison.OrdinalIgnoreCase)) normalized = "Escape";
        if (normalized.Equals("space", StringComparison.OrdinalIgnoreCase)) normalized = "Space";
        if (Enum.TryParse<Key>(normalized, ignoreCase: true, out var key)) return key;
        throw new AcpException("ui.key: unknown key " + name, "BAD_ARGUMENT");
    }

    private static KeyModifiers ParseModifiers(JsonArray? array)
    {
        var modifiers = KeyModifiers.None;
        if (array is null) return modifiers;
        foreach (var node in array)
        {
            var name = node?.GetValue<string>() ?? "";
            modifiers |= name.ToLowerInvariant() switch
            {
                "ctrl" or "control" => KeyModifiers.Control,
                "shift" => KeyModifiers.Shift,
                "alt" => KeyModifiers.Alt,
                "meta" or "win" or "cmd" => KeyModifiers.Meta,
                _ => KeyModifiers.None,
            };
        }

        return modifiers;
    }

    private static bool TryDragPoints(JsonObject args, out Point from, out Point to)
    {
        from = default;
        to = default;
        if (args["from"] is JsonObject fromNode && TryPoint(fromNode, out from) &&
            args["to"] is JsonObject toNode && TryPoint(toNode, out to))
            return true;
        return false;
    }

    private static bool TryPoint(JsonObject node, out Point point)
    {
        point = default;
        if (Number(node, "x") is not { } x || Number(node, "y") is not { } y) return false;
        point = new Point(x, y);
        return true;
    }

    private static string? Str(JsonObject args, string name) =>
        args[name] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static int? Int(JsonObject args, string name) =>
        args[name] is JsonValue value && value.TryGetValue<int>(out var number) ? number : null;

    private static long? Long(JsonObject args, string name) =>
        args[name] is JsonValue value && value.TryGetValue<long>(out var number) ? number : null;

    private static double? Number(JsonObject args, string name) =>
        args[name] is JsonValue value && value.TryGetValue<double>(out var number) ? number : null;

    private static bool? Bool(JsonObject args, string name) =>
        args[name] is JsonValue value && value.TryGetValue<bool>(out var flag) ? flag : null;
}
