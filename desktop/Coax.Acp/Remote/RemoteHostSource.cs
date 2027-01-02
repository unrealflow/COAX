namespace Coax.Acp.Remote;

/// <summary>
/// 远端主机守护进程（coax-remote.exe）的 C# 源码。由桌面首次连接时通过 SSH 上传到远端，
/// 用 Windows PowerShell 的 Add-Type 编译缓存到 <c>%LOCALAPPDATA%\Coax\bin\coax-remote-&lt;hash&gt;.exe</c>，
/// 再经 WMI Win32_Process 脱离 SSH 会话启动。它只监听 127.0.0.1，所有请求必须携带随机 token。
/// 协议：一行制表符分隔的 base64 字段；`agent` / `relay` 在应答行之后转为原始字节流。
/// </summary>
internal static class RemoteHostSource
{
    public const string Source = """
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Net;
using System.Net.Sockets;
using Microsoft.Win32;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace CoaxRemote
{
    public static class Program
    {
        private static string _token;
        private static string _logPath;
        private static readonly object LogGate = new object();
        private static readonly object LeaderGate = new object();
        private static readonly object GrokInstallGate = new object();
        private static readonly Dictionary<string, int> LeaderPids = new Dictionary<string, int>();
        private const int GrokInstallTimeoutMs = 900000;

        public static int Main(string[] args)
        {
            try
            {
                string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                string dir = Path.Combine(local, "Coax");
                Directory.CreateDirectory(Path.Combine(dir, "logs"));
                Directory.CreateDirectory(Path.Combine(dir, "bin"));
                _logPath = Path.Combine(dir, "logs", "remote-host.log");
                _token = Guid.NewGuid().ToString("N");
                TcpListener listener = new TcpListener(IPAddress.Loopback, 0);
                listener.Start();
                int port = ((IPEndPoint)listener.LocalEndpoint).Port;
                int pid = Process.GetCurrentProcess().Id;
                WriteState(dir, pid, port, _token);
                Log("listening port=" + port + " pid=" + pid);
                while (true)
                {
                    TcpClient client = listener.AcceptTcpClient();
                    Thread t = new Thread(HandleClient);
                    t.IsBackground = true;
                    t.Start(client);
                }
            }
            catch (Exception ex)
            {
                try { Log("fatal " + ex); } catch { }
                return 1;
            }
        }

        private static void WriteState(string dir, int pid, int port, string token)
        {
            string path = Path.Combine(dir, "remote-host-v1.txt");
            string tmp = path + "." + pid + ".tmp";
            string exePath = "";
            try { exePath = Process.GetCurrentProcess().MainModule.FileName; } catch { }
            File.WriteAllText(tmp, pid + "\n" + port + "\n" + token + "\n" + exePath + "\n", new UTF8Encoding(false));
            if (File.Exists(path)) File.Delete(path);
            File.Move(tmp, path);
        }

        private static void Log(string message)
        {
            try
            {
                lock (LogGate)
                {
                    File.AppendAllText(_logPath, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff") + " " + message + "\r\n");
                }
            }
            catch { }
        }

        private static void HandleClient(object state)
        {
            TcpClient client = (TcpClient)state;
            try
            {
                client.NoDelay = true;
                BufferedConnection conn = new BufferedConnection(client.GetStream());
                string line = conn.ReadLine();
                if (line == null) { client.Close(); return; }
                string[] f = line.Split('\t');
                string op = f.Length > 0 ? f[0] : "";
                if (f.Length < 2 || Decode(f[1]) != _token)
                {
                    conn.WriteLine("err\t" + Encode("bad token"));
                    client.Close();
                    return;
                }
                switch (op)
                {
                    case "ping":
                        conn.WriteLine("pong\t" + Process.GetCurrentProcess().Id);
                        client.Close();
                        return;
                    case "hello":
                        HandleHello(conn);
                        client.Close();
                        return;
                    case "grok.install":
                        HandleGrokInstall(conn);
                        client.Close();
                        return;
                    case "run":
                        HandleRun(conn, f);
                        client.Close();
                        return;
                    case "fs.exists":
                        conn.WriteLine("ok\t" + (File.Exists(Decode(f[2])) || Directory.Exists(Decode(f[2])) ? "1" : "0"));
                        client.Close();
                        return;
                    case "fs.list":
                        HandleList(conn, Decode(f[2]));
                        client.Close();
                        return;
                    case "fs.stat":
                        HandleStat(conn, Decode(f[2]));
                        client.Close();
                        return;
                    case "fs.read":
                        HandleRead(conn, Decode(f[2]), int.Parse(f[3]));
                        client.Close();
                        return;
                    case "fs.write":
                        HandleWrite(conn, Decode(f[2]), f[3]);
                        client.Close();
                        return;
                    case "fs.append":
                        HandleAppend(conn, Decode(f[2]), f[3]);
                        client.Close();
                        return;
                    case "fs.head":
                        HandleHead(conn, Decode(f[2]), int.Parse(f[3]));
                        client.Close();
                        return;
                    case "fs.latest":
                        HandleLatest(conn, Decode(f[2]), Decode(f[3]), int.Parse(f[4]));
                        client.Close();
                        return;
                    case "fs.mkdir":
                        Directory.CreateDirectory(Decode(f[2]));
                        conn.WriteLine("ok");
                        client.Close();
                        return;
                    case "fs.move":
                        HandleMove(conn, Decode(f[2]), Decode(f[3]));
                        client.Close();
                        return;
                    case "fs.delete":
                        HandleDelete(conn, Decode(f[2]));
                        client.Close();
                        return;
                    case "fs.walk":
                        HandleWalk(conn, Decode(f[2]), int.Parse(f[3]));
                        client.Close();
                        return;
                    case "agent":
                        HandleAgent(client, conn, f);
                        return;
                    case "relay":
                        HandleRelay(client, conn, Decode(f[2]));
                        return;
                    case "leader.ensure":
                        HandleLeaderEnsure(conn, f);
                        client.Close();
                        return;
                    case "leader.stop":
                        HandleLeaderStop(conn, Decode(f[2]));
                        client.Close();
                        return;
                    case "term.start":
                        HandleTermStart(conn, f);
                        client.Close();
                        return;
                    case "term.read":
                        HandleTermRead(conn, f);
                        client.Close();
                        return;
                    case "term.kill":
                        HandleTermKill(conn, f);
                        client.Close();
                        return;
                    case "term.free":
                        HandleTermFree(conn, f);
                        client.Close();
                        return;
                    case "rpc":
                        HandleRpc(client, conn);
                        return;
                    default:
                        conn.WriteLine("err\t" + Encode("unknown op " + op));
                        client.Close();
                        return;
                }
            }
            catch (Exception ex)
            {
                try { Log("client error: " + ex); } catch { }
                try { client.Close(); } catch { }
            }
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool MoveFileExW(string existingFileName, string newFileName, int flags);

        private static void AtomicWrite(string path, byte[] data)
        {
            string dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            string tmp = path + ".tmp-" + Guid.NewGuid().ToString("N").Substring(0, 8);
            File.WriteAllBytes(tmp, data);
            if (!MoveFileExW(tmp, path, 1 | 8))
            {
                int err = Marshal.GetLastWin32Error();
                try { File.Delete(tmp); } catch { }
                throw new IOException("atomic replace failed: " + err);
            }
        }

        private static string Encode(string s) { return Convert.ToBase64String(Encoding.UTF8.GetBytes(s ?? "")); }
        private static string Decode(string s) { return s == null || s.Length == 0 ? "" : Encoding.UTF8.GetString(Convert.FromBase64String(s)); }

        private static void HandleHello(BufferedConnection conn)
        {
            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string grok = Path.Combine(home, ".grok", "bin", "grok.exe");
            if (!File.Exists(grok))
            {
                grok = FindOnPath("grok.exe") ?? "";
            }
            conn.WriteLine("ok\t" + Encode(home) + "\t" + Encode(local) + "\t" + Encode(grok)
                + "\t" + Encode(ResolveShellExe()));
        }

        private static string ResolveShellExe()
        {
            string pf = Environment.GetEnvironmentVariable("ProgramFiles") ?? "";
            if (pf.Length > 0)
            {
                string pwsh = Path.Combine(pf, "PowerShell", "7", "pwsh.exe");
                if (File.Exists(pwsh)) return pwsh;
            }
            string windir = Environment.GetEnvironmentVariable("SystemRoot") ?? "C:\\Windows";
            string powershell = Path.Combine(windir, "System32", "WindowsPowerShell", "v1.0", "powershell.exe");
            if (File.Exists(powershell)) return powershell;
            return "cmd.exe";
        }

        private static string FindOnPath(string name)
        {
            string path = Environment.GetEnvironmentVariable("PATH") ?? "";
            string[] parts = path.Split(';');
            foreach (string raw in parts)
            {
                string dir = raw.Trim().Trim('"');
                if (dir.Length == 0) continue;
                try
                {
                    string candidate = Path.Combine(dir, name);
                    if (File.Exists(candidate)) return candidate;
                }
                catch { }
            }
            return null;
        }

        private static string ResolveGrokExe()
        {
            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            string grok = Path.Combine(home, ".grok", "bin", "grok.exe");
            if (File.Exists(grok)) return grok;
            string found = FindOnPath("grok.exe");
            return found == null ? "" : found;
        }

        private static string ResolvePowerShellForInstall()
        {
            string windir = Environment.GetEnvironmentVariable("SystemRoot") ?? "C:\\Windows";
            string full = Path.Combine(windir, "System32", "WindowsPowerShell", "v1.0", "powershell.exe");
            if (File.Exists(full)) return full;
            string onPath = FindOnPath("powershell.exe");
            if (!string.IsNullOrEmpty(onPath)) return onPath;
            string pwsh = FindOnPath("pwsh.exe");
            if (!string.IsNullOrEmpty(pwsh)) return pwsh;
            return "powershell.exe";
        }

        private static string OutputTail(string stdout, string stderr)
        {
            string combined = ((stdout ?? "").TrimEnd() + "\n" + (stderr ?? "").TrimEnd()).Trim();
            const int max = 1200;
            if (combined.Length > max) return combined.Substring(combined.Length - max);
            return combined;
        }

        private static void HandleGrokInstall(BufferedConnection conn)
        {
            lock (GrokInstallGate)
            {
                string existing = ResolveGrokExe();
                if (existing.Length > 0)
                {
                    conn.WriteLine("ok\t" + Encode(existing));
                    return;
                }
                ProcessStartInfo psi = new ProcessStartInfo(ResolvePowerShellForInstall());
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                psi.RedirectStandardOutput = true;
                psi.RedirectStandardError = true;
                psi.Arguments = "-NoProfile -NonInteractive -ExecutionPolicy Bypass -Command \"irm https://x.ai/cli/install.ps1 | iex\"";
                Process p = new Process();
                p.StartInfo = psi;
                MemoryStream mo = new MemoryStream();
                MemoryStream me = new MemoryStream();
                try
                {
                    p.Start();
                }
                catch (Exception ex)
                {
                    try { p.Dispose(); } catch { }
                    conn.WriteLine("err\t" + Encode("installer start failed: " + ex.Message));
                    return;
                }
                Process proc = p;
                Task t1 = Task.Run(new Action(delegate { try { proc.StandardOutput.BaseStream.CopyTo(mo); } catch { } }));
                Task t2 = Task.Run(new Action(delegate { try { proc.StandardError.BaseStream.CopyTo(me); } catch { } }));
                bool exited = p.WaitForExit(GrokInstallTimeoutMs);
                int code = -1;
                if (!exited)
                {
                    try { KillTree(p.Id); } catch { }
                    try { p.WaitForExit(3000); } catch { }
                }
                else
                {
                    code = p.ExitCode;
                }
                try { t1.Wait(3000); } catch { }
                try { t2.Wait(3000); } catch { }
                string stdout = Encoding.UTF8.GetString(mo.ToArray());
                string stderr = Encoding.UTF8.GetString(me.ToArray());
                try { p.Dispose(); } catch { }
                if (!exited)
                {
                    string tailTimeout = OutputTail(stdout, stderr);
                    conn.WriteLine("err\t" + Encode("installer timed out after " + GrokInstallTimeoutMs + " ms"
                        + (tailTimeout.Length > 0 ? ": " + tailTimeout : "")));
                    return;
                }
                string found = ResolveGrokExe();
                if (code != 0)
                {
                    string tailFail = OutputTail(stdout, stderr);
                    conn.WriteLine("err\t" + Encode("installer failed exit=" + code
                        + (tailFail.Length > 0 ? ": " + tailFail : "")));
                    return;
                }
                if (found.Length == 0)
                {
                    string tailMissing = OutputTail(stdout, stderr);
                    conn.WriteLine("err\t" + Encode("installer finished but grok.exe not found"
                        + (tailMissing.Length > 0 ? ": " + tailMissing : "")));
                    return;
                }
                conn.WriteLine("ok\t" + Encode(found));
            }
        }

        private static string QuoteArg(string arg)
        {
            if (arg == null) arg = "";
            if (arg.Length > 0 && arg.IndexOfAny(new char[] { ' ', '\t', '"' }) < 0) return arg;
            StringBuilder sb = new StringBuilder();
            sb.Append('"');
            int backslashes = 0;
            for (int i = 0; i < arg.Length; i++)
            {
                char c = arg[i];
                if (c == '\\') { backslashes++; continue; }
                if (c == '"') { sb.Append('\\', backslashes * 2 + 1); sb.Append('"'); backslashes = 0; continue; }
                if (backslashes > 0) { sb.Append('\\', backslashes); backslashes = 0; }
                sb.Append(c);
            }
            if (backslashes > 0) sb.Append('\\', backslashes * 2);
            sb.Append('"');
            return sb.ToString();
        }

        private static string JoinArgs(List<string> args)
        {
            StringBuilder sb = new StringBuilder();
            for (int i = 0; i < args.Count; i++)
            {
                if (i > 0) sb.Append(' ');
                sb.Append(QuoteArg(args[i]));
            }
            return sb.ToString();
        }

        private static readonly object ProxyGate = new object();
        private static Dictionary<string, string> _proxyEnv;
        private static long _proxyEnvAt;
        private const int ProxyTtlMs = 30000;

        private static string NormalizeProxyUrl(string raw)
        {
            string t = raw == null ? "" : raw.Trim();
            if (t.Length == 0) return null;
            try
            {
                string candidate = t.IndexOf("://", StringComparison.Ordinal) >= 0 ? t : "http://" + t;
                return new Uri(candidate).ToString();
            }
            catch { return null; }
        }

        private static string NormalizeNoProxy(string raw)
        {
            string t = raw == null ? "" : raw.Trim();
            if (t.Length == 0) return null;
            List<string> values = new List<string>();
            string[] parts = t.Split(new char[] { ';', ',' }, StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < parts.Length; i++)
            {
                string entry = parts[i].Trim();
                if (entry.Length == 0) continue;
                if (string.Equals(entry, "<local>", StringComparison.OrdinalIgnoreCase))
                {
                    values.Add("localhost");
                    values.Add("127.0.0.1");
                    values.Add("::1");
                    continue;
                }
                values.Add(entry);
            }
            return values.Count > 0 ? string.Join(",", values.ToArray()) : null;
        }

        private static Dictionary<string, string> DetectSystemProxyEnv()
        {
            Dictionary<string, string> result = new Dictionary<string, string>(StringComparer.Ordinal);
            try
            {
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Internet Settings"))
                {
                    if (key == null) return result;
                    object enableRaw = key.GetValue("ProxyEnable");
                    int enable = 0;
                    if (enableRaw is int) enable = (int)enableRaw;
                    else if (enableRaw != null) { try { enable = Convert.ToInt32(enableRaw); } catch { enable = 0; } }
                    if (enable != 1) return result;
                    string server = key.GetValue("ProxyServer") as string;
                    if (string.IsNullOrWhiteSpace(server)) return result;
                    string proxyOverride = key.GetValue("ProxyOverride") as string;
                    string trimmed = server.Trim();
                    string httpProxy = null;
                    string httpsProxy = null;
                    if (trimmed.IndexOf('=') < 0)
                    {
                        string url = NormalizeProxyUrl(trimmed);
                        if (url == null) return result;
                        httpProxy = url;
                        httpsProxy = url;
                    }
                    else
                    {
                        Dictionary<string, string> entries = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                        string[] segments = trimmed.Split(';');
                        for (int i = 0; i < segments.Length; i++)
                        {
                            int eq = segments[i].IndexOf('=');
                            if (eq <= 0) continue;
                            entries[segments[i].Substring(0, eq).Trim()] = segments[i].Substring(eq + 1).Trim();
                        }
                        string p;
                        string shared = NormalizeProxyUrl(entries.TryGetValue("proxy", out p) ? p :
                            (entries.TryGetValue("all", out p) ? p : null));
                        string h = entries.TryGetValue("http", out p) ? p : null;
                        string hs = entries.TryGetValue("https", out p) ? p : null;
                        httpProxy = NormalizeProxyUrl(h) ?? shared;
                        httpsProxy = NormalizeProxyUrl(hs) ?? shared ?? httpProxy;
                    }
                    if (httpProxy == null && httpsProxy == null) return result;
                    string noProxy = NormalizeNoProxy(proxyOverride);
                    if (httpProxy != null) { result["HTTP_PROXY"] = httpProxy; result["http_proxy"] = httpProxy; }
                    if (httpsProxy != null) { result["HTTPS_PROXY"] = httpsProxy; result["https_proxy"] = httpsProxy; }
                    if (noProxy != null) { result["NO_PROXY"] = noProxy; result["no_proxy"] = noProxy; }
                }
            }
            catch { }
            return result;
        }

        private static Dictionary<string, string> GetSystemProxyEnv()
        {
            lock (ProxyGate)
            {
                long now = DateTime.UtcNow.Ticks / TimeSpan.TicksPerMillisecond;
                if (_proxyEnv != null && now - _proxyEnvAt <= ProxyTtlMs) return _proxyEnv;
                _proxyEnv = DetectSystemProxyEnv();
                _proxyEnvAt = now;
                return _proxyEnv;
            }
        }

        private static void ApplySystemProxy(ProcessStartInfo psi)
        {
            try
            {
                Dictionary<string, string> proxy = GetSystemProxyEnv();
                if (proxy.Count == 0) return;
                foreach (KeyValuePair<string, string> kv in proxy)
                    psi.EnvironmentVariables[kv.Key] = kv.Value;
            }
            catch { }
        }

        private static ProcessStartInfo NewPsi(string exe, string cwd)
        {
            ProcessStartInfo psi = new ProcessStartInfo(exe);
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            psi.WorkingDirectory = string.IsNullOrEmpty(cwd) ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) : cwd;
            ApplySystemProxy(psi);
            return psi;
        }

        private static void ReadEnv(ProcessStartInfo psi, string[] f, ref int index)
        {
            int n = int.Parse(f[index++]);
            for (int i = 0; i < n; i++)
            {
                string k = Decode(f[index++]);
                string v = Decode(f[index++]);
                try { psi.EnvironmentVariables[k] = v; } catch { }
            }
            // 拉起 Grok 始终使用所在机器的系统代理：调用方传入的 env 不能盖掉系统代理。
            ApplySystemProxy(psi);
        }

        private static List<string> ReadArgs(string[] f, ref int index)
        {
            int n = int.Parse(f[index++]);
            List<string> list = new List<string>();
            for (int i = 0; i < n; i++) list.Add(Decode(f[index++]));
            return list;
        }

        private static void HandleRun(BufferedConnection conn, string[] f)
        {
            string exe = Decode(f[2]);
            string cwd = Decode(f[3]);
            int timeoutMs = int.Parse(f[4]);
            int idx = 5;
            ProcessStartInfo psi = NewPsi(exe, cwd);
            ReadEnv(psi, f, ref idx);
            psi.Arguments = JoinArgs(ReadArgs(f, ref idx));
            psi.RedirectStandardInput = true;
            psi.RedirectStandardOutput = true;
            psi.RedirectStandardError = true;
            Process p = new Process();
            p.StartInfo = psi;
            p.Start();
            try { p.StandardInput.Close(); } catch { }
            MemoryStream mo = new MemoryStream();
            MemoryStream me = new MemoryStream();
            Task t1 = Task.Run(new Action(delegate { try { p.StandardOutput.BaseStream.CopyTo(mo); } catch { } }));
            Task t2 = Task.Run(new Action(delegate { try { p.StandardError.BaseStream.CopyTo(me); } catch { } }));
            bool exited = p.WaitForExit(timeoutMs);
            int code = -1;
            if (!exited)
            {
                try { KillTree(p.Id); } catch { }
                try { p.WaitForExit(2000); } catch { }
                byte[] timeoutBytes = Encoding.UTF8.GetBytes("\n[coax-remote] timed out after " + timeoutMs + " ms");
                me.Write(timeoutBytes, 0, timeoutBytes.Length);
            }
            else
            {
                code = p.ExitCode;
            }
            try { t1.Wait(2000); } catch { }
            try { t2.Wait(2000); } catch { }
            byte[] outBytes = mo.ToArray();
            byte[] errBytes = me.ToArray();
            conn.WriteLine("ok\t" + code + "\t" + Convert.ToBase64String(outBytes) + "\t" + Convert.ToBase64String(errBytes));
            try { p.Dispose(); } catch { }
        }

        private static void HandleList(BufferedConnection conn, string path)
        {
            List<string> lines = new List<string>();
            DirectoryInfo di = new DirectoryInfo(path);
            FileSystemInfo[] entries = di.GetFileSystemInfos();
            Array.Sort(entries, delegate(FileSystemInfo a, FileSystemInfo b) { return string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase); });
            foreach (FileSystemInfo e in entries)
            {
                bool isDir = (e.Attributes & FileAttributes.Directory) != 0;
                bool hidden = (e.Attributes & FileAttributes.Hidden) != 0;
                long length = 0;
                try { FileInfo fi = e as FileInfo; if (fi != null) length = fi.Length; } catch { }
                long ticks = 0;
                try { ticks = e.LastWriteTimeUtc.Ticks; } catch { }
                lines.Add(Encode(e.Name) + "\t" + (isDir ? "1" : "0") + "\t" + (hidden ? "1" : "0")
                    + "\t" + length + "\t" + ticks);
            }
            StringBuilder sb = new StringBuilder();
            sb.Append("ok\t").Append(lines.Count);
            foreach (string l in lines) sb.Append('\t').Append(l);
            conn.WriteLine(sb.ToString());
        }

        private static void HandleStat(BufferedConnection conn, string path)
        {
            if (Directory.Exists(path))
            {
                bool reparse = false;
                try { reparse = (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0; }
                catch { }
                conn.WriteLine("ok\t1\t1\t0\t" + Directory.GetLastWriteTimeUtc(path).Ticks +
                               "\t" + (reparse ? "1" : "0"));
                return;
            }
            FileInfo fi = new FileInfo(path);
            if (!fi.Exists)
            {
                conn.WriteLine("ok\t0\t0\t0\t0\t0");
                return;
            }
            bool fileReparse = false;
            try { fileReparse = (fi.Attributes & FileAttributes.ReparsePoint) != 0; }
            catch { }
            conn.WriteLine("ok\t1\t0\t" + fi.Length + "\t" + fi.LastWriteTimeUtc.Ticks +
                           "\t" + (fileReparse ? "1" : "0"));
        }

        private static void HandleRead(BufferedConnection conn, string path, int maxBytes)
        {
            FileInfo fi = new FileInfo(path);
            if (!fi.Exists) { conn.WriteLine("err\t" + Encode("file not found: " + path)); return; }
            if (fi.Length > maxBytes) { conn.WriteLine("err\t" + Encode("file too large: " + fi.Length + " > " + maxBytes)); return; }
            byte[] data = File.ReadAllBytes(path);
            conn.WriteLine("ok\t" + Convert.ToBase64String(data));
        }

        private static void HandleHead(BufferedConnection conn, string path, int maxBytes)
        {
            try
            {
                using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    int length = (int)Math.Min((long)maxBytes, fs.Length);
                    byte[] buffer = new byte[length];
                    int read = 0;
                    while (read < length)
                    {
                        int n = fs.Read(buffer, read, length - read);
                        if (n <= 0) break;
                        read += n;
                    }
                    byte[] slice = new byte[read];
                    Buffer.BlockCopy(buffer, 0, slice, 0, read);
                    conn.WriteLine("ok\t" + Convert.ToBase64String(slice));
                }
            }
            catch (Exception ex)
            {
                conn.WriteLine("err\t" + Encode("head failed: " + ex.Message));
            }
        }

        private static void HandleWrite(BufferedConnection conn, string path, string b64)
        {
            byte[] data = b64.Length == 0 ? new byte[0] : Convert.FromBase64String(b64);
            AtomicWrite(path, data);
            conn.WriteLine("ok");
        }

        private static void HandleAppend(BufferedConnection conn, string path, string b64)
        {
            byte[] data = b64.Length == 0 ? new byte[0] : Convert.FromBase64String(b64);
            string dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            using (FileStream fs = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite))
            {
                fs.Write(data, 0, data.Length);
                fs.Flush();
            }
            conn.WriteLine("ok");
        }

        private static void HandleLatest(BufferedConnection conn, string root, string skipCsv, int maxEntries)
        {
            string[] skipParts = skipCsv.Split(new char[] { ',' }, StringSplitOptions.RemoveEmptyEntries);
            HashSet<string> skip = new HashSet<string>(skipParts, StringComparer.OrdinalIgnoreCase);
            long latest = 0;
            int visited = 0;
            bool truncated = false;
            Stack<string> pending = new Stack<string>();
            pending.Push(root);
            while (pending.Count > 0)
            {
                string dir = pending.Pop();
                string[] entries;
                try { entries = Directory.GetFileSystemEntries(dir); }
                catch { continue; }
                for (int i = 0; i < entries.Length; i++)
                {
                    if (++visited > maxEntries) { truncated = true; break; }
                    string entry = entries[i];
                    string name = Path.GetFileName(entry);
                    if (skip.Contains(name)) continue;
                    if (Directory.Exists(entry)) { pending.Push(entry); continue; }
                    try
                    {
                        long ticks = File.GetLastWriteTimeUtc(entry).Ticks;
                        if (ticks > latest) latest = ticks;
                    }
                    catch { }
                }
                if (truncated) break;
            }
            conn.WriteLine("ok\t" + (truncated ? "1" : "0") + "\t" + latest);
        }

        private static void HandleMove(BufferedConnection conn, string src, string dst)
        {
            if (Directory.Exists(src)) Directory.Move(src, dst);
            else File.Move(src, dst);
            conn.WriteLine("ok");
        }

        private static void HandleDelete(BufferedConnection conn, string path)
        {
            if (Directory.Exists(path)) Directory.Delete(path, true);
            else if (File.Exists(path)) File.Delete(path);
            conn.WriteLine("ok");
        }

        private static void HandleWalk(BufferedConnection conn, string root, int limit)
        {
            string[] skip = new string[] { ".git", ".svn", ".hg", "bin", "obj", "node_modules", "dist", "build", "out", "target", ".next", ".nuxt", ".cache", "coverage" };
            HashSet<string> skipSet = new HashSet<string>(skip, StringComparer.OrdinalIgnoreCase);
            List<string> results = new List<string>();
            Stack<string> stack = new Stack<string>();
            stack.Push(root);
            int scannedDirs = 0;
            while (stack.Count > 0 && results.Count < limit && scannedDirs < 20000)
            {
                string dir = stack.Pop();
                scannedDirs++;
                string[] files;
                string[] dirs;
                try
                {
                    files = Directory.GetFiles(dir);
                    dirs = Directory.GetDirectories(dir);
                }
                catch { continue; }
                for (int i = 0; i < files.Length && results.Count < limit; i++)
                {
                    string rel = files[i].Substring(root.Length).TrimStart('\\', '/').Replace('\\', '/');
                    results.Add(rel);
                }
                for (int i = 0; i < dirs.Length; i++)
                {
                    string name = Path.GetFileName(dirs[i]);
                    if (name.StartsWith(".")) continue;
                    if (skipSet.Contains(name)) continue;
                    stack.Push(dirs[i]);
                }
            }
            StringBuilder sb = new StringBuilder();
            sb.Append("ok\t").Append(results.Count);
            foreach (string r in results) sb.Append('\t').Append(Encode(r));
            conn.WriteLine(sb.ToString());
        }

        private static void HandleAgent(TcpClient client, BufferedConnection conn, string[] f)
        {
            string exe = Decode(f[2]);
            string cwd = Decode(f[3]);
            int idx = 4;
            ProcessStartInfo psi = NewPsi(exe, cwd);
            ReadEnv(psi, f, ref idx);
            psi.Arguments = JoinArgs(ReadArgs(f, ref idx));
            psi.RedirectStandardInput = true;
            psi.RedirectStandardOutput = true;
            psi.RedirectStandardError = true;
            Process p = new Process();
            p.StartInfo = psi;
            p.Start();
            conn.WriteLine("ok\t" + p.Id);
            Thread tIn = new Thread(new ThreadStart(delegate
            {
                try
                {
                    byte[] buf = new byte[65536];
                    while (true)
                    {
                        int n = conn.ReadRaw(buf, 0, buf.Length);
                        if (n <= 0) break;
                        p.StandardInput.BaseStream.Write(buf, 0, n);
                        p.StandardInput.BaseStream.Flush();
                    }
                }
                catch { }
                try { p.StandardInput.BaseStream.Close(); } catch { }
                try { Thread.Sleep(800); } catch { }
                try { if (!p.HasExited) KillTree(p.Id); } catch { }
            }));
            tIn.IsBackground = true;
            tIn.Start();
            Thread tErr = new Thread(new ThreadStart(delegate
            {
                try
                {
                    byte[] buf = new byte[8192];
                    int n;
                    while ((n = p.StandardError.BaseStream.Read(buf, 0, buf.Length)) > 0)
                    {
                        Log("agent[" + p.Id + "] stderr " + Encoding.UTF8.GetString(buf, 0, n).TrimEnd());
                    }
                }
                catch { }
            }));
            tErr.IsBackground = true;
            tErr.Start();
            try
            {
                byte[] buf2 = new byte[65536];
                int n;
                while ((n = p.StandardOutput.BaseStream.Read(buf2, 0, buf2.Length)) > 0)
                {
                    conn.WriteRaw(buf2, 0, n);
                }
            }
            catch { }
            finally
            {
                try { client.Client.Shutdown(SocketShutdown.Send); } catch { }
                try { client.Close(); } catch { }
                try { if (!p.HasExited) p.WaitForExit(500); } catch { }
                try { if (!p.HasExited) KillTree(p.Id); } catch { }
            }
        }

        private static void HandleRelay(TcpClient client, BufferedConnection conn, string pipeName)
        {
            NamedPipeClientStream pipe = null;
            try
            {
                pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
                pipe.Connect(5000);
            }
            catch (Exception ex)
            {
                conn.WriteLine("err\t" + Encode("pipe connect failed: " + ex.Message));
                try { client.Close(); } catch { }
                return;
            }
            conn.WriteLine("ok");
            NamedPipeClientStream p2 = pipe;
            Thread tIn = new Thread(new ThreadStart(delegate
            {
                try
                {
                    byte[] buf = new byte[65536];
                    while (true)
                    {
                        int n = conn.ReadRaw(buf, 0, buf.Length);
                        if (n <= 0) break;
                        p2.Write(buf, 0, n);
                        p2.Flush();
                    }
                }
                catch { }
                try { p2.Dispose(); } catch { }
            }));
            tIn.IsBackground = true;
            tIn.Start();
            try
            {
                byte[] buf2 = new byte[65536];
                int n;
                while ((n = p2.Read(buf2, 0, buf2.Length)) > 0)
                {
                    conn.WriteRaw(buf2, 0, n);
                }
            }
            catch { }
            finally
            {
                try { p2.Dispose(); } catch { }
                try { client.Client.Shutdown(SocketShutdown.Send); } catch { }
                try { client.Close(); } catch { }
            }
        }

        private static List<string> LeaderArgs(string socketPath)
        {
            List<string> args = new List<string>();
            args.Add("agent");
            args.Add("leader");
            args.Add("--no-exit-on-disconnect");
            args.Add("--relay-on-demand");
            args.Add("--no-auto-update");
            args.Add("--leader-socket");
            args.Add(socketPath);
            return args;
        }

        private static bool IsAlive(int pid)
        {
            try
            {
                Process p = Process.GetProcessById(pid);
                return !p.HasExited;
            }
            catch { return false; }
        }

        private static bool PipeExists(string pipeName)
        {
            try
            {
                string[] all = Directory.GetFiles(@"\\.\pipe\");
                for (int i = 0; i < all.Length; i++)
                {
                    if (string.Equals(Path.GetFileName(all[i]), pipeName, StringComparison.OrdinalIgnoreCase)) return true;
                }
            }
            catch { }
            return false;
        }

        private static void HandleLeaderEnsure(BufferedConnection conn, string[] f)
        {
            string grok = Decode(f[2]);
            string socketPath = Decode(f[3]);
            string pipeName = Decode(f[4]);
            string cwd = Decode(f[5]);
            int idx = 6;
            lock (LeaderGate)
            {
                int existing;
                if (LeaderPids.TryGetValue(pipeName, out existing) && IsAlive(existing) && PipeExists(pipeName))
                {
                    conn.WriteLine("ok\t" + existing);
                    return;
                }
                string sockDir = Path.GetDirectoryName(socketPath);
                if (!string.IsNullOrEmpty(sockDir)) Directory.CreateDirectory(sockDir);
                ProcessStartInfo psi = NewPsi(grok, cwd);
                ReadEnv(psi, f, ref idx);
                psi.Arguments = JoinArgs(LeaderArgs(socketPath));
                psi.RedirectStandardOutput = true;
                psi.RedirectStandardError = true;
                Process p = new Process();
                p.StartInfo = psi;
                try { p.Start(); }
                catch (Exception ex)
                {
                    conn.WriteLine("err\t" + Encode("leader start failed: " + ex.Message));
                    return;
                }
                LeaderPids[pipeName] = p.Id;
                Process pp = p;
                Thread drain = new Thread(new ThreadStart(delegate
                {
                    try
                    {
                        StreamReader outR = pp.StandardOutput;
                        StreamReader errR = pp.StandardError;
                        Thread e = new Thread(new ThreadStart(delegate
                        {
                            try { string l; while ((l = errR.ReadLine()) != null) Log("leader[" + pp.Id + "] " + l); } catch { }
                        }));
                        e.IsBackground = true;
                        e.Start();
                        string line;
                        while ((line = outR.ReadLine()) != null) Log("leader[" + pp.Id + "] " + line);
                    }
                    catch { }
                }));
                drain.IsBackground = true;
                drain.Start();
                int waited = 0;
                while (waited < 30000)
                {
                    if (PipeExists(pipeName))
                    {
                        conn.WriteLine("ok\t" + p.Id);
                        return;
                    }
                    if (p.HasExited)
                    {
                        conn.WriteLine("err\t" + Encode("leader exited code=" + p.ExitCode));
                        LeaderPids.Remove(pipeName);
                        return;
                    }
                    Thread.Sleep(150);
                    waited += 150;
                }
                conn.WriteLine("err\t" + Encode("leader pipe not ready in 30000ms (pid=" + p.Id + ")"));
            }
        }

        private static void HandleLeaderStop(BufferedConnection conn, string pipeName)
        {
            int pid;
            lock (LeaderGate)
            {
                if (!LeaderPids.TryGetValue(pipeName, out pid)) { conn.WriteLine("ok"); return; }
                LeaderPids.Remove(pipeName);
            }
            try { if (IsAlive(pid)) KillTree(pid); } catch { }
            conn.WriteLine("ok");
        }

        private static void KillTree(int pid)
        {
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo("taskkill.exe", "/PID " + pid + " /T /F");
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                psi.RedirectStandardOutput = true;
                psi.RedirectStandardError = true;
                Process p = Process.Start(psi);
                if (p != null)
                {
                    try { p.WaitForExit(3000); } catch { }
                    try { p.Dispose(); } catch { }
                }
            }
            catch { }
        }

        private static readonly object TermGate = new object();
        private static readonly Dictionary<string, RemoteTerm> Terms = new Dictionary<string, RemoteTerm>();
        private static int _nextTermId;

        private sealed class RemoteTerm
        {
            public Process Process;
            public readonly StringBuilder Buffer = new StringBuilder();
            public readonly object Gate = new object();
            public bool Exited;
            public int? ExitCode;
            public bool Truncated;
        }

        private static void AppendTermLine(RemoteTerm t, string line)
        {
            if (line == null) return;
            lock (t.Gate)
            {
                if (t.Buffer.Length >= 8000000) { t.Truncated = true; return; }
                t.Buffer.Append(line).Append('\n');
            }
        }

        private static void HandleTermStart(BufferedConnection conn, string[] f)
        {
            string exe = Decode(f[2]);
            string cwd = Decode(f[3]);
            int idx = 4;
            ProcessStartInfo psi = NewPsi(exe, cwd);
            ReadEnv(psi, f, ref idx);
            psi.Arguments = JoinArgs(ReadArgs(f, ref idx));
            psi.RedirectStandardInput = true;
            psi.RedirectStandardOutput = true;
            psi.RedirectStandardError = true;
            Process p = new Process();
            p.StartInfo = psi;
            try
            {
                p.Start();
                try { p.StandardInput.Close(); } catch { }
            }
            catch (Exception ex)
            {
                conn.WriteLine("err\t" + Encode("term start failed: " + ex.Message));
                return;
            }
            string id = "rt-" + Interlocked.Increment(ref _nextTermId);
            RemoteTerm t = new RemoteTerm();
            t.Process = p;
            lock (TermGate) Terms[id] = t;
            Process pp = p;
            Thread outT = new Thread(new ThreadStart(delegate
            {
                try { string l; while ((l = pp.StandardOutput.ReadLine()) != null) AppendTermLine(t, l); } catch { }
            }));
            outT.IsBackground = true; outT.Start();
            Thread errT = new Thread(new ThreadStart(delegate
            {
                try { string l; while ((l = pp.StandardError.ReadLine()) != null) AppendTermLine(t, l); } catch { }
            }));
            errT.IsBackground = true; errT.Start();
            Thread waitT = new Thread(new ThreadStart(delegate
            {
                try { pp.WaitForExit(); } catch { }
                int? code = null;
                try { code = pp.ExitCode; } catch { }
                outT.Join(500);
                errT.Join(500);
                lock (t.Gate) { t.ExitCode = code; t.Exited = true; }
            }));
            waitT.IsBackground = true; waitT.Start();
            conn.WriteLine("ok\t" + id);
        }

        private static void HandleTermRead(BufferedConnection conn, string[] f)
        {
            string id = Decode(f[2]);
            int offset = int.Parse(f[3]);
            RemoteTerm t;
            lock (TermGate) Terms.TryGetValue(id, out t);
            if (t == null) { conn.WriteLine("err\t" + Encode("unknown terminal " + id)); return; }
            lock (t.Gate)
            {
                string all = t.Buffer.ToString();
                if (offset < 0) offset = 0;
                if (offset > all.Length) offset = all.Length;
                int take = Math.Min(all.Length - offset, 262144);
                string chunk = take > 0 ? all.Substring(offset, take) : "";
                int newOffset = offset + take;
                conn.WriteLine("ok\t" + (t.Exited ? "1" : "0") + "\t" + (t.ExitCode.HasValue ? t.ExitCode.Value.ToString() : "")
                    + "\t" + newOffset + "\t" + (t.Truncated ? "1" : "0") + "\t" + Encode(chunk));
            }
        }

        private static void HandleTermKill(BufferedConnection conn, string[] f)
        {
            string id = Decode(f[2]);
            RemoteTerm t;
            lock (TermGate) Terms.TryGetValue(id, out t);
            if (t == null) { conn.WriteLine("err\t" + Encode("unknown terminal " + id)); return; }
            try { KillTree(t.Process.Id); } catch { }
            conn.WriteLine("ok");
        }

        private static void HandleTermFree(BufferedConnection conn, string[] f)
        {
            string id = Decode(f[2]);
            RemoteTerm t = null;
            lock (TermGate) { if (Terms.TryGetValue(id, out t)) Terms.Remove(id); }
            if (t != null)
            {
                try { if (!t.Process.HasExited) KillTree(t.Process.Id); } catch { }
                try { t.Process.Dispose(); } catch { }
            }
            conn.WriteLine("ok");
        }

        private sealed class CaptureConnection : BufferedConnection
        {
            public string Response = "";
            public override void WriteLine(string line) { Response = line; }
        }

        private static void HandleRpc(TcpClient client, BufferedConnection conn)
        {
            conn.WriteLine("ok");
            object writeGate = new object();
            while (true)
            {
                string line;
                try { line = conn.ReadLine(); }
                catch { break; }
                if (line == null) break;
                string[] f = line.Split('\t');
                if (f.Length < 3) continue;
                string id = f[0];
                string[] opFields = new string[f.Length - 1];
                Array.Copy(f, 1, opFields, 0, opFields.Length);
                if (Decode(opFields[1]) != _token)
                {
                    lock (writeGate) conn.WriteLine(id + "\terr\t" + Encode("bad token"));
                    continue;
                }
                string[] capturedFields = opFields;
                Thread worker = new Thread(new ThreadStart(delegate
                {
                    CaptureConnection capture = new CaptureConnection();
                    try
                    {
                        RunRpcOp(capture, capturedFields);
                    }
                    catch (Exception ex)
                    {
                        capture.Response = "err\t" + Encode("rpc handler error: " + ex.Message);
                    }
                    lock (writeGate)
                    {
                        try { conn.WriteLine(id + "\t" + capture.Response); } catch { }
                    }
                }));
                worker.IsBackground = true;
                worker.Start();
            }
            try { client.Close(); } catch { }
        }

        private static void RunRpcOp(BufferedConnection conn, string[] f)
        {
            string op = f[0];
            switch (op)
            {
                case "ping":
                    conn.WriteLine("pong\t" + Process.GetCurrentProcess().Id);
                    return;
                case "hello":
                    HandleHello(conn);
                    return;
                case "grok.install":
                    HandleGrokInstall(conn);
                    return;
                case "run":
                    HandleRun(conn, f);
                    return;
                case "fs.exists":
                    conn.WriteLine("ok\t" + (File.Exists(Decode(f[2])) || Directory.Exists(Decode(f[2])) ? "1" : "0"));
                    return;
                case "fs.list":
                    HandleList(conn, Decode(f[2]));
                    return;
                case "fs.stat":
                    HandleStat(conn, Decode(f[2]));
                    return;
                case "fs.read":
                    HandleRead(conn, Decode(f[2]), int.Parse(f[3]));
                    return;
                case "fs.write":
                    HandleWrite(conn, Decode(f[2]), f[3]);
                    return;
                case "fs.append":
                    HandleAppend(conn, Decode(f[2]), f[3]);
                    return;
                case "fs.head":
                    HandleHead(conn, Decode(f[2]), int.Parse(f[3]));
                    return;
                case "fs.latest":
                    HandleLatest(conn, Decode(f[2]), Decode(f[3]), int.Parse(f[4]));
                    return;
                case "fs.mkdir":
                    Directory.CreateDirectory(Decode(f[2]));
                    conn.WriteLine("ok");
                    return;
                case "fs.move":
                    HandleMove(conn, Decode(f[2]), Decode(f[3]));
                    return;
                case "fs.delete":
                    HandleDelete(conn, Decode(f[2]));
                    return;
                case "fs.walk":
                    HandleWalk(conn, Decode(f[2]), int.Parse(f[3]));
                    return;
                case "term.start":
                    HandleTermStart(conn, f);
                    return;
                case "term.read":
                    HandleTermRead(conn, f);
                    return;
                case "term.kill":
                    HandleTermKill(conn, f);
                    return;
                case "term.free":
                    HandleTermFree(conn, f);
                    return;
                case "leader.ensure":
                    HandleLeaderEnsure(conn, f);
                    return;
                case "leader.stop":
                    HandleLeaderStop(conn, Decode(f[2]));
                    return;
                default:
                    conn.WriteLine("err\t" + Encode("unknown rpc op " + op));
                    return;
            }
        }

        private class BufferedConnection
        {
            private readonly NetworkStream _stream;
            private readonly byte[] _buf = new byte[65536];
            private int _pos;
            private int _len;

            public BufferedConnection(NetworkStream stream) { _stream = stream; }
            protected BufferedConnection() { }

            public string ReadLine()
            {
                MemoryStream ms = new MemoryStream();
                while (true)
                {
                    if (_pos >= _len)
                    {
                        _len = _stream.Read(_buf, 0, _buf.Length);
                        _pos = 0;
                        if (_len <= 0) return ms.Length == 0 ? null : Encoding.UTF8.GetString(ms.ToArray());
                    }
                    byte b = _buf[_pos++];
                    if (b == (byte)'\n') break;
                    if (b != (byte)'\r') ms.WriteByte(b);
                }
                return Encoding.UTF8.GetString(ms.ToArray());
            }

            public int ReadRaw(byte[] buffer, int offset, int count)
            {
                if (_pos < _len)
                {
                    int n = Math.Min(count, _len - _pos);
                    Buffer.BlockCopy(_buf, _pos, buffer, offset, n);
                    _pos += n;
                    return n;
                }
                return _stream.Read(buffer, offset, count);
            }

            public void WriteRaw(byte[] data, int offset, int count)
            {
                _stream.Write(data, offset, count);
                _stream.Flush();
            }

            public virtual void WriteLine(string line)
            {
                byte[] data = Encoding.UTF8.GetBytes(line + "\n");
                _stream.Write(data, 0, data.Length);
                _stream.Flush();
            }
        }
    }
}
""";
}
