using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace Coax.Desktop.Services;

/// <summary>一次回合快照的结果。</summary>
public sealed record TurnSnapshotResult(bool Recorded, string Commit, string Ref, string Tree, string Note)
{
    /// <summary>本轮的写前基线（发送时拍的 base；回退时是上一轮 end）。台账从这里取。</summary>
    public string PrevCommit { get; init; } = "";

    /// <summary>base 抓取失败、退回上一轮 end 作基线。</summary>
    public bool BaselineFallback { get; init; }

    public static TurnSnapshotResult Skipped(string note, string tree = "") =>
        new(false, "", "", tree, note);
}

/// <summary>
/// 发送时拍下的基线：回合结束用它算 base→end。TurnId / Stamp / Sequence 与 end ref 共用，
/// 保证同一轮的两条 ref 能被列表配对。
/// </summary>
public sealed record TurnBaseline(
    bool Recorded, string TurnId, string BaseCommit, string BaseRef, string Stamp, int Sequence, string Tree,
    string Note)
{
    public static TurnBaseline Skipped(string turnId, string note) =>
        new(false, turnId, "", "", "", 0, "", note);
}

/// <summary>
/// 每轮用户输入的工作区快照（需求 3）。使用独立 <c>GIT_DIR</c> 的影子仓库：
/// 真实仓库的 refs / index / objects 一律不写；每条记录是一个无父提交，
/// 删除过期 ref 后 <c>gc --prune=now</c> 能真正回收对象。
/// 目录：<c>%LOCALAPPDATA%\Coax\turn-history\&lt;workspace-hash&gt;\</c>。
/// 只在 Git 工作区启用；只记录文本文件；单文件上限 5 MB。
/// </summary>
public sealed class TurnHistoryService : IDisposable
{
    private const int GitTimeoutMs = 120_000;

    /// <summary>单文件上限：超过它的文件不进影子仓库。</summary>
    public const long MaxTextBytes = 5L * 1024 * 1024;

    /// <summary>文本嗅探窗口：前 8 KB 出现 NUL 即按二进制处理。</summary>
    private const int SniffBytes = 8 * 1024;

    private const int AddBatchSize = 128;

    private readonly string _cwd;
    private readonly Action<string> _log;
    private readonly string _root;
    private readonly string _gitDir;
    private readonly string _gitIndex;
    private readonly string _statePath;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private Timer? _cleanupTimer;
    private bool _started;
    private bool? _gitWorkspace;

    public TurnHistoryService(string cwd, Action<string> log)
    {
        _cwd = Path.GetFullPath(cwd);
        _log = log;
        _root = RootFor(_cwd);
        _gitDir = Path.Combine(_root, "shadow.git");
        _gitIndex = Path.Combine(_root, "shadow.index");
        _statePath = Path.Combine(_root, "state.json");
    }

    /// <summary>
    /// 工作区的影子仓库根目录。自动化脚本拿到的是与 <see cref="TurnHistoryService"/> 完全相同的路径，
    /// 调用方不要另抄 <see cref="WorkspaceKey"/> 的哈希算法。
    /// </summary>
    public static string RootFor(string cwd) => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Coax", "turn-history", WorkspaceKey(Path.GetFullPath(cwd)));

    public string Root => _root;

    /// <summary>保留小时数（默认 72 小时 = 3 天）。</summary>
    public int RetentionHours { get; set; } = 72;

    /// <summary>暂停记录：暂停后回合结束不扫描工作区，已有记录仍可查看与恢复。</summary>
    public bool Paused { get; set; }

    /// <summary>启动时做一次清理，之后每 6 小时一次；失败只写日志。非 Git 工作区不建目录。</summary>
    public void Start()
    {
        if (_started) return;
        _started = true;
        _ = Task.Run(async () =>
        {
            try
            {
                // Cleanup 内部先做 Git 工作区判定，非 Git 时不创建影子仓库。
                await CleanupAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _log($"回合快照初始化失败：{ex.Message}");
            }
        });
        _cleanupTimer = new Timer(_ => _ = Task.Run(async () =>
        {
            try { await CleanupAsync().ConfigureAwait(false); }
            catch (Exception ex) { _log($"回合快照清理失败：{ex.Message}"); }
        }), null, TimeSpan.FromHours(6), TimeSpan.FromHours(6));
    }

    public void Dispose()
    {
        _cleanupTimer?.Dispose();
        _cleanupTimer = null;
    }

    /// <summary>
    /// 用户发送时拍基线：扫描工作区 → 写 tree → 无父提交 → <c>refs/turns/&lt;utc&gt;-&lt;seq&gt;-base</c>。
    /// 必须早于 agent 第一次写盘；tree 与上一轮相同时复用上一提交，只新增 base ref。
    /// </summary>
    public async Task<TurnBaseline> CaptureBaselineAsync(string message, string turnId, string model,
        CancellationToken ct = default)
    {
        if (Paused) return TurnBaseline.Skipped(turnId, "回合快照已暂停");
        if (!await IsGitWorkspaceAsync(ct).ConfigureAwait(false))
            return TurnBaseline.Skipped(turnId, "非 Git 工作区");

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await EnsureRepositoryAsync().ConfigureAwait(false);
            var state = ReadState();
            var status = await GitAsync(ct, "status", "--porcelain=v1", "-z", "--no-renames",
                "--untracked-files=all").ConfigureAwait(false);
            if (status.Code != 0)
                return TurnBaseline.Skipped(turnId, "基线 status 失败：" + FirstLine(status.Err));

            var (addPaths, removePaths, skipped, skippedNow) =
                await SelectTextChangesAsync(state, status.Out, ct).ConfigureAwait(false);
            var next = state with { Skipped = skipped };
            var apply = await ApplyChangesAsync(addPaths, removePaths, ct).ConfigureAwait(false);
            if (apply.Length > 0) return TurnBaseline.Skipped(turnId, apply);

            var writeTree = await GitAsync(ct, "write-tree").ConfigureAwait(false);
            var tree = writeTree.Out.Trim();
            if (writeTree.Code != 0 || tree.Length == 0)
                return TurnBaseline.Skipped(turnId, "write-tree 失败：" + FirstLine(writeTree.Err));

            // tree 没变：复用上一轮提交，避免每轮都产生同内容的空提交。
            string commit;
            if (string.Equals(tree, state.LastTree, StringComparison.Ordinal) && state.LastCommit.Length > 0)
            {
                commit = state.LastCommit;
            }
            else
            {
                var text = CommitMessage(message, turnId, model, "base", "");
                var run = await GitAsync(ct, "commit-tree", tree, "-m", text).ConfigureAwait(false);
                commit = run.Out.Trim();
                if (run.Code != 0 || commit.Length == 0)
                    return TurnBaseline.Skipped(turnId, "commit-tree 失败：" + FirstLine(run.Err));
            }

            var seq = state.Sequence + 1;
            var stamp = DateTime.UtcNow.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);
            var reference = $"refs/turns/{stamp}-{seq:D4}-base";
            var update = await GitAsync(ct, "update-ref", reference, commit).ConfigureAwait(false);
            if (update.Code != 0)
                return TurnBaseline.Skipped(turnId, "update-ref 失败：" + FirstLine(update.Err));

