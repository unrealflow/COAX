using System.Text;

namespace Coax.Desktop.Services;

/// <summary>
/// 一条从 OSC 133 标记解析出来的用户命令历史（P4，默认关闭）。
/// <see cref="Output"/> 为命令执行期间到达终端的文本（已按显示口径去 ANSI），受 8 KB 上限约束。
/// </summary>
public sealed record TerminalCommandRecord(string Command, int? ExitCode, string Output, bool Truncated);

/// <summary>
/// OSC 133（FinalTerm / shell integration）嗅探器：在原始 VT 流进 <c>VtScreen</c> 之前剥掉
/// 133 标记，只把普通输出喂屏，并把「命令 → 退出码 → 该命令的输出」记成结构化历史。
///
/// 标记约定（由 <see cref="ShellIntegration.Script"/> 注入的 prompt 写出）：
/// <list type="bullet">
/// <item><c>ESC ] 133 ; A BEL</c>：提示符开始，命令输入阶段。</item>
/// <item><c>ESC ] 133 ; E ; &lt;base64(command)&gt; BEL</c>：命令提交（PSReadLine 的
/// AddToHistoryHandler 在回车后、执行前写出）。它是本条命令输出窗口的起点，同时把上一条
/// 命令在 prompt 之后迟到的输出归档。</item>
/// <item><c>ESC ] 133 ; D ; &lt;exit&gt; ; &lt;base64(command)&gt; BEL</c>：命令结束。</item>
/// <item><c>ESC ] 133 ; Q ; &lt;base64(prompt)&gt; BEL</c>：提示符正文（用于从迟到文本里精确剔除）。</item>
/// <item>SOH（<c>\u0001</c>）：提示符正文结束哨兵（Terminal/PSReadLine 会重排 OSC 与正文的写出顺序，
/// 用这个不可见字符作为可靠终点）。</item>
/// </list>
/// 序列可能被 ConPTY 拆到多个数据块里，因此未完成的 OSC 尾部要留到下一块拼接。
/// </summary>
public sealed class Osc133Parser
{
    public const int MaxRecords = 200;
    public const int MaxOutputChars = 8 * 1024;

    private readonly object _gate = new();
    private readonly StringBuilder _pending = new();
    private readonly StringBuilder _output = new();
    private readonly StringBuilder _promptText = new();
    private readonly StringBuilder _late = new();
    private readonly List<TerminalCommandRecord> _records = [];
    private bool _inCommand;
    private bool _inPrompt;
    private bool _eMode;
    private string _promptBody = "";
    private string _currentCommand = "";
    private string _lastCommand = "";
    private string _submittedCommand = "";
    private string _pendingRaise = "";
    private int _commandVersion;

    /// <summary>
    /// 最近一条已提交的命令行（E 提交 / D 结束携带）。终端条目的命名用它说明「这条终端
    /// 在跑什么」，空串表示还不知道（未注入 shell 集成时永远是空串）。
    /// </summary>
    public string ForegroundCommand
    {
        get { lock (_gate) return _submittedCommand; }
    }

    /// <summary>
    /// shell 集成 nonce（R3）：设置后只接受 E/D 标记末尾回带同一个串的命令行，
    /// 防止输出里的伪造 OSC 把任意文本写进命令历史。null 表示不校验（旧脚本）。
    /// </summary>
    public string? Nonce { get; set; }

    /// <summary>命令变更计数（每拿到一条新命令行 +1），给调用方做变更判断。</summary>
    public int CommandVersion
    {
        get { lock (_gate) return _commandVersion; }
    }

    /// <summary>命令变更：在 <see cref="Push"/> 返回前、锁外同步触发一次。</summary>
    public event Action<string>? CommandChanged;

    /// <summary>喂一块原始 VT 文本，返回应当继续送进屏幕缓冲的文本（已去掉 OSC 133 序列）。</summary>
    public string Push(string chunk)
    {
        if (chunk.Length == 0) return "";
        string result;
        string changed;
        lock (_gate)
        {
            var s = _pending.Length == 0 ? chunk : _pending.ToString() + chunk;
            _pending.Clear();
            var feed = new StringBuilder(s.Length);
            var i = 0;
            while (i < s.Length)
            {
                var c = s[i];
                if (c == '\u001b')
                {
                    if (i + 1 >= s.Length)
                    {
                        _pending.Append(s[i..]);
                        break;
                    }
                    if (s[i + 1] == ']')
                    {
                        var (end, terminator, complete) = FindOscEnd(s, i + 2);
                        if (!complete)
                        {
                            _pending.Append(s[i..]);
                            break;
                        }
                        var body = s[(i + 2)..end];
                        if (body.StartsWith("133;", StringComparison.Ordinal)) Handle(body);
                        else if (body.StartsWith("633;", StringComparison.Ordinal)) Handle633(body[4..]);
                        else feed.Append(s, i, end + terminator - i);
                        i = end + terminator;
                        continue;
                    }
                }
                if (c == '\u0001')
                {
                    // 提示符结束哨兵：不喂屏，不进入命令输出。
                    EndPrompt();
                    i++;
                    continue;
                }
                feed.Append(c);
                if (_inPrompt) _promptText.Append(c);
                else if (_inCommand) AppendOutput(c);
                else _late.Append(c);
                i++;
            }
            result = feed.ToString();
            changed = _pendingRaise;
            _pendingRaise = "";
        }
        // 事件在锁外发：订阅方可能顺手读 ForegroundCommand / Snapshot，锁内回调会自锁。
        if (changed.Length > 0) CommandChanged?.Invoke(changed);
        return result;
    }

