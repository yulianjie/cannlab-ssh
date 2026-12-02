using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace CannlabTunnel {
  public sealed class NpuTarget {
    public const string PrepareCommand = "test -r /usr/local/bin/remote_tool.sh || exit 66; exec bash -ic 'exec bash /usr/local/bin/remote_tool.sh connect --no-sync'";
    public string Host { get; private set; }
    public string User { get; private set; }
    public string Id { get; private set; }
    public string Identity { get; private set; }
    public int Port { get; private set; }
    public static NpuTarget Parse(string output) {
      var fields = new Dictionary<string, string>(StringComparer.Ordinal);
      foreach (string line in (output ?? "").Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)) {
        Match m = Regex.Match(line, @"\A(HOST|USER|PORT|INSTANCE_ID|IDENTITY)=(.*)\z");
        if (!m.Success) continue;
        if (fields.ContainsKey(m.Groups[1].Value)) throw new IOException("NPU 连接信息重复，已取消连接。");
        fields.Add(m.Groups[1].Value, m.Groups[2].Value.Trim());
      }
      Func<string, string> get = key => fields.ContainsKey(key) ? fields[key] : "";
      string host = get("HOST"), user = get("USER"), id = get("INSTANCE_ID"), identity = get("IDENTITY");
      if (identity.Length > 1 && identity.StartsWith("\"") && identity.EndsWith("\"")) identity = identity.Substring(1, identity.Length - 2);
      IPAddress address; int port;
      if (!Regex.IsMatch(host, @"\A(?:[0-9]{1,3}\.){3}[0-9]{1,3}\z") || !IPAddress.TryParse(host, out address) || address.ToString() != host ||
          IPAddress.IsLoopback(address) || address.GetAddressBytes()[0] == 0 || address.GetAddressBytes()[0] >= 224 || host.StartsWith("169.254.") ||
          !Int32.TryParse(get("PORT"), out port) || port < 1 || port > 65535 || !Regex.IsMatch(user, @"\A[a-zA-Z0-9_-]{1,64}\z") ||
          !Regex.IsMatch(id, @"\A[a-zA-Z0-9_-]{1,64}\z") || !Regex.IsMatch(identity, @"\A/home/[a-zA-Z0-9_-]+/\.ssh/[a-zA-Z0-9_-]{1,100}\z"))
        throw new IOException("NPU 连接信息无效或不受支持。请在 CANNLab 确认配对环境。");
      return new NpuTarget { Host = host, Port = port, User = user, Id = id, Identity = identity };
    }
    public string Forward(int localPort, int cpuPort) {
      if (localPort < 1024 || localPort > 65535 || localPort == cpuPort) throw new ArgumentException("NPU 端口须在 1024–65535，且不能和 CPU 端口相同。");
      return "127.0.0.1:" + localPort + ":" + Host + ":" + Port;
    }
    static string Shell(string s) { return "'" + s.Replace("'", "'\"'\"'") + "'"; }
    public string TerminalCommand { get { return "exec ssh -tt -o BatchMode=yes -o StrictHostKeyChecking=accept-new " +
      "-o 'UserKnownHostsFile=~/.ssh/cannlab_npu_known_hosts' -o HostKeyAlias=cannlab-npu-" + Id +
      " -i " + Shell(Identity) + " -p " + Port + " -- " + Shell(User + "@" + Host); } }
    public string ReadIdentityCommand { get { string key = Shell(Identity); return "test -f " + key + " && test ! -L " + key +
      " && test -O " + key + " && head -c 16385 -- " + key; } }
  }

  public sealed class NpuBridge : IDisposable {
    readonly Backend backend;
    Process forward;
    string sessionDirectory;
    public string FixedKeyPath { get { return Path.Combine(backend.State, "npu", "identity"); } }
    public string FixedConfigPath { get { return Path.Combine(backend.State, "npu", "ssh-config"); } }
    public string ConfigPath { get; private set; }
    public string KeyPath { get; private set; }
    public string User { get; private set; }
    public int Port { get; private set; }
    public bool Running { get { return forward != null && !forward.HasExited && ConfigPath != null; } }
    public NpuBridge(Backend backend) { this.backend = backend; }
    static string Ssh { get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "OpenSSH", "ssh.exe"); } }
    static string CpuOptions(string config) { return "-F " + Backend.Quote(config) + " -o BatchMode=yes -o StrictHostKeyChecking=yes -o ConnectTimeout=8"; }
    static ProcessStartInfo Hidden(string args) { return new ProcessStartInfo(Ssh, args) {
      UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
      StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
    }; }
    static async Task<string> ReadBounded(StreamReader reader, int limit) {
      var result = new StringBuilder(); char[] buffer = new char[2048]; int size; bool overflow = false;
      while ((size = await reader.ReadAsync(buffer, 0, buffer.Length)) > 0) {
        if (result.Length + size > limit) overflow = true;
        else if (!overflow) result.Append(buffer, 0, size);
      }
      if (overflow) throw new IOException("NPU 命令输出超出预期。");
      return result.ToString();
    }
    async Task<string> Capture(string args, int timeout, int limit, string failure) {
      using (var process = new Process { StartInfo = Hidden(args) }) {
        process.Start();
        if (!backend.Job.Assign(process)) { TryKill(process); throw new IOException("无法托管 NPU SSH 子进程。"); }
        var output = ReadBounded(process.StandardOutput, limit);
        var error = ReadBounded(process.StandardError, 65536);
        var exit = Task.Run(() => process.WaitForExit());
        var all = Task.WhenAll(output, error, exit);
        if (await Task.WhenAny(all, Task.Delay(timeout)) != all) {
          TryKill(process); try { await all; } catch { }
          throw new TimeoutException(failure + "（超时）");
        }
        await all;
        if (process.ExitCode != 0) throw new IOException(failure + "（退出码 " + process.ExitCode + "）");
        return await output;
      }
    }
    static void TryKill(Process p) { try { if (!p.HasExited) p.Kill(); } catch { } }
    static void AtomicWrite(string file, string contents) {
      if (File.Exists(file) && (File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0) throw new IOException("NPU 凭据路径不能是链接。");
      string temp = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
      try {
        File.WriteAllText(temp, contents, new UTF8Encoding(false));
        if (File.Exists(file)) File.Replace(temp, file, null); else File.Move(temp, file);
      } finally { if (File.Exists(temp)) File.Delete(temp); }
    }
    string SshConfiguration(NpuTarget target, int localPort, string keyPath) {
      Func<string, string> path = value => "\"" + value.Replace('\\', '/').Replace("\"", "") + "\"";
      return String.Join("\n", new[] { "Host cannlab-npu", "    HostName 127.0.0.1", "    Port " + localPort,
        "    User " + target.User, "    IdentityFile " + path(keyPath), "    IdentitiesOnly yes", "    PreferredAuthentications publickey",
        "    PasswordAuthentication no", "    KbdInteractiveAuthentication no", "    HostKeyAlias cannlab-npu-" + target.Id,
        "    UserKnownHostsFile " + path(Path.Combine(backend.State, "npu_known_hosts")), "    StrictHostKeyChecking accept-new", "" });
    }
    void CleanupCandidate() {
      if (sessionDirectory == null) return;
      foreach (string name in new[] { "identity", "ssh-config" }) {
        try { File.Delete(Path.Combine(sessionDirectory, name)); } catch { }
      }
      try { Directory.Delete(sessionDirectory, false); } catch { }
      sessionDirectory = null;
    }
    async Task<int> CheckCpu() {
      var state = await Task.Run(() => backend.Status());
      var profile = Json.Read(backend.ProfilePath);
      string id = Json.String(profile, "devEnvId");
      int port = state == null ? 0 : Json.Int(state, "port");
      if (String.IsNullOrEmpty(id) || state == null || !Json.Bool(state, "connected") || port <= 0 || id != Json.String(state, "devEnvId") ||
          Json.String(profile, "username") != Json.String(state, "username")) throw new IOException("请先连接当前配对 CPU 隧道。");
      backend.EnsureSshConfig(port); return port;
    }
    async Task<NpuTarget> Prepare() {
      string output = await Capture(CpuOptions(backend.SshConfigPath) + " -n -T cannlab-tunnel " + Backend.Quote(NpuTarget.PrepareCommand),
        180000, 65536, "无法准备配对 NPU，请在 CANNLab 检查 NPU 状态");
      return NpuTarget.Parse(output);
    }
    public async Task OpenTerminal() {
      await CheckCpu();
      if (Running) {
        Process.Start(new ProcessStartInfo(Ssh, "-F " + Backend.Quote(ConfigPath) + " cannlab-npu") { UseShellExecute = true });
        return;
      }
      NpuTarget target = await Prepare();
      Process.Start(new ProcessStartInfo(Ssh, CpuOptions(backend.SshConfigPath) + " -tt cannlab-tunnel " + Backend.Quote(target.TerminalCommand)) { UseShellExecute = true });
    }
    static void RequireFreePort(int port) {
      var listener = new TcpListener(IPAddress.Loopback, port);
      try { listener.ExclusiveAddressUse = true; listener.Start(); }
      catch (SocketException) { throw new IOException("本机 NPU 端口已被占用，请换一个端口。"); }
      finally { listener.Stop(); }
    }
    public async Task Start(int localPort) {
      if (Running) return;
      Stop();
      int cpuPort = await CheckCpu();
      if (localPort < 1024 || localPort > 65535 || localPort == cpuPort) throw new ArgumentException("NPU 端口须在 1024–65535，且不能和 CPU 端口相同。");
      RequireFreePort(localPort);
      NpuTarget target = await Prepare();
      await OpenMapping(target, localPort, cpuPort);
    }
    async Task OpenMapping(NpuTarget target, int localPort, int cpuPort) {
      string route = target.Forward(localPort, cpuPort);
      try {
        string key = await Capture(CpuOptions(backend.SshConfigPath) + " -n -T cannlab-tunnel " + Backend.Quote(target.ReadIdentityCommand),
          15000, 16384, "无法从 CPU 读取当前 NPU 私钥");
        if (!Regex.IsMatch(key.Trim(), @"\A-----BEGIN (OPENSSH |RSA |EC )?PRIVATE KEY-----\s+[A-Za-z0-9+/=\r\n]+\s+-----END (OPENSSH |RSA |EC )?PRIVATE KEY-----\z"))
          throw new IOException("CPU 返回的 NPU 密钥格式无效。");
        string fixedDirectory = Path.GetDirectoryName(FixedKeyPath);
        if (Directory.Exists(fixedDirectory) && (File.GetAttributes(fixedDirectory) & FileAttributes.ReparsePoint) != 0)
          throw new IOException("NPU 凭据目录不能是链接。");
        var acl = new DirectorySecurity(); acl.SetAccessRuleProtection(true, false);
        using (var identity = WindowsIdentity.GetCurrent()) acl.AddAccessRule(new FileSystemAccessRule(identity.User, FileSystemRights.FullControl,
          InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        Directory.CreateDirectory(fixedDirectory, acl);
        new DirectoryInfo(fixedDirectory).SetAccessControl(acl);
        sessionDirectory = Path.Combine(fixedDirectory, ".candidate-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(sessionDirectory, acl);
        string candidateKey = Path.Combine(sessionDirectory, "identity");
        string config = Path.Combine(sessionDirectory, "ssh-config");
        File.WriteAllText(candidateKey, key, new UTF8Encoding(false));
        File.WriteAllText(config, SshConfiguration(target, localPort, candidateKey), new UTF8Encoding(false));
        forward = new Process { StartInfo = Hidden(CpuOptions(backend.SshConfigPath) + " -n -N -T -o ExitOnForwardFailure=yes" +
          " -o ServerAliveInterval=15 -o ServerAliveCountMax=2 -L " + Backend.Quote(route) + " cannlab-tunnel") };
        forward.OutputDataReceived += (sender, e) => {}; forward.ErrorDataReceived += (sender, e) => {};
        forward.Start(); if (!backend.Job.Assign(forward)) throw new IOException("无法托管 NPU 转发进程。");
        forward.BeginOutputReadLine(); forward.BeginErrorReadLine();
        await Task.Delay(400);
        if (forward.HasExited) throw new IOException("NPU 端口映射未启动，请检查 CPU 隧道或端口占用。");
        await Capture("-n -T -F " + Backend.Quote(config) + " -o BatchMode=yes -o ConnectTimeout=8 cannlab-npu true", 12000, 4096, "NPU 端口的公钥登录验证失败");
        if (forward.HasExited) throw new IOException("NPU 转发已经断开。");
        AtomicWrite(FixedKeyPath, key);
        AtomicWrite(FixedConfigPath, SshConfiguration(target, localPort, FixedKeyPath));
        Port = localPort; User = target.User; KeyPath = FixedKeyPath; ConfigPath = FixedConfigPath;
      } catch { Stop(); throw; }
      finally { CleanupCandidate(); }
    }
    public void Stop() {
      if (forward != null) { TryKill(forward); forward.Dispose(); forward = null; }
      CleanupCandidate();
      // Keep verified credentials at a stable path for saved third-party sessions.
      ConfigPath = KeyPath = User = null; Port = 0;
    }
    public void Dispose() { Stop(); }
  }

  public sealed class NpuForm : DpiForm {
    readonly NpuBridge bridge;
    readonly string settingsPath;
    readonly PortInput port = new PortInput();
    readonly TextBox info = new TextBox();
    readonly Label status = new Label();
    readonly Button terminal = new DpiButton(), map = new DpiButton(), stop = new DpiButton(), copy = new DpiButton(), close = new DpiButton();
    readonly bool connected;
    bool busy;
    public NpuForm(Backend backend, bool connected, int cpuPort) {
      bridge = backend.Npu; this.connected = connected; settingsPath = Path.Combine(backend.Root, "npu-settings.json");
      Text = "NPU 终端与端口映射"; ClientSize = new Size(640, 338); StartPosition = FormStartPosition.CenterParent;
      FormBorderStyle = FormBorderStyle.FixedDialog; MaximizeBox = false; MinimizeBox = false;
      AutoScaleMode = AutoScaleMode.None; Font = new Font("Microsoft YaHei UI", 9F); BackColor = Color.FromArgb(245, 247, 252);
      LabelAt("同时连接 CPU 和配对 NPU", 20, 18, 590, 31, true);
      LabelAt("CPU：127.0.0.1:" + cpuPort + "  ·  NPU 通过 CPU 转发，可单独启停映射。", 20, 55, 598, 27);
      LabelAt("NPU 本机端口", 20, 94, 105, 24); port.SetBounds(132, 91, 112, 28); port.Minimum = 1024; port.Maximum = 65535;
      int savedPort = Json.Int(Json.Read(settingsPath), "port", cpuPort == 34023 ? 34024 : 34023);
      port.Value = bridge.Running ? bridge.Port : savedPort >= 1024 && savedPort <= 65535 ? savedPort : 34023; Controls.Add(port);
      ButtonAt(terminal, "打开 NPU 终端", 20, 131, 144, async (s, e) => await DoAction(false));
      ButtonAt(map, "启用映射…", 174, 131, 124, async (s, e) => await DoAction(true));
      ButtonAt(stop, "停止映射", 308, 131, 118, (s, e) => { bridge.Stop(); Render("NPU 映射已停止。"); });
      ButtonAt(copy, "复制 SSH 命令", 436, 131, 184, (s, e) => {
        if (!bridge.Running) return;
        Clipboard.SetText("ssh -F " + Backend.Quote(bridge.ConfigPath.Replace('\\', '/')) + " cannlab-npu"); status.Text = "已复制 NPU SSH 命令。";
      });
      info.SetBounds(20, 178, 600, 78); info.Multiline = true; info.ReadOnly = true; info.ScrollBars = ScrollBars.Vertical; Controls.Add(info);
      status.SetBounds(20, 268, 600, 24); status.AutoEllipsis = true; Controls.Add(status);
      ButtonAt(close, "关闭", 500, 298, 120, (s, e) => Close());
      FormClosing += (s, e) => { if (busy) e.Cancel = true; };
      var health = new System.Windows.Forms.Timer { Interval = 1000 };
      health.Tick += (s, e) => {
        if (!busy && bridge.KeyPath != null && !bridge.Running) { bridge.Stop(); Render("NPU 映射已断开，可重新启用。"); }
      };
      FormClosed += (s, e) => health.Dispose(); health.Start();
      Render(connected ? "打开终端或启用映射不会同步文件。" : "请先连接 CPU 隧道。");
      CompleteDpiLayout();
    }
    void LabelAt(string text, int x, int y, int w, int h, bool bold = false) {
      var label = new Label { Text = text }; label.SetBounds(x, y, w, h);
      if (bold) label.Font = new Font(Font.FontFamily, 15F, FontStyle.Bold); Controls.Add(label);
    }
    void ButtonAt(Button b, string text, int x, int y, int w, EventHandler click) { b.Text = text; b.SetBounds(x, y, w, 32); b.Click += click; Controls.Add(b); }
    void Render(string text) {
      bool running = bridge.Running;
      port.Enabled = !busy && !running; terminal.Enabled = !busy && connected; map.Enabled = !busy && connected && !running;
      stop.Enabled = copy.Enabled = !busy && running; close.Enabled = !busy;
      info.Text = running ? "主机：127.0.0.1    端口：" + bridge.Port + "    用户：" + bridge.User +
        "\r\n私钥文件：" + bridge.KeyPath : "NPU 映射未启用。启用后沿用固定私钥路径：\r\n" + bridge.FixedKeyPath;
      status.Text = text;
    }
    async Task DoAction(bool mapping) {
      if (busy || !connected) return;
      if ((mapping || !bridge.Running) && MessageBox.Show(this, mapping ?
          "将准备配对 NPU（如已关机可能开机），并将通过验证的 NPU 私钥保存到本机固定受限目录，供 SSH 客户端使用。停止映射后仍保留该文件。不会同步文件。" :
          "将准备配对 NPU（如已关机可能开机），并通过 CPU 打开终端。不会同步文件。",
          mapping ? "确认启用 NPU 映射" : "确认打开 NPU 终端", MessageBoxButtons.OKCancel, MessageBoxIcon.Information, MessageBoxDefaultButton.Button2) != DialogResult.OK) return;
      busy = true; Render("正在准备 NPU 连接，请等待…");
      string result;
      try {
        if (mapping) {
          await bridge.Start((int)port.Value);
          try { Json.Write(settingsPath, new { port = (int)port.Value }); } catch { }
          result = "映射已启动，公钥登录验证通过。";
        } else { await bridge.OpenTerminal(); result = "已打开 NPU 终端。"; }
      } catch (Exception error) { result = error.Message; }
      finally { busy = false; }
      Render(result);
    }
  }
}