            // HEAD 停在 base：end 的 status 只报本轮改动。
            await GitAsync(ct, "update-ref", "--no-deref", "HEAD", commit).ConfigureAwait(false);
            WriteState(next with { LastCommit = commit, LastTree = tree, Sequence = seq, LastTurnId = turnId });
            if (skippedNow > 0) _log($"回合快照跳过 {skippedNow} 个二进制 / 超大文件");
            return new TurnBaseline(true, turnId, commit, reference, stamp, seq, tree, "");
        }
        catch (Exception ex)
        {
            return TurnBaseline.Skipped(turnId, ex.Message);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// 回合完成：以发送时的 base 为起点拍 end，写 <c>refs/turns/&lt;utc&gt;-&lt;seq&gt;-end</c>。
    /// 与 base 相同则不产生新提交，end ref 直接指向 base；base 拿不到时回退到上一轮 end 并标记。
    /// </summary>
    public async Task<TurnSnapshotResult> EndTurnAsync(string message, string turnId, string model,
        TurnBaseline? baseline, Func<bool>? stillCurrent = null, CancellationToken ct = default)
    {
        if (Paused) return TurnSnapshotResult.Skipped("回合快照已暂停");
        if (!await IsGitWorkspaceAsync(ct).ConfigureAwait(false))
            return TurnSnapshotResult.Skipped("非 Git 工作区");

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (stillCurrent is not null && !stillCurrent())
                return TurnSnapshotResult.Skipped("下一回合已开始");

            await EnsureRepositoryAsync().ConfigureAwait(false);
            var state = ReadState();
            var baseCommit = baseline?.BaseCommit ?? "";
            var fallback = false;
            if (baseCommit.Length == 0 && state.LastCommit.Length > 0)
            {
                baseCommit = state.LastCommit;
                fallback = true;
            }

            var status = await GitAsync(ct, "status", "--porcelain=v1", "-z", "--no-renames",
                "--untracked-files=all").ConfigureAwait(false);
            if (status.Code != 0)
                return TurnSnapshotResult.Skipped("status 失败：" + FirstLine(status.Err));

            var (addPaths, removePaths, skipped, skippedNow) =
                await SelectTextChangesAsync(state, status.Out, ct).ConfigureAwait(false);
            var next = state with { Skipped = skipped };
            var apply = await ApplyChangesAsync(addPaths, removePaths, ct).ConfigureAwait(false);
            if (apply.Length > 0) return TurnSnapshotResult.Skipped(apply);

            var writeTree = await GitAsync(ct, "write-tree").ConfigureAwait(false);
            var tree = writeTree.Out.Trim();
            if (writeTree.Code != 0 || tree.Length == 0)
                return TurnSnapshotResult.Skipped("write-tree 失败：" + FirstLine(writeTree.Err));

            var seq = baseline?.Sequence ?? state.Sequence + 1;
            var stamp = baseline?.Stamp;
            if (string.IsNullOrEmpty(stamp))
                stamp = DateTime.UtcNow.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);
            var reference = $"refs/turns/{stamp}-{seq:D4}-end";

            var changed = baseCommit.Length == 0 ||
                          !string.Equals(tree, state.LastTree, StringComparison.Ordinal);
            string commit;
            string note;
            if (!changed)
            {
                commit = baseCommit;
                note = "本轮无改动";
            }
            else
            {
                var text = CommitMessage(message, turnId, model, "end", baseCommit);
                var run = await GitAsync(ct, "commit-tree", tree, "-m", text).ConfigureAwait(false);
                commit = run.Out.Trim();
                if (run.Code != 0 || commit.Length == 0)
                    return TurnSnapshotResult.Skipped("commit-tree 失败：" + FirstLine(run.Err));
                note = text;
            }

            var update = await GitAsync(ct, "update-ref", reference, commit).ConfigureAwait(false);
            if (update.Code != 0)
                return TurnSnapshotResult.Skipped("update-ref 失败：" + FirstLine(update.Err));
            await GitAsync(ct, "update-ref", "--no-deref", "HEAD", commit).ConfigureAwait(false);

            WriteState(next with { LastCommit = commit, LastTree = tree, Sequence = seq, LastTurnId = turnId });
            if (skippedNow > 0) _log($"回合快照跳过 {skippedNow} 个二进制 / 超大文件");
            return new TurnSnapshotResult(changed, commit, reference, tree, note)
            {
                PrevCommit = baseCommit,
                BaselineFallback = fallback,
            };
        }
        catch (Exception ex)
        {
            return TurnSnapshotResult.Skipped(ex.Message);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>把文本变更加进影子索引；成功返回空串，失败返回可读原因。</summary>
    private async Task<string> ApplyChangesAsync(List<string> addPaths, List<string> removePaths,
        CancellationToken ct)
    {
        foreach (var chunk in Chunk(addPaths, AddBatchSize))
        {
            var add = await GitAsync(ct, ["add", "--", .. chunk]).ConfigureAwait(false);
            if (add.Code != 0) return "add 失败：" + FirstLine(add.Err);
        }
        foreach (var chunk in Chunk(removePaths, AddBatchSize))
        {
            var remove = await GitAsync(ct, ["update-index", "--force-remove", "--", .. chunk])
                .ConfigureAwait(false);
            if (remove.Code != 0) return "记录删除失败：" + FirstLine(remove.Err);
        }
        return "";
    }

    /// <summary>
    /// 回合列表（新的在前）：每轮一行，base / end 按 ref 前缀配对。
    /// 只有 base 的未完成轮（发送后崩溃）不列出；它们的提交仍由 base ref 保活到过期清理。
    /// </summary>
    public async Task<IReadOnlyList<TurnRecord>> ListAsync(CancellationToken ct = default)
    {
        if (!await IsGitWorkspaceAsync(ct).ConfigureAwait(false)) return [];
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await EnsureRepositoryAsync().ConfigureAwait(false);
            var run = await GitAsync(ct, "for-each-ref", "--sort=-refname",
                "--format=%(refname)%09%(objectname)%09%(creatordate:iso8601)%09%(subject)", "refs/turns")
                .ConfigureAwait(false);
            if (run.Code != 0) return [];

            var groups = new Dictionary<string, TurnGroup>(StringComparer.Ordinal);
            foreach (var line in run.Out.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                var parts = line.Split('\t');
                if (parts.Length < 4) continue;
                var name = parts[0].Trim();
                var suffix = name.EndsWith("-base", StringComparison.Ordinal) ? "-base"
                    : name.EndsWith("-end", StringComparison.Ordinal) ? "-end" : "";
                if (suffix.Length == 0) continue;
                var key = name[..^suffix.Length];
                if (!groups.TryGetValue(key, out var group)) group = new TurnGroup(key);
                if (suffix == "-base")
                {
                    group.BaseCommit = parts[1];
                    group.BaseRef = ShortRef(name);
                }
                else
                {
                    group.EndCommit = parts[1];
                    group.EndRef = ShortRef(name);
                    group.CreatedAt = parts[2];
                    group.Subject = parts[3];
                }
                groups[key] = group;
            }

            return groups.Values
                .Where(g => g.EndCommit.Length > 0)
                .OrderByDescending(g => g.Key, StringComparer.Ordinal)
                .Select(g => new TurnRecord(g.EndRef, g.EndCommit, g.CreatedAt, g.Subject)
                {
                    BaseCommit = g.BaseCommit,
                    BaseRef = g.BaseRef,
                })
                .ToList();
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>两轮之间的 diff；<paramref name="from"/> 为空时显示该轮相对空树的全部内容。</summary>
    public async Task<string> DiffAsync(string? from, string to, CancellationToken ct = default)
    {
        if (!await IsGitWorkspaceAsync(ct).ConfigureAwait(false)) return "";
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await EnsureRepositoryAsync().ConfigureAwait(false);
            var run = string.IsNullOrEmpty(from)
                ? await GitAsync(ct, "diff-tree", "--root", "-p", "--stat", "--patch", to).ConfigureAwait(false)
                : await GitAsync(ct, "diff", "--stat", "--patch", from, to).ConfigureAwait(false);
            return run.Code == 0 ? run.Out : "diff 失败：" + FirstLine(run.Err);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// 指定提交里某文件的整文件内容（当前回合的写前基线）。<paramref name="commit"/> 为空时取最近一次提交。
    /// 工作区外路径、没有快照、文件不在快照里都返回 null。
    /// </summary>
    public async Task<string?> BaselineOfFileAsync(string absolutePath, string commit = "",
        CancellationToken ct = default)
    {
        if (!await IsGitWorkspaceAsync(ct).ConfigureAwait(false)) return null;
        if (!TryRelative(absolutePath, out var relative)) return null;

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var target = commit.Length > 0 ? commit : ReadState().LastCommit;
            if (target.Length == 0) return null;
            var size = await GitAsync(ct, "cat-file", "-s", $"{target}:{relative}").ConfigureAwait(false);
            if (size.Code != 0 || !long.TryParse(size.Out.Trim(), out var bytes) || bytes > MaxTextBytes)
                return null;
            var blob = await GitBytesAsync(ct, "cat-file", "blob", $"{target}:{relative}")
                .ConfigureAwait(false);
            return blob is null ? null : DecodeText(blob);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>供工作区运行时判断是否启用回合快照（非 Git 工作区不提供 Undo）。</summary>
    public Task<bool> CheckGitWorkspaceAsync(CancellationToken ct = default) =>
        IsGitWorkspaceAsync(ct);

    /// <summary>
    /// 两轮之间的文本变更（台账来源）。<paramref name="prev"/> 为空表示首轮基线：
    /// 没有可归属的写前状态，返回空表（否则整库都会算成新增，撤销会误删文件）。
    /// </summary>
    public async Task<IReadOnlyList<TurnChange>> ChangesAsync(string prev, string curr,
        CancellationToken ct = default)
    {
        if (!await IsGitWorkspaceAsync(ct).ConfigureAwait(false) || curr.Length == 0 || prev.Length == 0) return [];
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var run = await GitAsync(ct, "diff", "--numstat", "-z", "--no-renames", prev, curr)
                .ConfigureAwait(false);
            if (run.Code != 0) return [];

            var changes = new List<TurnChange>();
            foreach (var (added, removed, path) in ParseNumstat(run.Out))
            {
                if (added < 0 || removed < 0) continue; // 二进制（-/-）
                var existsBefore = prev.Length > 0 && await BlobExistsAsync(prev, path, ct).ConfigureAwait(false);
                var before = existsBefore ? await BlobTextAsync(prev, path, ct).ConfigureAwait(false) : "";
                var deleted = existsBefore && added == 0 && removed > 0;
                var after = deleted ? "" : await BlobTextAsync(curr, path, ct).ConfigureAwait(false);
                if (before is null || after is null) continue; // 超过 5 MB / 读不到
                var status = !existsBefore ? "A" : deleted ? "D" : "M";
                changes.Add(new TurnChange(path, status, added, removed, existsBefore, before, after));
            }
            return changes;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// 按影子快照撤销单个文件：先核对磁盘仍是本轮快照的字节（hash-object 对比 curr blob），
    /// 再把 prev blob 的原始字节写回（保留 BOM / 换行 / 编码）；本轮新增的文件删除。
    /// </summary>
    public async Task<(bool Ok, string Message)> UndoFileAsync(string prevCommit, string currCommit,
        string relativePath, bool existedBefore, CancellationToken ct = default)
    {
        if (!await IsGitWorkspaceAsync(ct).ConfigureAwait(false)) return (false, "非 Git 工作区");
        var full = SafeCombine(relativePath);
        if (full is null) return (false, "路径在工作区之外，不提供撤销");

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var diskExists = File.Exists(full);
            var currHash = await RevParseAsync($"{currCommit}:{relativePath}", ct).ConfigureAwait(false);
            if (currHash is null)
            {
                // 本轮快照里没有这个文件：磁盘上也不该有；有就是快照后的新内容。
                if (diskExists) return (false, "文件在回合快照之后被重新创建，拒绝覆盖");
            }
            else
            {
                if (!diskExists) return (false, "文件在回合快照之后被删除，拒绝凭旧内容重建");
                var diskHash = await GitAsync(ct, "hash-object", "--no-filters", "--", relativePath)
                    .ConfigureAwait(false);
                if (diskHash.Code != 0 || !string.Equals(diskHash.Out.Trim(), currHash, StringComparison.Ordinal))
                    return (false, "文件在回合快照之后被修改，拒绝覆盖");
            }

            if (!existedBefore)
            {
                if (diskExists) File.Delete(full);
                return (true, $"已撤销新增文件 {relativePath}");
            }

            var blob = await GitBytesAsync(ct, "cat-file", "blob", $"{prevCommit}:{relativePath}")
                .ConfigureAwait(false);
            if (blob is null) return (false, "写前快照不可读");

            var dir = Path.GetDirectoryName(full);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var temp = full + ".coax-undo-" + Guid.NewGuid().ToString("N")[..8];
            await File.WriteAllBytesAsync(temp, blob, ct).ConfigureAwait(false);
            File.Move(temp, full, overwrite: true);
            return (true, $"已撤销 {relativePath}");
        }
        catch (Exception ex)
        {
            return (false, "撤销失败：" + FirstLine(ex.Message));
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<bool> BlobExistsAsync(string commit, string path, CancellationToken ct)
    {
        var run = await GitAsync(ct, "cat-file", "-e", $"{commit}:{path}").ConfigureAwait(false);
        return run.Code == 0;
    }

    private async Task<string?> BlobTextAsync(string commit, string path, CancellationToken ct)
    {
        var size = await GitAsync(ct, "cat-file", "-s", $"{commit}:{path}").ConfigureAwait(false);
        if (size.Code != 0 || !long.TryParse(size.Out.Trim(), out var bytes) || bytes > MaxTextBytes) return null;
        var blob = await GitBytesAsync(ct, "cat-file", "blob", $"{commit}:{path}").ConfigureAwait(false);
        return blob is null ? null : DecodeText(blob);
    }

    private async Task<string?> RevParseAsync(string spec, CancellationToken ct)
    {
        var run = await GitAsync(ct, "rev-parse", "--verify", "--quiet", spec).ConfigureAwait(false);
        return run.Code == 0 ? run.Out.Trim() : null;
    }

    /// <summary>解析 <c>git diff --numstat -z</c>：<c>added\tremoved\tpath\0</c>。</summary>
    private static List<(int Added, int Removed, string Path)> ParseNumstat(string output)
    {
        var list = new List<(int, int, string)>();
        foreach (var item in output.Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            var first = item.IndexOf('\t');
            var second = first < 0 ? -1 : item.IndexOf('\t', first + 1);
            if (first <= 0 || second <= 0) continue;
            var added = int.TryParse(item.AsSpan(0, first), out var a) ? a : -1;
            var removed = int.TryParse(item.AsSpan(first + 1, second - first - 1), out var r) ? r : -1;
            var path = item[(second + 1)..];
            if (path.Length > 0) list.Add((added, removed, path));
        }
        return list;
    }

    /// <summary>
    /// 回到 <paramref name="commit"/> 的工作区状态。守卫只核对快照跟踪过的路径：
    /// 已跟踪文件比对 HEAD（工作区 + 索引），未跟踪文件排除跳过的二进制 / 超大文件；
    /// 恢复后索引、HEAD 与 state 一起回到目标回合，下一轮从恢复点继续做增量。
    /// </summary>
    public async Task<(bool Ok, string Message)> RestoreAsync(string commit, CancellationToken ct = default)
    {
        if (!await IsGitWorkspaceAsync(ct).ConfigureAwait(false)) return (false, "非 Git 工作区");
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await EnsureRepositoryAsync().ConfigureAwait(false);
            var state = ReadState();
            var conflict = await FindRestoreConflictAsync(state, ct).ConfigureAwait(false);
            if (conflict is not null) return (false, "磁盘内容已不是最近一轮快照，拒绝覆盖：" + conflict);

            var tree = await GitAsync(ct, "ls-tree", "-r", "-z", "--name-only", commit).ConfigureAwait(false);
            if (tree.Code != 0) return (false, "读取快照文件列表失败：" + FirstLine(tree.Err));
            var paths = tree.Out.Split('\0', StringSplitOptions.RemoveEmptyEntries);

            foreach (var path in paths)
            {
                var full = SafeCombine(path);
                if (full is null) continue;
                var blob = await GitBytesAsync(ct, "cat-file", "blob", $"{commit}:{path}").ConfigureAwait(false);
                if (blob is null) continue;
                var dir = Path.GetDirectoryName(full);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                await File.WriteAllBytesAsync(full, blob, ct).ConfigureAwait(false);
            }

            // 当前快照里有、目标快照里没有的文件删除（只删影子仓库跟踪过的路径）。
            if (state.LastTree.Length > 0)
            {
                var current = await GitAsync(ct, "ls-tree", "-r", "-z", "--name-only", state.LastTree)
                    .ConfigureAwait(false);
                if (current.Code == 0)
                {
                    var keep = new HashSet<string>(paths, StringComparer.OrdinalIgnoreCase);
                    foreach (var path in current.Out.Split('\0', StringSplitOptions.RemoveEmptyEntries))
                    {
                        if (keep.Contains(path)) continue;
                        var full = SafeCombine(path);
                        if (full is not null && File.Exists(full)) File.Delete(full);
                    }
                }
            }

            // 索引直接对齐目标 tree：不再 add -A，避免把快照本来跳过的二进制重新加进来。
            var readTree = await GitAsync(ct, "read-tree", commit).ConfigureAwait(false);
            if (readTree.Code != 0)
                return (false, "对齐索引失败：" + FirstLine(readTree.Err));
            await GitAsync(ct, "update-ref", "--no-deref", "HEAD", commit).ConfigureAwait(false);
            var targetTree = await GitAsync(ct, "rev-parse", $"{commit}^{{tree}}").ConfigureAwait(false);
            var nextTree = targetTree.Code == 0 && targetTree.Out.Trim().Length > 0
                ? targetTree.Out.Trim()
                : state.LastTree;
            WriteState(state with { LastCommit = commit, LastTree = nextTree });
            return (true, $"已恢复到 {commit[..Math.Min(12, commit.Length)]}（{paths.Length} 个文件）");
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// 恢复守卫：已跟踪文件用 <c>diff --quiet HEAD</c> 比对工作区与索引；
    /// 未跟踪文件排除 <c>state.Skipped</c> 与按现行规则判为二进制 / 超 5 MB 的路径后仍非空即冲突。
    /// </summary>
    private async Task<string?> FindRestoreConflictAsync(TurnState state, CancellationToken ct)
    {
        if (state.LastCommit.Length == 0) return null;

        var workTree = await GitAsync(ct, "diff", "--quiet", "HEAD", "--").ConfigureAwait(false);
        if (workTree.Code == 1)
            return await FirstZPathAsync(ct, "diff", "--name-only", "-z", "HEAD", "--").ConfigureAwait(false)
                   ?? "(已跟踪文件)";
        if (workTree.Code != 0) return "核对工作区失败：" + FirstLine(workTree.Err);

        var index = await GitAsync(ct, "diff", "--cached", "--quiet", "HEAD", "--").ConfigureAwait(false);
        if (index.Code == 1)
            return await FirstZPathAsync(ct, "diff", "--cached", "--name-only", "-z", "HEAD", "--")
                       .ConfigureAwait(false) ?? "(索引)";
        if (index.Code != 0) return "核对索引失败：" + FirstLine(index.Err);

        var others = await GitAsync(ct, "ls-files", "--others", "--exclude-standard", "-z")
            .ConfigureAwait(false);
        if (others.Code != 0) return "核对未跟踪文件失败：" + FirstLine(others.Err);
        foreach (var path in others.Out.Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            if (state.Skipped.ContainsKey(path)) continue;
            var full = SafeCombine(path);
            if (full is null || !File.Exists(full)) continue;
            var info = new FileInfo(full);
            if (info.Length > MaxTextBytes || !IsTextFile(full, info.Length)) continue;
            return path;
        }
        return null;
    }

    private async Task<string?> FirstZPathAsync(CancellationToken ct, params string[] args)
    {
        var run = await GitAsync(ct, args).ConfigureAwait(false);
        if (run.Code != 0) return null;
        return run.Out.Split('\0', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
    }

    /// <summary>删除超过保留期的 ref，再清 reflog 与不可达对象。</summary>
    public async Task CleanupAsync(CancellationToken ct = default)
    {
        if (!await IsGitWorkspaceAsync(ct).ConfigureAwait(false)) return;
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await EnsureRepositoryAsync().ConfigureAwait(false);
            var list = await GitAsync(ct, "for-each-ref", "--format=%(refname)", "refs/turns")
                .ConfigureAwait(false);
            if (list.Code != 0) return;
            var cutoff = DateTime.UtcNow.AddHours(-RetentionHours);
            foreach (var reference in list.Out.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                var name = reference.Trim();
                if (!TryParseStamp(name, out var stamp) || stamp >= cutoff) continue;
                var delete = await GitAsync(ct, "update-ref", "-d", name).ConfigureAwait(false);
                if (delete.Code == 0) _log($"回合快照过期删除：{name}");
            }
            await ParkHeadAsync(ct).ConfigureAwait(false);
            await GitAsync(ct, "reflog", "expire", "--expire=now", "--all").ConfigureAwait(false);
            await GitAsync(ct, "gc", "--prune=now", "--quiet").ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>清空全部回合记录（删掉整个 turn-history\&lt;hash&gt; 目录，删除前走安全校验）。</summary>
    public async Task ClearAsync(CancellationToken ct = default)
    {
        if (!await IsGitWorkspaceAsync(ct).ConfigureAwait(false)) return;
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (Directory.Exists(_gitDir))
            {
                var list = await GitAsync(ct, "for-each-ref", "--format=%(refname)", "refs/turns")
                    .ConfigureAwait(false);
                if (list.Code == 0)
                {
                    foreach (var reference in list.Out.Split('\n', StringSplitOptions.RemoveEmptyEntries))
                        await GitAsync(ct, "update-ref", "-d", reference.Trim()).ConfigureAwait(false);
                }
                await GitAsync(ct, "reflog", "expire", "--expire=now", "--all").ConfigureAwait(false);
                await GitAsync(ct, "gc", "--prune=now", "--quiet").ConfigureAwait(false);
            }
            DeleteRoot();
        }
        finally
        {
            _gate.Release();
        }
    }

    // ── 仓库与状态 ──

    /// <summary>cwd 必须在 Git 工作树里；非 Git 工作区不建目录、不开影子仓库。</summary>
    private async Task<bool> IsGitWorkspaceAsync(CancellationToken ct)
    {
        if (_gitWorkspace is { } cached) return cached;
        var run = await RunProcessAsync(["rev-parse", "--is-inside-work-tree"], withIndex: false, ct)
            .ConfigureAwait(false);
        _gitWorkspace = run.Code == 0 && string.Equals(run.Out.Trim(), "true", StringComparison.Ordinal);
        return _gitWorkspace.Value;
    }

    private async Task EnsureRepositoryAsync()
    {
        if (!Directory.Exists(_gitDir))
        {
            Directory.CreateDirectory(_root);
            var init = await RunProcessAsync(["init", "--bare", "--quiet", _gitDir], withIndex: false,
                ct: CancellationToken.None).ConfigureAwait(false);
            if (init.Code != 0) throw new InvalidOperationException("init 失败：" + FirstLine(init.Err));
            Directory.CreateDirectory(Path.Combine(_gitDir, "info"));
            await File.WriteAllTextAsync(Path.Combine(_gitDir, "info", "exclude"), DefaultExcludes)
                .ConfigureAwait(false);
        }
    }

    /// <summary>
    /// 从 porcelain 状态里挑出可记录的文本变更：删除项查上一轮 blob 是否文本，
    /// 新增 / 修改项按扩展名预筛 + 前 8 KB NUL 嗅探；二进制与超过 5 MB 的文件跳过并记入缓存。
    /// </summary>
    private async Task<(List<string> Add, List<string> Remove, Dictionary<string, SkippedFile> Skipped, int SkippedNow)>
        SelectTextChangesAsync(TurnState state, string status, CancellationToken ct)
    {
        var add = new List<string>();
        var remove = new List<string>();
        var skipped = new Dictionary<string, SkippedFile>(state.Skipped, StringComparer.OrdinalIgnoreCase);
        var skippedNow = 0;

        foreach (var (code, path) in ParseStatus(status))
        {
            if (code.Contains('D'))
            {
                if (await PrevBlobIsTextAsync(state.LastCommit, path, ct).ConfigureAwait(false))
                    remove.Add(path);
                else skippedNow++;
                continue;
            }

            var full = SafeCombine(path);
            if (full is null || !File.Exists(full))
            {
                skippedNow++;
                continue;
            }

            var info = new FileInfo(full);
            if (info.Length > MaxTextBytes)
            {
                skippedNow++;
                continue;
            }
            // 上次已判定为非文本且 size + mtime 未变：不再重复读盘嗅探。
            if (skipped.TryGetValue(path, out var cached) && cached.Size == info.Length &&
                cached.Mtime == info.LastWriteTimeUtc.Ticks)
            {
                skippedNow++;
                continue;
            }
            if (!IsTextFile(full, info.Length))
            {
                skipped[path] = new SkippedFile(info.Length, info.LastWriteTimeUtc.Ticks);
                skippedNow++;
                continue;
            }
            skipped.Remove(path);
            add.Add(path);
        }

        return (add, remove, skipped, skippedNow);
    }

    private async Task<bool> PrevBlobIsTextAsync(string commit, string path, CancellationToken ct)
    {
        // 上一轮没有该文件（或还没有任何提交）：删除项不在记录范围内。
        if (commit.Length == 0) return false;
        var size = await GitAsync(ct, "cat-file", "-s", $"{commit}:{path}").ConfigureAwait(false);
        if (size.Code != 0 || !long.TryParse(size.Out.Trim(), out var bytes) || bytes > MaxTextBytes)
            return false;
        var blob = await GitBytesAsync(ct, "cat-file", "blob", $"{commit}:{path}").ConfigureAwait(false);
        return blob is not null && !LooksBinary(blob);
    }

    private static bool IsTextFile(string full, long length)
    {
        if (BinaryExtensions.Contains(Path.GetExtension(full))) return false;
        try
        {
            using var stream = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var buffer = new byte[(int)Math.Min(SniffBytes, Math.Max(length, 1))];
            var read = stream.Read(buffer, 0, buffer.Length);
            return read == 0 || !LooksBinary(buffer.AsSpan(0, read));
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static bool LooksBinary(ReadOnlySpan<byte> bytes) => bytes.Contains((byte)0);

    /// <summary>修改的文本路径按批传给 git，避免一次塞满命令行。</summary>
    private static IEnumerable<string[]> Chunk(List<string> paths, int size)
    {
        for (var i = 0; i < paths.Count; i += size)
        {
            var take = Math.Min(size, paths.Count - i);
            yield return paths.GetRange(i, take).ToArray();
        }
    }

    private static List<(string Code, string Path)> ParseStatus(string output)
    {
        var list = new List<(string, string)>();
        // -z：每条记录是 `XY <path>\0`（无重命名），路径里的空格不转义。
        foreach (var record in output.Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            if (record.Length < 4) continue;
            var path = record[3..];
            if (path.Length == 0) continue;
            list.Add((record[..2], path));
        }
        return list;
    }

    /// <summary>把 HEAD 移到剩余最新一条记录；一条不剩时回到 unborn 分支，旧提交才能被 gc 回收。</summary>
    private async Task ParkHeadAsync(CancellationToken ct)
    {
        var remaining = await GitAsync(ct, "for-each-ref", "--sort=-refname",
            "--format=%(objectname)", "refs/turns").ConfigureAwait(false);
        var latest = remaining.Out.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(x => x.Trim())
            .FirstOrDefault(x => x.Length > 0);
        if (latest is not null)
            await GitAsync(ct, "update-ref", "--no-deref", "HEAD", latest).ConfigureAwait(false);
        else
            await GitAsync(ct, "symbolic-ref", "HEAD", "refs/heads/coax-empty").ConfigureAwait(false);
    }

    private void DeleteRoot()
    {
        var baseDir = Path.GetFullPath(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Coax", "turn-history"));
        var full = Path.GetFullPath(_root).TrimEnd(Path.DirectorySeparatorChar);
        var baseFull = baseDir.TrimEnd(Path.DirectorySeparatorChar);
        if (!full.StartsWith(baseFull + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
        {
            _log($"回合快照清除跳过（目录不在受管根下）：{full}");
            return;
        }
        if (!Directory.Exists(full)) return;
        try
        {
            Directory.Delete(full, recursive: true);
            _log($"已清除回合快照：{full}");
        }
        catch (Exception ex)
        {
            _log($"回合快照清除失败：{ex.Message}");
        }
    }

    private TurnState ReadState()
    {
        try
        {
            if (!File.Exists(_statePath))
                return new TurnState(_cwd, "", "", 0, new(StringComparer.OrdinalIgnoreCase), "");
            if (JsonNode.Parse(File.ReadAllText(_statePath)) is not JsonObject json)
                return new TurnState(_cwd, "", "", 0, new(StringComparer.OrdinalIgnoreCase), "");
            var skipped = new Dictionary<string, SkippedFile>(StringComparer.OrdinalIgnoreCase);
            if (json["skipped"] is JsonObject map)
            {
                foreach (var (key, node) in map)
                {
                    if (node is not JsonObject item) continue;
                    skipped[key] = new SkippedFile(
                        item["size"]?.GetValue<long>() ?? 0,
                        item["mtime"]?.GetValue<long>() ?? 0);
                }
            }
            return new TurnState(
                json["workspace"]?.GetValue<string>() ?? _cwd,
                json["lastCommit"]?.GetValue<string>() ?? "",
                json["lastTree"]?.GetValue<string>() ?? "",
                json["sequence"]?.GetValue<int>() ?? 0,
                skipped,
                json["lastTurnId"]?.GetValue<string>() ?? "");
        }
        catch (Exception)
        {
            return new TurnState(_cwd, "", "", 0, new(StringComparer.OrdinalIgnoreCase), "");
        }
    }

    private void WriteState(TurnState state)
    {
        try
        {
            Directory.CreateDirectory(_root);
            var skipped = new JsonObject();
            foreach (var (path, file) in state.Skipped)
            {
                skipped[path] = new JsonObject
                {
                    ["size"] = file.Size,
                    ["mtime"] = file.Mtime,
                };
            }
            var json = new JsonObject
            {
                ["workspace"] = state.Workspace,
                ["lastCommit"] = state.LastCommit,
                ["lastTree"] = state.LastTree,
                ["sequence"] = state.Sequence,
                ["lastTurnId"] = state.LastTurnId,
                ["updatedAt"] = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture),
                ["skipped"] = skipped,
            };
            File.WriteAllText(_statePath, json.ToJsonString());
        }
        catch (Exception ex)
        {
            _log($"回合快照状态写入失败：{ex.Message}");
        }
    }

    // ── git 子进程 ──

    private Task<GitRun> GitAsync(CancellationToken ct, params string[] args) =>
        RunProcessAsync(
            ["--git-dir=" + _gitDir, "--work-tree=" + _cwd, "-c", "core.autocrlf=false",
                "-c", "core.fileMode=false", .. args],
            withIndex: true, ct: ct);

    private async Task<byte[]?> GitBytesAsync(CancellationToken ct, params string[] args)
    {
        var info = CreateInfo(
            ["--git-dir=" + _gitDir, "-c", "core.autocrlf=false", "-c", "core.fileMode=false", .. args],
            withIndex: false);
        using var process = new Process { StartInfo = info };
        if (!process.Start()) return null;
        await using var stdout = new MemoryStream();
        var copy = process.StandardOutput.BaseStream.CopyToAsync(stdout, ct);
        var err = process.StandardError.ReadToEndAsync(ct);
        await Task.WhenAll(copy, err, process.WaitForExitAsync(ct)).ConfigureAwait(false);
        if (process.ExitCode != 0) return null;
        return stdout.ToArray();
    }

    private async Task<GitRun> RunProcessAsync(string[] args, bool withIndex, CancellationToken ct)
    {
        var info = CreateInfo(args, withIndex);
        try
        {
            using var process = new Process { StartInfo = info };
            if (!process.Start()) return new GitRun(-1, "", "进程未启动");
            var stdout = process.StandardOutput.ReadToEndAsync(ct);
            var stderr = process.StandardError.ReadToEndAsync(ct);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(GitTimeoutMs);
            try
            {
                await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                try { process.Kill(entireProcessTree: true); } catch (Exception) { /* 已退出 */ }
                return new GitRun(-1, "", "git 超时");
            }
            return new GitRun(process.ExitCode, await stdout.ConfigureAwait(false),
                await stderr.ConfigureAwait(false));
        }
        catch (Exception ex)
        {
            return new GitRun(-1, "", ex.Message);
        }
    }

    private ProcessStartInfo CreateInfo(string[] args, bool withIndex)
    {
        var info = new ProcessStartInfo("git")
        {
            WorkingDirectory = _cwd,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var arg in args) info.ArgumentList.Add(arg);
        // GIT_INDEX_FILE 只注入子进程：不能改进程全局环境，否则真实仓库的 status 会误用影子索引。
        if (withIndex) info.Environment["GIT_INDEX_FILE"] = _gitIndex;
        info.Environment["GIT_AUTHOR_NAME"] = "Coax Turn History";
        info.Environment["GIT_AUTHOR_EMAIL"] = "turn-history@coax.local";
        info.Environment["GIT_COMMITTER_NAME"] = "Coax Turn History";
        info.Environment["GIT_COMMITTER_EMAIL"] = "turn-history@coax.local";
        // 明确关闭全局配置里的换行 / 行尾转换，保存磁盘字节原样。
        info.Environment["GIT_CONFIG_NOSYSTEM"] = "1";
        return info;
    }

    // ── 工具方法 ──

    /// <summary>快照文本按原始字节解码；BOM 保留在字符串里，写回时由字节路径保证逐字节一致。</summary>
    private static string DecodeText(byte[] bytes) =>
        new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: false).GetString(bytes);

    private static string CommitMessage(string message, string turnId, string model, string kind, string baseCommit)
    {
        var first = (message ?? "").Replace('\r', ' ').Split('\n')[0].Trim();
        if (first.Length > 120) first = first[..120] + "…";
        if (first.Length == 0) first = "(无输入文本)";
        var time = DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm:ss'Z'", CultureInfo.InvariantCulture);
        var meta = string.IsNullOrWhiteSpace(model) ? turnId : $"{turnId} · {model}";
        var trailer = $"\n\nCoax-Turn: {turnId}\nCoax-Kind: {kind}";
        if (kind == "end" && baseCommit.Length > 0) trailer += $"\nCoax-Base: {baseCommit}";
        return $"{first}\n\n回合：{meta}\n时间：{time}" + trailer;
    }

    /// <summary>refs/turns/... 去掉 refs/ 前缀，供列表显示。</summary>
    private static string ShortRef(string reference) =>
        reference.StartsWith("refs/", StringComparison.Ordinal) ? reference["refs/".Length..] : reference;

    /// <summary>绝对路径转影子仓库内的相对路径；工作区外返回 false。</summary>
    private bool TryRelative(string absolutePath, out string relative)
    {
        relative = "";
        try
        {
            var full = Path.GetFullPath(absolutePath);
            var root = _cwd.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase)) return false;
            relative = Path.GetRelativePath(_cwd, full).Replace('\\', '/');
            return !relative.StartsWith("..", StringComparison.Ordinal);
        }
        catch (Exception)
        {
            return false;
        }
    }

    private string? SafeCombine(string relative)
    {
        try
        {
            var full = Path.GetFullPath(Path.Combine(_cwd, relative));
            var root = _cwd.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            return full.StartsWith(root, StringComparison.OrdinalIgnoreCase) ? full : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static bool TryParseStamp(string reference, out DateTime stamp)
    {
        stamp = default;
        var slash = reference.LastIndexOf('/');
        if (slash < 0) return false;
        var token = reference[(slash + 1)..];
        var dash = token.IndexOf('-');
        if (dash > 0) token = token[..dash];
        return DateTime.TryParseExact(token, "yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture,
            DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out stamp);
    }

    private static string WorkspaceKey(string cwd)
    {
        var normalized = cwd.TrimEnd('\\', '/').ToLowerInvariant().Replace('\\', '/');
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(normalized));
        return Convert.ToHexString(hash)[..16].ToLowerInvariant();
    }

    private static string FirstLine(string text)
    {
        var line = text.Replace('\r', ' ').Split('\n')[0].Trim();
        return line.Length > 160 ? line[..160] + "…" : line;
    }

    /// <summary>ListAsync 的配对中间态：同一 ref 前缀下的 base / end。</summary>
    private sealed class TurnGroup(string key)
    {
        public string Key { get; } = key;
        public string BaseCommit { get; set; } = "";
        public string BaseRef { get; set; } = "";
        public string EndCommit { get; set; } = "";
        public string EndRef { get; set; } = "";
        public string CreatedAt { get; set; } = "";
        public string Subject { get; set; } = "";
    }

    private sealed record TurnState(string Workspace, string LastCommit, string LastTree, int Sequence,
        Dictionary<string, SkippedFile> Skipped, string LastTurnId);

    private readonly record struct SkippedFile(long Size, long Mtime);

    private readonly record struct GitRun(int Code, string Out, string Err);

    /// <summary>扩展名预筛：已知二进制不读盘；未知扩展名再按 NUL 嗅探兜底。</summary>
    private static readonly HashSet<string> BinaryExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".exe", ".dll", ".pdb", ".so", ".dylib", ".a", ".lib", ".obj", ".bin", ".dat",
        ".png", ".jpg", ".jpeg", ".gif", ".webp", ".ico", ".bmp", ".tif", ".tiff",
        ".pdf", ".zip", ".7z", ".rar", ".tar", ".gz", ".bz2", ".xz", ".zst",
        ".mp4", ".mov", ".avi", ".mkv", ".mp3", ".wav", ".flac", ".ogg",
        ".woff", ".woff2", ".ttf", ".otf", ".eot",
        ".onnx", ".gguf", ".pt", ".pth", ".nupkg", ".snupkg",
    };

    private const string DefaultExcludes = """
        # Coax 回合快照默认排除（不依赖工作区 .gitignore）
        .git/
        .vs/
        .idea/
        .vscode/extensions/
        bin/
        obj/
        node_modules/
        artifacts/
        dist/
        build/
        target/
        out/
        TestResults/
        coverage/
        .next/
        .nuxt/
        packages/
        __pycache__/
        .venv/
        venv/
        Library/
        Temp/
        Logs/
        Intermediate/
        Saved/
        DerivedDataCache/
        Binaries/
        Build/
        *.pdb
        *.log
        """;
}

/// <summary>一轮里某个文件的文本变化（影子快照视角）。</summary>
public sealed record TurnChange(
    string RelativePath, string Status, int Added, int Removed, bool ExistedBefore, string Before, string After);

/// <summary>回合列表的一行（ref / commit / 创建时间 / 提交说明首行）。</summary>
public sealed record TurnRecord(string Ref, string Commit, string CreatedAt, string Subject)
{
    /// <summary>本轮发送时的基线提交（diff 左栏与撤销来源）。</summary>
    public string BaseCommit { get; init; } = "";

    /// <summary>本轮基线的 ref（诊断用）。</summary>
    public string BaseRef { get; init; } = "";

    public string ShortCommit => Commit.Length > 12 ? Commit[..12] : Commit;

    public string Label => $"{CreatedAt} · {Subject}";
}
