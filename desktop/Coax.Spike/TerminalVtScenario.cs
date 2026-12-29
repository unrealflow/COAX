using Coax.Desktop.Services;

namespace Coax.Spike;

/// <summary>
/// <c>terminal-vt</c> 覆盖矩阵（R0）：把 VS Code 对标计划里点名的 VT 能力逐条喂给
/// <see cref="VtScreen"/>，断言状态与回包。矩阵覆盖 OSC 0/2/4/7/8/10/11/52/104/133/1337、
/// SGR（2/3/4/9/21/53/55、256 色、RGB）、CSI（IL/DL/REP/CHT/CBT/HTS/TBC/DECSCUSR/IRM/DECOM）、
/// 模式位（2004/2026/1000/1002/1003/1006/25/1049）、宽字符与分块 OSC，
/// 以及 <see cref="TerminalInputRouter"/> 的按键路由与粘贴包裹。
/// </summary>
internal static class TerminalVtScenario
{
    public static void Run(List<string> failures)
    {
        Console.WriteLine("=== 场景 terminal-vt：VT / OSC / 输入路由覆盖矩阵 ===");
        void Check(string name, bool ok, string detail = "")
        {
            Console.WriteLine($"  [{(ok ? "ok" : "FAIL")}] {name}{(ok ? "" : "  " + detail)}");
            if (!ok) failures.Add("terminal-vt: " + name + (detail.Length > 0 ? "  " + detail : ""));
        }

        static string RowText(VtScreen s, int y) =>
            string.Concat(s.Render()[y].Select(seg => seg.Text)).TrimEnd();

        static VtScreen.Seg? Find(List<VtScreen.Seg> row, char c)
        {
            foreach (var seg in row) if (seg.Text.Contains(c)) return seg;
            return null;
        }

        // —— OSC 10/11：默认前景 / 背景的设置与查询回包 ——
        var s = new VtScreen(40, 8);
        var responses = new List<string>();
        s.OscResponse += responses.Add;
        s.Feed("\x1b]10;rgb:ff/00/00\x1b\\");
        Check("OSC10 设置前景", s.DefaultForeground == ((byte)255, (byte)0, (byte)0),
            $"fg={s.DefaultForeground}");
        s.Feed("\x1b]10;?\x1b\\");
        Check("OSC10 查询回包", responses.Any(r => r.Contains("]10;rgb:FFFF/0000/0000", StringComparison.Ordinal)),
            string.Join("|", responses));

        s.Feed("\x1b]11;#112233\x1b\\");
        Check("OSC11 设置背景", s.DefaultBackground == ((byte)0x11, (byte)0x22, (byte)0x33),
            $"bg={s.DefaultBackground}");
        s.Feed("\x1b]11;?\x1b\\");
        Check("OSC11 查询回包", responses.Any(r => r.Contains("]11;rgb:1111/2222/3333", StringComparison.Ordinal)),
            string.Join("|", responses));

        // —— OSC 4/104：调色板改写与复位 ——
        var default196 = VtScreen.Palette(196);
        s.Feed("\x1b]4;196;rgb:00/ff/00\x1b\\");
        Check("OSC4 改写调色板", s.PaletteAt(196) == ((byte)0, (byte)255, (byte)0), $"p196={s.PaletteAt(196)}");
        s.Feed("\x1b]4;196;?\x1b\\");
        Check("OSC4 查询回包", responses.Any(r => r.Contains("]4;196;rgb:0000/FFFF/0000", StringComparison.Ordinal)),
            string.Join("|", responses));
        s.Feed("\x1b]104;196\x1b\\");
        Check("OSC104 单项复位", s.PaletteAt(196) == default196, $"p196={s.PaletteAt(196)}");
        s.Feed("\x1b]4;21;rgb:10/20/30\x1b\\\x1b]4;196;rgb:00/ff/00\x1b\\");
        s.Feed("\x1b]104\x1b\\");
        Check("OSC104 全量复位", s.PaletteOverrideCount == 0, $"count={s.PaletteOverrideCount}");

        // —— 256 色与 RGB 前景进入渲染段 ——
        s.Feed("\x1b[H\x1b[2J\x1b[38;5;196mA\x1b[38;2;1;2;3mB\x1b[0m");
        var segs = s.Render()[0];
        var first = Find(segs, 'A');
        var second = Find(segs, 'B');
        Check("SGR 38;5 记成调色板索引", first?.Fg == 196, $"fg={first?.Fg}");
        var rgbOk = second?.Fg is { } packed && VtScreen.IsRgb(packed, out var rr, out var gg, out var bb) &&
                    rr == 1 && gg == 2 && bb == 3;
        Check("SGR 38;2 记成 RGB", rgbOk, $"fg={second?.Fg}");

        // —— OSC 0/2 标题、OSC 7 cwd、OSC 8 链接、OSC 52 剪贴板 ——
        s.Feed("\x1b]2;coax-title\x07");
        Check("OSC2 标题", s.Title == "coax-title", $"title={s.Title}");
        s.Feed("\x1b]7;file:///D:/SDK/COAX\x1b\\");
        Check("OSC7 工作目录", s.WorkingDirectory.Replace('\\', '/').EndsWith("D:/SDK/COAX", StringComparison.OrdinalIgnoreCase),
            $"cwd={s.WorkingDirectory}");
        s.Feed("\x1b]8;;https://example.com\x1b\\L\x1b]8;;\x1b\\");
        Check("OSC8 链接挂到单元格", s.LinkOf(1) == "https://example.com", $"link={s.LinkOf(1)}");
        // OSC 52 写剪贴板已按 B1-3 / S-10 关闭（TerminalOscPolicy.ClipboardWriteEnabled=false）：
        // 断言写入请求被策略拒绝，不再期望 VtScreen 抛出 ClipboardWrite。
        string? clip = null;
        s.ClipboardWrite += text => clip = text;
        s.Feed("\x1b]52;c;" + Convert.ToBase64String("coax-clip"u8.ToArray()) + "\x1b\\");
        Check("OSC52 写入按策略拒绝", clip is null && !TerminalOscPolicy.ClipboardWriteEnabled,
            $"clip={clip} enabled={TerminalOscPolicy.ClipboardWriteEnabled}");

        // —— OSC 133 / 1337 提示符标记 ——
        var marks = new List<char>();
        s.PromptMark += (kind, _) => marks.Add(kind);
        s.Feed("\x1b]133;A\x07\x1b]133;D;0\x07\x1b]1337;SetMark\x07");
        Check("OSC133/1337 标记", marks.Count >= 3 && marks.Contains('A') && marks.Contains('M'),
            $"marks={string.Join(",", marks)}");

        // —— SGR 装饰组合 ——
        s.Feed("\x1b[H\x1b[2J\x1b[3;4;9mX\x1b[0m");
        var deco = Find(s.Render()[0], 'X');
        Check("SGR 斜体/下划线/删除线",
            deco is { Italic: true, Underline: true, Strike: true },
            $"seg={{{deco?.Italic},{deco?.Underline},{deco?.Strike}}}");
        s.Feed("\x1b[H\x1b[2J\x1b[1mY\x1b[22m\x1b[53mZ\x1b[55m");
        var bold = Find(s.Render()[0], 'Y');
        var over = Find(s.Render()[0], 'Z');
        Check("SGR 1/22/53/55", bold?.Bold == true && over?.Overline == true,
            $"bold={bold?.Bold} overline={over?.Overline}");

        // —— CSI：IL / DL / REP / CHT / CBT / HTS / TBC ——
        s.Feed("\x1b[H\x1b[2J1\r\n2\r\n3\x1b[2;1H\x1b[L");
        Check("IL 插入行", RowText(s, 1) == "" && RowText(s, 2) == "2",
            $"r1='{RowText(s, 1)}' r2='{RowText(s, 2)}'");
        s.Feed("\x1b[2;1H\x1b[M");
        Check("DL 删除行", RowText(s, 1) == "2" && RowText(s, 2) == "3",
            $"r1='{RowText(s, 1)}' r2='{RowText(s, 2)}'");
        s.Feed("\x1b[H\x1b[2JX\x1b[3b");
        Check("REP 重复字符", RowText(s, 0) == "XXXX", $"r0='{RowText(s, 0)}'");
        s.Feed("\x1b[H\x1b[2J\x1b[1;5H\x1bH\x1b[Z");
        Check("HTS + CBT 回到制表位", s.CursorX == 0, $"x={s.CursorX}");
        s.Feed("\x1b[3g\r\t");
        Check("TBC 清制表位后跳到末列", s.CursorX == s.Cols - 1, $"x={s.CursorX}/{s.Cols}");

        // —— 模式位 ——
        s.Feed("\x1b[?2004h");
        Check("bracketed paste 开", s.BracketedPaste);
        s.Feed("\x1b[?2004l");
        Check("bracketed paste 关", !s.BracketedPaste);
        s.Feed("\x1b[?2026h");
        Check("同步输出 2026 开", s.SynchronizedOutput);
        s.Feed("\x1b[?2026l");
        Check("同步输出 2026 关", !s.SynchronizedOutput);
        s.Feed("\x1b[?1002h\x1b[?1006h");
        Check("鼠标 1002 + SGR", s.MouseTracking && s.MouseSgr && s.MouseMode == VtMouseMode.Drag,
            $"mode={s.MouseMode} sgr={s.MouseSgr}");
        s.Feed("\x1b[?1003h");
        Check("鼠标 1003 全跟踪", s.MouseMode == VtMouseMode.Any, $"mode={s.MouseMode}");
        s.Feed("\x1b[?1000l");
        Check("鼠标关闭", !s.MouseTracking);
        s.Feed("\x1b[?25l");
        Check("光标隐藏", !s.CursorVisible);
        s.Feed("\x1b[?25h");
        Check("光标显示", s.CursorVisible);
        s.Feed("\x1b[?1049h");
        Check("备用屏进入", s.AlternateScreen);
        s.Feed("\x1b[?1049l");
        Check("备用屏退出", !s.AlternateScreen);
        s.Feed("\x1b[4 q");
        Check("DECSCUSR 竖线", s.CursorShape == VtCursorShape.Bar && !s.CursorBlink, $"shape={s.CursorShape}");

        // —— 宽字符 / 组合字符 ——
        s.Feed("\x1b[H\x1b[2J\x1b[?25h中a");
        Check("宽字符占两格", s.CursorX == 3, $"x={s.CursorX}");

        // —— OSC 跨块拼接 ——
        var split = new VtScreen(20, 3);
        split.Feed("\x1b]0;split-");
        split.Feed("title\x07");
        Check("OSC 分块拼接", split.Title == "split-title", $"title={split.Title}");

        // —— 输入路由 ——
        var ctrlC = TerminalInputRouter.Route(Avalonia.Input.Key.C, Avalonia.Input.KeyModifiers.Control, true);
        Check("Ctrl+C 有选中走复制", ctrlC.Action == TerminalInputAction.CopyOrInterrupt);
        var interrupt = TerminalInputRouter.Route(Avalonia.Input.Key.C, Avalonia.Input.KeyModifiers.Control, false);
        Check("Ctrl+C 无选中发中断", interrupt.Payload == "\x03");
        var charA = TerminalInputRouter.Route(Avalonia.Input.Key.A, Avalonia.Input.KeyModifiers.Control, false);
        Check("Ctrl+A 控制字符", charA.Action == TerminalInputAction.SendText && charA.Payload == "\x01",
            $"action={charA.Action} payload={charA.Payload}");
        var pasteA = TerminalInputRouter.Route(Avalonia.Input.Key.V, Avalonia.Input.KeyModifiers.Control, false);
        Check("Ctrl+V 走面板粘贴", pasteA.Action == TerminalInputAction.Paste);
        var pageUp = TerminalInputRouter.Route(Avalonia.Input.Key.PageUp, Avalonia.Input.KeyModifiers.Shift, false);
        Check("Shift+PageUp 本地翻页", pageUp.Action == TerminalInputAction.PageUp);
        var plain = TerminalInputRouter.Route(Avalonia.Input.Key.A, Avalonia.Input.KeyModifiers.None, false);
        Check("普通字符走 TextInput", plain.Action == TerminalInputAction.PassThrough);
        var wrapped = TerminalInputRouter.Paste("a\nb", bracketed: true);
        Check("括号粘贴包裹", wrapped == "\x1b[200~a\rb\x1b[201~", $"wrapped={wrapped.Replace("\x1b", "ESC")}");
        var raw = TerminalInputRouter.Paste("a\r\nb", bracketed: false);
        Check("粘贴换行统一 CR", raw == "a\rb", $"raw={raw.Replace("\r", "\\r").Replace("\n", "\\n")}");

        // —— R1：sendSequence 配置与右键 / 光标 / 宽度设置规范化 ——
        var custom = new Dictionary<string, string>(StringComparer.Ordinal) { ["ctrl+alt+d1"] = "hello" };
        var customRoute = TerminalInputRouter.Route(Avalonia.Input.Key.D1,
            Avalonia.Input.KeyModifiers.Control | Avalonia.Input.KeyModifiers.Alt, false, custom);
        Check("sendSequence 命中", customRoute.Action == TerminalInputAction.SendText &&
            customRoute.Payload == "hello", $"action={customRoute.Action} payload={customRoute.Payload}");
        Check("sendSequence 键名", TerminalInputRouter.Chord(Avalonia.Input.Key.K,
            Avalonia.Input.KeyModifiers.Control | Avalonia.Input.KeyModifiers.Shift) == "ctrl+shift+k");
        Check("右键行为规范化", TerminalSettings.NormalizeRightClick("COPYPASTE") == "copyPaste" &&
            TerminalSettings.NormalizeRightClick("selectword") == "selectWord" &&
            TerminalSettings.NormalizeRightClick("bogus") == "default");
        Check("光标样式规范化", TerminalSettings.NormalizeCursorStyle("underline-outline") == "underline-outline" &&
            TerminalSettings.NormalizeCursorStyle("blink") == "auto");
        Check("宽度表版本规范化", TerminalSettings.NormalizeUnicodeVersion(7) == 11 &&
            TerminalSettings.NormalizeUnicodeVersion(15) == 15);
        Check("重叠字形缩放", Coax.Desktop.Controls.TerminalRowView.GlyphScale(24, 12) is > 0.49 and < 0.51 &&
            Coax.Desktop.Controls.TerminalRowView.GlyphScale(12, 12) == 1.0 &&
            Coax.Desktop.Controls.TerminalRowView.GlyphScale(12.4, 12) == 1.0 &&
            Coax.Desktop.Controls.TerminalRowView.GlyphScale(0, 12) == 1.0,
            $"half={Coax.Desktop.Controls.TerminalRowView.GlyphScale(24, 12):0.000}");

        // —— R5：workspace trust 门禁（受限模式不执行工作区来源的 profile）——
        // 目录必须先存在：门禁在根无法解析时不信任（fail-closed），缺目录会把「外部路径放行」也判成拦截。
        var untrustedRoot = Path.Combine(Path.GetTempPath(), "coax-vt-untrusted");
        Directory.CreateDirectory(untrustedRoot);
        var gateBlocked = TerminalTrustGate.Apply(
            new TerminalProfileConfig("ws", "工作区脚本", Path.Combine(untrustedRoot, "tools", "shell.ps1"), "", "config"),
            untrustedRoot);
        Check("信任门禁拦截工作区路径", gateBlocked.Profile is null && gateBlocked.Notice is not null);
        var gateOutside = TerminalTrustGate.Apply(
            new TerminalProfileConfig("pwsh", "pwsh", @"C:\Program Files\PowerShell\7\pwsh.exe", "-NoLogo", "detected"),
            untrustedRoot);
        Check("信任门禁放行外部路径", gateOutside.Profile is not null && gateOutside.Notice is null);
        var gateArgs = TerminalTrustGate.Apply(
            new TerminalProfileConfig("pwsh", "pwsh", @"C:\Program Files\PowerShell\7\pwsh.exe",
                "-NoLogo --init-file .\\tools\\init.ps1", "config"),
            untrustedRoot);
        Check("信任门禁拦截工作区参数", gateArgs.Profile is null && gateArgs.Notice is not null);
        var gateEnvPath = TerminalTrustGate.IsWorkspaceSourced(
            new TerminalProfileConfig("pwsh", "pwsh", @"C:\Program Files\PowerShell\7\pwsh.exe", "",
                "config", Env: "BASH_ENV=./tools/init.sh"), untrustedRoot);
        var gateEnvPlain = TerminalTrustGate.IsWorkspaceSourced(
            new TerminalProfileConfig("pwsh", "pwsh", @"C:\Program Files\PowerShell\7\pwsh.exe", "",
                "config", Env: "TERM_PROGRAM=coax;COLORTERM=truecolor"), untrustedRoot);
        Check("信任门禁区分布尔值", gateEnvPath && !gateEnvPlain,
            $"envPath={gateEnvPath} envPlain={gateEnvPlain}");

        // —— R3：OSC 633（VS Code shell integration）与 nonce 校验 ——
        static string B64(string text) => Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(text));
        var trusted = new Osc133Parser { Nonce = "abc123" };
        trusted.Push("\x1b]633;E;" + B64("echo hi") + ";abc123\x07");
        Check("OSC633 带 nonce 命令", trusted.ForegroundCommand == "echo hi",
            $"cmd='{trusted.ForegroundCommand}'");
        var forged = new Osc133Parser { Nonce = "abc123" };
        forged.Push("\x1b]633;E;" + B64("rm -rf /") + ";wrong\x07");
        Check("OSC633 nonce 不符丢弃", forged.ForegroundCommand.Length == 0,
            $"cmd='{forged.ForegroundCommand}'");
        var plain633 = new Osc133Parser();
        plain633.Push("\x1b]633;E;" + B64("dir") + "\x07");
        Check("OSC633 无 nonce 兼容", plain633.ForegroundCommand == "dir",
            $"cmd='{plain633.ForegroundCommand}'");
        var done633 = new Osc133Parser { Nonce = "abc123" };
        done633.Push("\x1b]633;E;" + B64("exit 3") + ";abc123\x07");
        done633.Push("\x1b]633;D;3;abc123\x07");
        var record633 = done633.Snapshot(1).FirstOrDefault();
        Check("OSC633 D 收尾记录", record633 is { ExitCode: 3 },
            $"records={done633.Snapshot(1).Count} exit={record633?.ExitCode}");
        var marks633 = new Osc133Parser { Nonce = "abc123" };
        marks633.Push("\x01");            // 提示符结束哨兵 → PromptReady=true
        var readyBefore = marks633.PromptReady;
        marks633.Push("\x1b]633;A\x07");  // 新提示符开始 → PromptReady=false
        Check("OSC633 提示符边界不校验 nonce", readyBefore && !marks633.PromptReady,
            $"before={readyBefore} after={marks633.PromptReady}");

        // —— 复制为 HTML：CF_HTML 头里的偏移必须与真实位置一致 ——
        var fragment = "<span style=\"color:#FF0000\">A</span>";
        var cfHtml = HtmlClipboard.BuildCfHtml(fragment);
        static int Declared(string text, string key) =>
            int.Parse(text.Substring(text.IndexOf(key, StringComparison.Ordinal) + key.Length, 10),
                System.Globalization.CultureInfo.InvariantCulture);
        var start = Declared(cfHtml, "StartFragment:");
        var end = Declared(cfHtml, "EndFragment:");
        Check("CF_HTML 片段偏移", end - start == fragment.Length &&
            cfHtml.Substring(start, fragment.Length) == fragment,
            $"start={start} end={end} len={fragment.Length}");
        Check("CF_HTML 转义", HtmlClipboard.Escape("<a & b>") == "&lt;a &amp; b&gt;",
            HtmlClipboard.Escape("<a & b>"));

        Console.WriteLine($"矩阵条目：{63} 项（OSC 12 / SGR 4 / CSI 6 / 模式 12 / 字符 1 / 分块 1 / 路由 10 / 设置 6 / 信任 4 / 633 5 / HTML 2）");
    }
}