    public IReadOnlyList<TerminalCommandRecord> Snapshot(int maxCommands)
    {
        lock (_gate)
        {
            if (_records.Count == 0) return [];
            var take = Math.Clamp(maxCommands, 1, MaxRecords);
            var skip = Math.Max(0, _records.Count - take);
            return _records.Skip(skip).ToList();
        }
    }

    public int Count
    {
        get { lock (_gate) return _records.Count; }
    }

    /// <summary>提示符已完整渲染（收到 A 后置 false，收到 SOH 哨兵后置 true）。</summary>
    public bool PromptReady { get; private set; }

    public void Clear()
    {
        lock (_gate)
        {
            _records.Clear();
            _output.Clear();
            _promptText.Clear();
            _late.Clear();
            _pending.Clear();
            _inCommand = false;
            _inPrompt = false;
            _eMode = false;
            _promptBody = "";
            _currentCommand = "";
            PromptReady = false;
            _lastCommand = "";
        }
    }

    private void Handle(string body)
    {
        var parts = body.Split(';');
        if (parts.Length < 2) return;
        switch (parts[1])
        {
            case "A":
                _inCommand = false;
                _inPrompt = true;
                _promptText.Clear();
                _promptBody = "";
                PromptReady = false;
                break;
            case "Q" when parts.Length >= 3:
                _promptBody = Decode(parts[2]);
                break;
            case "B":
                _inCommand = true;
                break;
            case "E" when parts.Length >= 3:
            {
                // PSReadLine 在回车后、执行前写 E：上一条命令的迟到输出到此为止，
                // 本条命令的输出从 E 之后开始。顺带清掉提示符正文与命令行回显。
                if (!NonceOk(parts, 3)) break;
                var command = Decode(parts[2]);
                if (command.Length == 0) break; // 空回车没有历史记录，不新开输出窗口
                FlushLate(command);
                _currentCommand = command;
                SubmitCommand(command);
                _eMode = true;
                _inCommand = true;
                _inPrompt = false;
                _output.Clear();
                break;
            }
            case "D":
            {
                if (!NonceOk(parts, 4)) break;
                int? exit = parts.Length >= 3 && int.TryParse(parts[2], out var code) ? code : null;
                if (parts.Length >= 4 && parts[3].Length > 0)
                {
                    _lastCommand = Decode(parts[3]);
                    SubmitCommand(_lastCommand);
                }
                if (_eMode && _currentCommand.Length > 0)
                {
                    // E→D 之间只剩命令自己的输出（回显在 E 之前，提示符在 D 之后）。
                    var text = Clean(_output.ToString());
                    var truncated = text.Length > MaxOutputChars;
                    if (truncated) text = text[^MaxOutputChars..];
                    AddRecord(_currentCommand, exit, text.Trim('\n'), truncated);
                }
                else
                {
                    // 没有 E 的旧脚本：A 之后的文本都算本条输出，按首行提示符/回显裁掉。
                    var raw = Clean(_promptText.ToString() + _late.ToString());
                    var nl = raw.IndexOf('\n');
                    var text = nl >= 0 ? raw[(nl + 1)..] : "";
                    var truncated = text.Length > MaxOutputChars;
                    if (truncated) text = text[^MaxOutputChars..];
                    AddRecord(_lastCommand, exit, text.Trim('\n'), truncated);
                }
                _promptText.Clear();
                _late.Clear();
                _promptBody = "";
                _currentCommand = "";
                _eMode = false;
                _inCommand = false;
                _inPrompt = false;
                _output.Clear();
                break;
            }
        }
    }

    /// <summary>
    /// OSC 633（VS Code shell integration）：A/B/C/D/E 与 133 同义，多一个可选的 nonce 字段；
    /// <c>P</c> 属性（Cwd / IsWindows 等）只做剥离，不进屏幕与非 633 文本。
    /// </summary>
    private void Handle633(string body)
    {
        var parts = body.Split(';');
        if (parts.Length == 0) return;
        switch (parts[0])
        {
            case "A":
            case "B":
            case "C":
                // 提示符边界不带命令文本，不参与 nonce 校验（VS Code 自带的 633 脚本没有我们的 nonce）。
                Handle("133;" + (parts[0] == "C" ? "B" : parts[0]));
                break;
            case "E" when parts.Length >= 2:
                if (!NonceOk(parts, 2)) return;
                Handle("133;E;" + parts[1] + (Nonce is null ? "" : ";" + Nonce));
                break;
            case "D" when parts.Length >= 2:
                if (!NonceOk(parts, 2)) return;
                // 133 的 D 字段是 exit;command;nonce；633 的 D 不带命令行，用空命令位占住 index 3。
                Handle("133;D;" + parts[1] + ";;" + (Nonce ?? ""));
                break;
            // P（属性）、Cwd 及其它扩展：剥离即可。
        }
    }

    /// <summary>nonce 未设置时恒真；设置后比较指定下标。</summary>
    private bool NonceOk(string[] parts, int index) =>
        Nonce is null || (parts.Length > index && string.Equals(parts[index], Nonce, StringComparison.Ordinal));

    /// <summary>记录「当前前台命令行」（E 提交 / D 结束），供终端条目命名。</summary>
    private void SubmitCommand(string command)
    {
        var text = command.Trim();
        if (text.Length == 0 || string.Equals(text, _submittedCommand, StringComparison.Ordinal)) return;
        _submittedCommand = text;
        _commandVersion++;
        _pendingRaise = text;
    }

    private void AddRecord(string command, int? exit, string text, bool truncated)
    {
        _records.Add(new TerminalCommandRecord(command.Trim(), exit, text, truncated));
        RecordVersion++;
        if (_records.Count > MaxRecords) _records.RemoveAt(0);
        _lastCommand = "";
    }

    /// <summary>命令记录版本：每追加一条 +1。渲染侧据此判断「是否有新命令结束」，不复制记录。</summary>
    public int RecordVersion { get; private set; }

    /// <summary>
    /// 提示符正文结束（SOH 哨兵）：只翻转状态，不结束记录。
    /// 迟到输出可能在正文之前或之后到达，统一留到下一条 E（或 D）再归并。
    /// </summary>
    private void EndPrompt()
    {
        _inPrompt = false;
        PromptReady = true;
        // 提示符已完整渲染：把「提示符正文 + 迟到输出」当场归并到上一条记录。
        // 命令输出可能晚于 D 到达（PowerShell 的管道输出由宿主缓冲写盘），此前只能等下一次 E
        // 才归并；用户若停在这条提示符上不再输入，最后一条命令的输出就永远记不上。
        // 到这里 Q 已给出提示符正文、SOH 也已确认正文结束，剩余文本就是上一条命令的真实输出。
        FlushLate(null);
    }

    /// <summary>
    /// 把「提示符正文 + 提示符结束后的文本」归并到上一条记录：
    /// 去掉 Q 携带的提示符正文与下一条命令的回显，剩余部分就是上一条命令的迟到输出。
    /// </summary>
    private void FlushLate(string? echoCommand)
    {
        if (_promptText.Length == 0 && _late.Length == 0)
        {
            _promptBody = "";
            return;
        }
        var body = _promptBody;
        var text = Clean(_promptText.ToString() + _late.ToString());
        _promptText.Clear();
        _late.Clear();
        _promptBody = "";
        if (body.Length > 0) text = text.Replace(body, "", StringComparison.Ordinal);
        if (!string.IsNullOrEmpty(echoCommand)) text = text.Replace(echoCommand, "", StringComparison.Ordinal);
        text = text.Trim('\n', '\r', ' ');
        if (text.Length == 0 || _records.Count == 0) return;

        var last = _records[^1];
        var combined = last.Output + text;
        var truncated = last.Truncated || combined.Length > MaxOutputChars;
        if (combined.Length > MaxOutputChars) combined = combined[^MaxOutputChars..];
        _records[^1] = last with { Output = combined.Trim('\n'), Truncated = truncated };
    }

    private static string Clean(string raw) =>
        ChatACP.WorkerServer.Core.Text.AnsiText.Strip(raw).Replace("\r", "");

    private void AppendOutput(char c)
    {
        if (_output.Length >= MaxOutputChars * 2) return;
        _output.Append(c);
    }

    private static string Decode(string base64)
    {
        try { return Encoding.UTF8.GetString(Convert.FromBase64String(base64)); }
        catch (FormatException) { return ""; }
    }

    /// <summary>找 OSC 终止符：BEL（1 字节）或 ST <c>ESC \</c>（2 字节）。</summary>
    private static (int End, int Terminator, bool Complete) FindOscEnd(string s, int start)
    {
        for (var i = start; i < s.Length; i++)
        {
            if (s[i] == '\a') return (i, 1, true);
            if (s[i] == '\u001b')
            {
                if (i + 1 >= s.Length) return (0, 0, false);
                if (s[i + 1] == '\\') return (i, 2, true);
            }
        }
        return (0, 0, false);
    }
}

/// <summary>
/// PowerShell shell 集成（P4）：用 <c>-EncodedCommand</c> 在交互式会话启动时注入包装过的
/// <c>prompt</c> 与 PSReadLine 的 <c>AddToHistoryHandler</c>，在命令提交时写 E、结束时写 D。
/// 保留用户原有 prompt 与 history handler；退出码以 <c>$?</c> 定成败（cmdlet 与原生命令通用），
/// 只有失败时才用 <c>$LASTEXITCODE</c> 细化原生命令的失败码 —— 直接优先 <c>$LASTEXITCODE</c>
/// 会把「上一条原生命令失败 + 本条 cmdlet 成功」误报成失败。
/// </summary>
public static class ShellIntegration
{
    public const string Script = """
        $global:__coaxHistoryId = (Get-History -Count 1 -ErrorAction SilentlyContinue).Id
        $global:__coaxPrompt = $function:prompt
        # nonce（R3）：宿主随机串；E/D 标记必须回带，输出里的伪造标记会被解析侧丢弃。
        $global:__coaxNonce = $env:COAX_TERM_NONCE
        $global:__coaxSuffix = if ($global:__coaxNonce) { ";" + $global:__coaxNonce } else { "" }
        # 命令提交标记（E）：PSReadLine 在回车后、执行前调 AddToHistoryHandler；
        # 用它划出「上一条命令的迟到输出」与「本条命令输出」的边界。
        $global:__coaxHistoryHandler = $null
        try { $global:__coaxHistoryHandler = (Get-PSReadLineOption).AddToHistoryHandler } catch { }
        try {
            Set-PSReadLineOption -AddToHistoryHandler {
                param($line)
                $keep = $true
                try { if ($global:__coaxHistoryHandler) { $keep = & $global:__coaxHistoryHandler $line } } catch { }
                try {
                    $b = [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes([string]$line))
                    # C 是命令开始（控件用 A/B/C/D 推 ShellState，C 缺了永远停在 Prompt）；
                    # E 是 Coax 自己的历史边界，带 nonce。
                    [Console]::Out.Write("$([char]27)]133;C$([char]7)$([char]27)]133;E;$b$($global:__coaxSuffix)$([char]7)")
                    [Console]::Out.Flush()
                } catch { }
                return $keep
            }
        } catch { }
        function global:prompt {
            $ok = $?
            $last = $global:LASTEXITCODE
            # 命令的管道输出由宿主写缓冲持有，marker 走 prompt 返回值；先把未落盘的输出刷出去，
            # 否则 D 会跑在本条命令输出的前面（实测 Write-Output 的输出晚于 D 到达）。
            try { [Console]::Out.Flush(); [Console]::Error.Flush() } catch { }
            $exit = if ($ok) { 0 } elseif ($last -is [int] -and $last -ne 0) { $last } else { 1 }
            $mark = "$([char]27)]133;A$([char]7)"
            $hist = Get-History -Count 1 -ErrorAction SilentlyContinue
            if ($hist -and $hist.Id -ne $global:__coaxHistoryId -and $hist.CommandLine -notlike '*__coaxPrompt*') {
                $global:__coaxHistoryId = $hist.Id
                $b64 = [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes([string]$hist.CommandLine))
                $mark = "$([char]27)]133;D;$exit;$b64$($global:__coaxSuffix)$([char]7)$mark"
            }
            $body = [string]$(if ($global:__coaxPrompt) { & $global:__coaxPrompt }
                    else { "PS $($executionContext.SessionState.Path.CurrentLocation)> " })
            # Q 携带提示符正文的 base64：PowerShell 有时把上一条命令的输出排到 prompt 之后，
            # 解析侧用 Q 精确切掉提示符，再把迟到输出补回上一条记录。
            $q = [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes($body))
            # 标记必须作为 prompt 返回值的一部分写出：直接写 Console / Host.UI 会与
            # PowerShell 的输出缓冲抢顺序（实测 D 会跑到命令输出前面），拼进返回值才严格有序。
            # 末尾的 SOH 是「提示符已完整渲染」的哨兵：Q/正文的实际写出顺序不稳定，
            # 解析侧用这个不可见字符作为 prompt 结束点。
            "$mark$body$([char]27)]133;Q;$q$([char]7)$([char]1)"
        }
        """;
}
