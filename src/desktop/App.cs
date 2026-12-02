using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using Microsoft.Win32;

[assembly: AssemblyTitle("CANNLab Tunnel")]
[assembly: AssemblyDescription("Standalone Windows SSH tunnel and system tray manager")]
[assembly: AssemblyVersion("1.1.11.0")]
[assembly: AssemblyFileVersion("1.1.11.0")]

namespace CannlabTunnel {
  public sealed class Settings {
    public int Port = 34022;
    public bool AutoConnect = true;
    public bool CloseToTray = true;
    public bool StartInTray = false;
  }
  public sealed class Result {
    public int Code;
    public string Output;
    public string Error;
  }
  public sealed class EnvironmentChoice {
    public string Id;
    public string Name;
    public int Status;
    public override string ToString() { return Name + (Status == 2 ? "" : " · 未运行"); }
  }
  public static class Json {
    public static readonly JavaScriptSerializer Serializer = new JavaScriptSerializer();
    public static Dictionary<string, object> Read(string file) {
      try { return Serializer.Deserialize<Dictionary<string, object>>(File.ReadAllText(file, Encoding.UTF8)); }
      catch { return new Dictionary<string, object>(); }
    }
    public static string String(Dictionary<string, object> value, string key, string fallback = "") {
      object item; return value.TryGetValue(key, out item) && item != null ? Convert.ToString(item) : fallback;
    }
    public static int Int(Dictionary<string, object> value, string key, int fallback = 0) {
      int result; return Int32.TryParse(String(value, key), out result) ? result : fallback;
    }
    public static bool Bool(Dictionary<string, object> value, string key) {
      bool result; return Boolean.TryParse(String(value, key), out result) && result;
    }
    public static void Write(string file, object value) {
      string temp = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
      File.WriteAllText(temp, Serializer.Serialize(value), new UTF8Encoding(false));
      if (File.Exists(file)) File.Replace(temp, file, null); else File.Move(temp, file);
    }
  }
  public static class Startup {
    const string Key = @"Software\Microsoft\Windows\CurrentVersion\Run";
    const string Name = "CANNLabTunnel";
    public static string Command { get { return "\"" + Application.ExecutablePath + "\" --tray"; } }
    public static bool Enabled {
      get {
        using (RegistryKey key = Registry.CurrentUser.OpenSubKey(Key)) {
          return key != null && String.Equals(Convert.ToString(key.GetValue(Name)), Command, StringComparison.OrdinalIgnoreCase);
        }
      }
    }
    public static void Set(bool enabled) {
      using (RegistryKey key = Registry.CurrentUser.CreateSubKey(Key)) {
        if (enabled) key.SetValue(Name, Command, RegistryValueKind.String);
        else {
          string current = Convert.ToString(key.GetValue(Name));
          if (String.Equals(current, Command, StringComparison.OrdinalIgnoreCase)) key.DeleteValue(Name, false);
        }
      }
    }
  }
  public sealed class ChildJob : IDisposable {
    IntPtr handle;
    [StructLayout(LayoutKind.Sequential)] struct BasicLimits {
      public Int64 PerProcessUserTimeLimit, PerJobUserTimeLimit;
      public UInt32 LimitFlags;
      public UIntPtr MinimumWorkingSetSize, MaximumWorkingSetSize;
      public UInt32 ActiveProcessLimit;
      public UIntPtr Affinity;
      public UInt32 PriorityClass, SchedulingClass;
    }
    [StructLayout(LayoutKind.Sequential)] struct IoCounters { public UInt64 ReadOperationCount, WriteOperationCount, OtherOperationCount, ReadTransferCount, WriteTransferCount, OtherTransferCount; }
    [StructLayout(LayoutKind.Sequential)] struct ExtendedLimits {
      public BasicLimits BasicLimitInformation;
      public IoCounters IoInfo;
      public UIntPtr ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemoryUsed, PeakJobMemoryUsed;
    }
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern IntPtr CreateJobObject(IntPtr security, string name);
    [DllImport("kernel32.dll")] static extern bool SetInformationJobObject(IntPtr job, int informationClass, IntPtr information, uint length);
    [DllImport("kernel32.dll")] static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr handle);
    public ChildJob() {
      handle = CreateJobObject(IntPtr.Zero, null);
      if (handle == IntPtr.Zero) return;
      ExtendedLimits limits = new ExtendedLimits(); limits.BasicLimitInformation.LimitFlags = 0x2000;
      int size = Marshal.SizeOf(limits); IntPtr pointer = Marshal.AllocHGlobal(size);
      try {
        Marshal.StructureToPtr(limits, pointer, false);
        if (!SetInformationJobObject(handle, 9, pointer, (uint)size)) { CloseHandle(handle); handle = IntPtr.Zero; }
      } finally { Marshal.FreeHGlobal(pointer); }
    }
    public bool Assign(Process process) { return handle != IntPtr.Zero && AssignProcessToJobObject(handle, process.Handle); }
    public void Dispose() { if (handle != IntPtr.Zero) { CloseHandle(handle); handle = IntPtr.Zero; } }
  }
  public sealed class Backend : IDisposable {
    public readonly NpuBridge Npu;
    public static string DefaultRoot { get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "CANNLabTunnel"); } }
    public readonly string Root, State, Runtime;
    public readonly bool IsCustomDataRoot;
    public readonly ChildJob Job = new ChildJob();
    public Process TunnelProcess;
    public volatile string LastTunnelError;
    public Action<string> Log;
    public Backend(string overrideRoot) {
      IsCustomDataRoot = !String.IsNullOrEmpty(overrideRoot);
      Root = String.IsNullOrEmpty(overrideRoot) ? DefaultRoot : Path.GetFullPath(overrideRoot);
      State = Path.Combine(Root, ".state"); Runtime = Path.Combine(Root, "runtime", BuildResources.BuildId);
      Npu = new NpuBridge(this);
    }
    public string SettingsPath { get { return Path.Combine(Root, "settings.json"); } }
    public string ProfilePath { get { return Path.Combine(State, "profile.json"); } }
    public bool Configured { get { return File.Exists(ProfilePath) && File.Exists(Path.Combine(State, "auth.dpapi")); } }
    public string SshConfigPath { get { return Path.Combine(State, "ssh-config"); } }
    public void EnsureSshConfig(int port) {
      Dictionary<string, object> profile = Json.Read(ProfilePath);
      string id = Json.String(profile, "devEnvId"), user = Json.String(profile, "username"), key = Json.String(profile, "identityFile");
      if (!System.Text.RegularExpressions.Regex.IsMatch(id, "^[a-zA-Z0-9_-]+$") || !System.Text.RegularExpressions.Regex.IsMatch(user, "^[a-zA-Z0-9_-]+$") || !File.Exists(key))
        throw new IOException("SSH 环境配置不完整，请重新选择云环境。");
      if (port < 1024 || port > 65535) throw new IOException("SSH 端口无效。");
      Func<string, string> quote = path => "\"" + path.Replace('\\', '/').Replace("\"", "") + "\"";
      string text = String.Join("\n", new[] { "Host cannlab-tunnel", "    HostName 127.0.0.1", "    Port " + port,
        "    User " + user, "    IdentityFile " + quote(key), "    IdentitiesOnly yes", "    PreferredAuthentications publickey",
        "    PasswordAuthentication no", "    KbdInteractiveAuthentication no", "    HostKeyAlias cannlab-" + id,
        "    UserKnownHostsFile " + quote(Path.Combine(State, "known_hosts")), "    StrictHostKeyChecking accept-new",
        "    ServerAliveInterval 30", "    ServerAliveCountMax 3", "" });
      string temp = SshConfigPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
      File.WriteAllText(temp, text, new UTF8Encoding(false));
      if (File.Exists(SshConfigPath)) File.Replace(temp, SshConfigPath, null); else File.Move(temp, SshConfigPath);
    }
    public void Initialize() {
      Directory.CreateDirectory(Root);
      DirectorySecurity security = new DirectorySecurity(); security.SetAccessRuleProtection(true, false);
      security.AddAccessRule(new FileSystemAccessRule(WindowsIdentity.GetCurrent().User, FileSystemRights.FullControl, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
      security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), FileSystemRights.FullControl, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
      new DirectoryInfo(Root).SetAccessControl(security);
      Directory.CreateDirectory(State); Directory.CreateDirectory(Runtime);
      Extract("node.gz", "node.exe", BuildResources.NodeHash, true);
      Extract("tunnel.cjs", "tunnel.cjs", BuildResources.BackendHash, false);
      Extract("dpapi.ps1", "dpapi.ps1", BuildResources.DpapiHash, false);
      Extract("node-license.txt", "NODE-LICENSE.txt", null, false);
      Extract("ws-license.txt", "WS-LICENSE.txt", null, false);
      if (!IsCustomDataRoot) { MigrateAppData(); MigrateLegacy(); }
    }
    void Extract(string name, string file, string hash, bool compressed) {
      string destination = Path.Combine(Runtime, file);
      if (File.Exists(destination) && (hash == null || Hash(destination) == hash)) return;
      string temp = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
      using (Stream resource = Assembly.GetExecutingAssembly().GetManifestResourceStream(name)) {
        if (resource == null) throw new IOException("程序资源不完整：" + name);
        using (FileStream output = File.Create(temp)) {
          if (compressed) using (GZipStream gzip = new GZipStream(resource, CompressionMode.Decompress)) gzip.CopyTo(output);
          else resource.CopyTo(output);
        }
      }
      if (hash != null && Hash(temp) != hash) { File.Delete(temp); throw new IOException("运行时校验失败：" + file); }
      if (File.Exists(destination)) File.Replace(temp, destination, null); else File.Move(temp, destination);
    }
    public static string Hash(string file) {
      using (SHA256 sha = SHA256.Create()) using (Stream stream = File.OpenRead(file)) return BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", "").ToLowerInvariant();
    }
    void MigrateLegacy() {
      if (File.Exists(ProfilePath)) return;
      string old = Path.Combine(Path.GetDirectoryName(Application.ExecutablePath), "cannlab-tunnel", ".state");
      if (!File.Exists(Path.Combine(old, "profile.json"))) return;
      Dictionary<string, object> profile = Json.Read(Path.Combine(old, "profile.json"));
      string id = Json.String(profile, "devEnvId");
      if (!System.Text.RegularExpressions.Regex.IsMatch(id, "^[a-zA-Z0-9_-]+$")) return;
      string oldKey = Path.Combine(old, "keys", id);
      if (!File.Exists(oldKey) || !File.Exists(Path.Combine(old, "auth.dpapi"))) return;
      string keys = Path.Combine(State, "keys"); Directory.CreateDirectory(keys);
      File.Copy(oldKey, Path.Combine(keys, id), true);
      foreach (string name in new[] { "auth.dpapi", "gateway.dpapi", "known_hosts" }) {
        string source = Path.Combine(old, name); if (File.Exists(source)) File.Copy(source, Path.Combine(State, name), true);
      }
      profile["identityFile"] = Path.Combine(keys, id); Json.Write(ProfilePath, profile);
    }
    void MigrateAppData() {
      if (File.Exists(ProfilePath)) return;
      string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
      List<string> candidates = new List<string>();
      string packages = Path.Combine(local, "Packages");
      if (Directory.Exists(packages)) {
        foreach (string package in Directory.GetDirectories(packages, "OpenAI.Codex_*"))
          candidates.Add(Path.Combine(package, "LocalCache", "Local", "CANNLabTunnel"));
      }
      candidates.Add(Path.Combine(local, "CANNLabTunnel"));
      foreach (string oldRoot in candidates) {
        string oldState = Path.Combine(oldRoot, ".state");
        Dictionary<string, object> profile = Json.Read(Path.Combine(oldState, "profile.json"));
        string id = Json.String(profile, "devEnvId");
        if (!System.Text.RegularExpressions.Regex.IsMatch(id, "^[a-zA-Z0-9_-]+$") || !File.Exists(Path.Combine(oldState, "auth.dpapi"))) continue;
        string oldKey = Path.Combine(oldState, "keys", id);
        if (!File.Exists(oldKey)) continue;
        string keys = Path.Combine(State, "keys"); Directory.CreateDirectory(keys);
        File.Copy(oldKey, Path.Combine(keys, id), false);
        foreach (string file in new[] { "auth.dpapi", "gateway.dpapi", "known_hosts" }) {
          string source = Path.Combine(oldState, file); if (File.Exists(source)) File.Copy(source, Path.Combine(State, file), false);
        }
        profile["identityFile"] = Path.Combine(keys, id); Json.Write(ProfilePath, profile);
        string oldSettings = Path.Combine(oldRoot, "settings.json");
        if (File.Exists(oldSettings) && !File.Exists(SettingsPath)) File.Copy(oldSettings, SettingsPath, false);
        return;
      }
    }
    public Settings ReadSettings() {
      try {
        Settings settings = Json.Serializer.Deserialize<Settings>(File.ReadAllText(SettingsPath, Encoding.UTF8));
        if (settings.Port < 1024 || settings.Port > 65535) settings.Port = 34022;
        return settings;
      } catch { return new Settings { AutoConnect = !IsCustomDataRoot }; }
    }
    ProcessStartInfo Command(params string[] arguments) {
      string command = "--disable-warning=ExperimentalWarning " + Quote(Path.Combine(Runtime, "tunnel.cjs"));
      foreach (string argument in arguments) command += " " + Quote(argument);
      ProcessStartInfo info = new ProcessStartInfo(Path.Combine(Runtime, "node.exe"), command);
      info.UseShellExecute = false; info.CreateNoWindow = true; info.WindowStyle = ProcessWindowStyle.Hidden;
      info.RedirectStandardOutput = true; info.RedirectStandardError = true;
      info.StandardOutputEncoding = Encoding.UTF8; info.StandardErrorEncoding = Encoding.UTF8;
      info.WorkingDirectory = Runtime;
      info.EnvironmentVariables["CANNLAB_TUNNEL_DIR"] = Runtime;
      info.EnvironmentVariables["CANNLAB_STATE_DIR"] = State;
      return info;
    }
    public static string Quote(string value) {
      StringBuilder quoted = new StringBuilder("\""); int slashes = 0;
      foreach (char character in value) {
        if (character == '\\') { slashes++; continue; }
        if (character == '"') { quoted.Append('\\', slashes * 2 + 1); quoted.Append('"'); }
        else { quoted.Append('\\', slashes); quoted.Append(character); }
        slashes = 0;
      }
      quoted.Append('\\', slashes * 2); quoted.Append('"'); return quoted.ToString();
    }
    public async Task<Result> RunCommand(params string[] arguments) {
      using (Process process = new Process()) {
        process.StartInfo = Command(arguments); process.Start(); Job.Assign(process);
        Task<string> stdout = process.StandardOutput.ReadToEndAsync(), stderr = process.StandardError.ReadToEndAsync();
        await Task.Run(() => process.WaitForExit());
        return new Result { Code = process.ExitCode, Output = await stdout, Error = await stderr };
      }
    }
    public Process StartTunnel(int port) {
      LastTunnelError = null;
      Process process = new Process(); process.StartInfo = Command("run", "--port", port.ToString()); process.EnableRaisingEvents = true;
      process.OutputDataReceived += (sender, e) => { if (e.Data != null && Log != null) Log(e.Data); };
      process.ErrorDataReceived += (sender, e) => {
        if (String.IsNullOrWhiteSpace(e.Data)) return;
        LastTunnelError = e.Data;
        if (Log != null) Log(e.Data);
      };
      process.Start(); Job.Assign(process); process.BeginOutputReadLine(); process.BeginErrorReadLine();
      TunnelProcess = process; return process;
    }
    string ControlToken() {
      byte[] bytes = ProtectedData.Unprotect(File.ReadAllBytes(Path.Combine(State, "control.dpapi")), null, DataProtectionScope.CurrentUser);
      try { return Json.String(Json.Serializer.Deserialize<Dictionary<string, object>>(Encoding.UTF8.GetString(bytes)), "token"); }
      finally { Array.Clear(bytes, 0, bytes.Length); }
    }
    public Dictionary<string, object> Control(string endpoint) {
      Dictionary<string, object> session = Json.Read(Path.Combine(State, "session.json"));
      int port = Json.Int(session, "controlPort"); if (port <= 0 || port > 65535) return null;
      string token = ControlToken(); if (String.IsNullOrEmpty(token)) return null;
      HttpWebRequest request = (HttpWebRequest)WebRequest.Create("http://127.0.0.1:" + port + endpoint);
      request.Proxy = null; request.Method = "POST"; request.Headers["Authorization"] = "Bearer " + token;
      request.ContentLength = 0; request.Timeout = 2500; request.ReadWriteTimeout = 2500;
      using (WebResponse response = request.GetResponse()) using (StreamReader reader = new StreamReader(response.GetResponseStream(), Encoding.UTF8)) {
        Dictionary<string, object> value = Json.Serializer.Deserialize<Dictionary<string, object>>(reader.ReadToEnd());
        if (endpoint == "/status" && Json.Int(value, "pid") != Json.Int(session, "pid")) return null;
        return value;
      }
    }
    public Dictionary<string, object> Status() { try { return Control("/status"); } catch { return null; } }
    public async Task StopTunnel() {
      Npu.Stop();
      try { await Task.Run(() => Control("/stop")); } catch { }
      Process process = TunnelProcess;
      if (process != null) {
        await Task.Run(() => { try { if (!process.WaitForExit(5000)) process.Kill(); } catch { } });
        process.Dispose(); TunnelProcess = null;
      }
    }
    public void Dispose() { Npu.Dispose(); Job.Dispose(); if (TunnelProcess != null) TunnelProcess.Dispose(); }
  }
  public class MainForm : DpiForm {
    readonly Backend backend;
    Settings settings;
    readonly bool trayStart;
    readonly bool suppressAutoConnect;
    SyncForm syncWindow;
    NpuForm npuWindow;
    readonly NotifyIcon tray = new NotifyIcon();
    readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer();
    readonly Dictionary<string, Icon> icons = new Dictionary<string, Icon>();
    readonly Label status = new Label(), detail = new Label(), endpoint = new Label(), authStatus = new Label();
    readonly PortInput port = new PortInput();
    readonly DpiComboBox environments = new DpiComboBox();
    readonly DpiCheckBox startup = new DpiCheckBox(), autoConnect = new DpiCheckBox(), closeToTray = new DpiCheckBox();
    readonly Button start = new DpiButton(), stop = new DpiButton(), save = new DpiButton(), ssh = new DpiButton(), copy = new DpiButton(), login = new DpiButton(), import = new DpiButton(), refresh = new DpiButton();
    readonly TextBox log = new TextBox();
    ToolStripMenuItem trayStartItem, trayStopItem;
    bool initialized, busy, closing, hideNotice, desiredRunning, polling, currentRunning, currentConnected, hidingWindow, restoringWindow, showRequested;
    int activePort = 34022;
    string blockedReason;
    int retryCount;
    DateTime nextRetry;
    readonly Color Purple = Color.FromArgb(100, 78, 223), Ink = Color.FromArgb(30, 40, 65), Muted = Color.FromArgb(100, 112, 137);
    public MainForm(Backend value, bool hidden, bool suppressAutoConnect = false) {
      backend = value; trayStart = hidden; this.suppressAutoConnect = suppressAutoConnect; backend.Log = AppendLog;
      Text = "CANNLab Tunnel"; ClientSize = new Size(620, 670);
      AutoScaleMode = AutoScaleMode.None; Font = new Font("Microsoft YaHei UI", 9F); BackColor = Color.FromArgb(245, 247, 252);
      FormBorderStyle = FormBorderStyle.FixedSingle;
      StartPosition = FormStartPosition.CenterScreen; MaximizeBox = false;
      using (Stream resource = Assembly.GetExecutingAssembly().GetManifestResourceStream("app.ico")) Icon = new Icon(resource);
      BuildIcons(); BuildUi(); BuildTray();
      CompleteDpiLayout();
      timer.Interval = 3000; timer.Tick += async (sender, e) => await Poll();
      Shown += async (sender, e) => await Initialize();
      Resize += (sender, e) => { if (initialized && !hidingWindow && !restoringWindow && WindowState == FormWindowState.Minimized) HideToTray(); };
      FormClosing += async (sender, e) => {
        if (closing) return;
        if (e.CloseReason == CloseReason.UserClosing && settings != null && settings.CloseToTray) { e.Cancel = true; HideToTray(); return; }
        e.Cancel = true; await ExitApp();
      };
      if (trayStart) { ShowInTaskbar = false; WindowState = FormWindowState.Minimized; }
    }
    void BuildIcons() {
      icons["online"] = DrawIcon(Color.FromArgb(33, 164, 107));
      icons["waiting"] = DrawIcon(Color.FromArgb(240, 174, 41));
      icons["offline"] = DrawIcon(Color.FromArgb(133, 146, 164));
    }
    [DllImport("user32.dll")] static extern bool DestroyIcon(IntPtr icon);
    Icon DrawIcon(Color dot) {
      using (Bitmap image = new Bitmap(32, 32)) using (Graphics g = Graphics.FromImage(image)) {
        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias; g.Clear(Color.Transparent);
        using (Brush background = new SolidBrush(Purple)) g.FillEllipse(background, 1, 1, 30, 30);
        using (Pen line = new Pen(Color.White, 2.4F)) {
          line.StartCap = System.Drawing.Drawing2D.LineCap.Round; line.EndCap = System.Drawing.Drawing2D.LineCap.Round;
          g.DrawLines(line, new[] { new Point(9, 9), new Point(5, 14), new Point(9, 19) });
          g.DrawLines(line, new[] { new Point(22, 9), new Point(26, 14), new Point(22, 19) });
          g.DrawLine(line, 12, 12, 20, 12); g.DrawLine(line, 12, 17, 20, 17);
        }
        using (Brush outline = new SolidBrush(Color.White)) g.FillEllipse(outline, 20, 20, 12, 12);
        using (Brush brush = new SolidBrush(dot)) g.FillEllipse(brush, 22, 22, 8, 8);
        IntPtr handle = image.GetHicon(); try { return (Icon)Icon.FromHandle(handle).Clone(); } finally { DestroyIcon(handle); }
      }
    }
    Label LabelAt(Control parent, string text, int x, int y, int width, int height, float size, Color color, bool bold = false) {
      Label label = new Label { Text = text, Location = new Point(x, y), Size = new Size(width, height), ForeColor = color, BackColor = Color.Transparent,
        Font = new Font("Microsoft YaHei UI", size, bold ? FontStyle.Bold : FontStyle.Regular), AutoEllipsis = true };
      parent.Controls.Add(label); return label;
    }
    Button ButtonAt(Control parent, Button button, string text, int x, int y, int width, bool primary = false) {
      button.Text = text; button.SetBounds(x, y, width, 36); button.FlatStyle = FlatStyle.Flat;
      button.FlatAppearance.BorderColor = primary ? Purple : Color.FromArgb(217, 223, 235);
      button.BackColor = primary ? Purple : Color.White; button.ForeColor = primary ? Color.White : Ink;
      button.Cursor = Cursors.Hand; parent.Controls.Add(button); return button;
    }
    Panel Card(int y, int height) { Panel panel = new Panel { Location = new Point(24, y), Size = new Size(572, height), BackColor = Color.White }; Controls.Add(panel); return panel; }
    void BuildUi() {
      Image logoImage;
      using (Stream resource = Assembly.GetExecutingAssembly().GetManifestResourceStream("app.png"))
      using (Image image = Image.FromStream(resource)) logoImage = new Bitmap(image);
      PictureBox logo = new PictureBox { Image = logoImage, Location = new Point(25, 25), Size = new Size(44, 44), SizeMode = PictureBoxSizeMode.Zoom }; Controls.Add(logo);
      LabelAt(this, "CANNLab Tunnel", 82, 22, 249, 32, 18F, Ink, true);
      LabelAt(this, "云端 SSH · 独立连接 · 托盘常驻", 84, 58, 249, 23, 9F, Muted);
      ButtonAt(this, new DpiButton(), "NPU 同步", 338, 32, 114).Click += (sender, e) => ShowSync();
      ButtonAt(this, new DpiButton(), "NPU 终端与映射", 462, 32, 134).Click += (sender, e) => ShowNpu();
      Panel connection = Card(99, 180);
      status.SetBounds(20, 17, 440, 30); status.Text = "准备就绪"; status.Font = new Font("Microsoft YaHei UI", 14F, FontStyle.Bold); status.ForeColor = Ink; connection.Controls.Add(status);
      detail.SetBounds(21, 51, 530, 25); detail.Text = "正在准备独立运行环境…"; detail.ForeColor = Muted; detail.AutoEllipsis = true; connection.Controls.Add(detail);
      endpoint.SetBounds(21, 83, 530, 26); endpoint.Font = new Font("Consolas", 11F); endpoint.Text = "127.0.0.1:34022  →  SSH:22"; endpoint.ForeColor = Ink; connection.Controls.Add(endpoint);
      ButtonAt(connection, start, "启动隧道", 20, 125, 129, true);
      ButtonAt(connection, stop, "停止", 160, 125, 90);
      ButtonAt(connection, ssh, "打开 SSH", 261, 125, 125);
      ButtonAt(connection, copy, "复制 SSH 命令", 397, 125, 153);
      start.Click += async (sender, e) => await StartTunnel(false);
      stop.Click += async (sender, e) => await StopTunnel();
      ssh.Click += (sender, e) => OpenSsh();
      copy.Click += (sender, e) => CopySshCommand();
      Panel configuration = Card(293, 213);
      LabelAt(configuration, "连接与启动", 20, 14, 230, 26, 11F, Ink, true);
      LabelAt(configuration, "云环境", 20, 49, 75, 23, 9F, Muted);
      environments.SetBounds(97, 46, 337, 28); environments.DropDownStyle = ComboBoxStyle.DropDownList; configuration.Controls.Add(environments);
      ButtonAt(configuration, refresh, "刷新", 445, 44, 104); refresh.Height = 30; refresh.Click += async (sender, e) => await RefreshEnvironments();
      LabelAt(configuration, "本机端口", 20, 88, 75, 23, 9F, Muted);
      port.SetBounds(97, 84, 122, 28); port.Minimum = 1024; port.Maximum = 65535; port.Value = 34022; configuration.Controls.Add(port);
      LabelAt(configuration, "修改后保存，运行中的隧道会重连", 235, 88, 318, 23, 8.5F, Muted);
      startup.Text = "登录 Windows 时启动"; startup.SetBounds(20, 129, 257, 25); configuration.Controls.Add(startup);
      autoConnect.Text = "启动程序后自动连接"; autoConnect.SetBounds(290, 129, 260, 25); configuration.Controls.Add(autoConnect);
      closeToTray.Text = "关闭窗口时保留到托盘"; closeToTray.SetBounds(20, 171, 257, 25); configuration.Controls.Add(closeToTray);
      ButtonAt(configuration, save, "保存设置", 407, 165, 142); save.Height = 31; save.Click += async (sender, e) => await SaveSettings();
      Panel account = Card(520, 112);
      authStatus.SetBounds(20, 14, 530, 26); authStatus.Text = "登录：检查中"; authStatus.ForeColor = Muted; authStatus.AutoEllipsis = true; account.Controls.Add(authStatus);
      ButtonAt(account, login, "浏览器登录", 20, 57, 139); login.Click += async (sender, e) => await AccountCommand("login");
      ButtonAt(account, import, "导入已有账号", 172, 57, 154); import.Click += async (sender, e) => await AccountCommand("import-vscode");
      Button viewLog = ButtonAt(account, new DpiButton(), "查看日志", 339, 57, 210); viewLog.Click += (sender, e) => ShowLog();
      LabelAt(this, "关闭窗口会继续运行，可双击托盘图标重新打开。", 25, 644, 468, 23, 8.5F, Muted);
      LinkLabel exit = new LinkLabel { Text = "退出程序", Location = new Point(442, 644), Size = new Size(73, 23), LinkColor = Muted, BackColor = BackColor };
      exit.LinkClicked += async (sender, e) => await ExitApp(); Controls.Add(exit); exit.BringToFront();
      LabelAt(this, "v1.1.11", 524, 644, 72, 23, 8.5F, Muted);
      log.Multiline = true; log.ReadOnly = true; log.ScrollBars = ScrollBars.Vertical; log.Font = new Font("Consolas", 9F); log.BackColor = Color.White;
      SetBusy(true);
    }
    void BuildTray() {
      ContextMenuStrip menu = new ContextMenuStrip();
      menu.Items.Add("打开主窗口", null, (sender, e) => ShowMain()); menu.Items.Add(new ToolStripSeparator());
      trayStartItem = (ToolStripMenuItem)menu.Items.Add("启动隧道", null, async (sender, e) => await StartTunnel(false));
      trayStopItem = (ToolStripMenuItem)menu.Items.Add("停止隧道", null, async (sender, e) => await StopTunnel());
      menu.Items.Add("复制 SSH 命令", null, (sender, e) => CopySshCommand());
      menu.Items.Add("NPU 同步", null, (sender, e) => ShowSync());
      menu.Items.Add("NPU 终端与映射", null, (sender, e) => ShowNpu());
      menu.Items.Add(new ToolStripSeparator()); menu.Items.Add("退出程序", null, async (sender, e) => await ExitApp());
      tray.ContextMenuStrip = menu; tray.Text = "CANNLab Tunnel · 正在准备"; tray.Icon = icons["offline"]; tray.Visible = true;
      tray.DoubleClick += (sender, e) => ShowMain();
    }
    async Task Initialize() {
      if (initialized) return;
      if (trayStart) Hide();
      try {
        await Task.Run(() => backend.Initialize()); settings = backend.ReadSettings();
        port.Value = settings.Port; startup.Checked = Startup.Enabled; autoConnect.Checked = settings.AutoConnect; closeToTray.Checked = settings.CloseToTray;
        LoadProfile(); UpdateAuth(); initialized = true; SetBusy(false); timer.Start();
        if (backend.Configured && File.Exists(Json.String(Json.Read(backend.ProfilePath), "identityFile")))
          backend.EnsureSshConfig(settings.Port);
        if (!showRequested && (trayStart || settings.StartInTray)) HideToTray();
        if (!suppressAutoConnect && settings.AutoConnect && backend.Configured) await StartTunnel(true); else Render(null);
        SaveDiagnostics();
      } catch (Exception error) { initialized = true; SetBusy(false); status.Text = "初始化失败"; detail.Text = error.Message; AppendLog(error.Message); }
    }
    void LoadProfile() {
      Dictionary<string, object> profile = Json.Read(backend.ProfilePath);
      string id = Json.String(profile, "instanceId", Json.String(profile, "devEnvId")), name = Json.String(profile, "name", "尚未选择云环境");
      if (String.IsNullOrEmpty(id)) { environments.Items.Clear(); detail.Text = "请先登录并刷新云环境列表"; return; }
      environments.Items.Clear(); environments.Items.Add(new EnvironmentChoice { Id = id, Name = name, Status = 2 }); environments.SelectedIndex = 0;
      detail.Text = name;
    }
    void UpdateAuth() {
      if (!File.Exists(Path.Combine(backend.State, "auth.dpapi"))) { authStatus.Text = "登录：尚未登录"; return; }
      try {
        byte[] bytes = ProtectedData.Unprotect(File.ReadAllBytes(Path.Combine(backend.State, "auth.dpapi")), null, DataProtectionScope.CurrentUser);
        try {
          Dictionary<string, object> auth = Json.Serializer.Deserialize<Dictionary<string, object>>(Encoding.UTF8.GetString(bytes));
          double millis;
          if (!Double.TryParse(Json.String(auth, "oauth_expires_at"), out millis)) {
            double created, duration;
            if (Double.TryParse(Json.String(auth, "oauth_token_created_at"), out created) && Double.TryParse(Json.String(auth, "oauth_expires_in"), out duration)) millis = created + duration * 1000;
          }
          if (millis > 0) {
            DateTime expires = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddMilliseconds(millis).ToLocalTime();
            authStatus.Text = "登录有效期：" + expires.ToString("MM-dd HH:mm") + " · 自动检查并刷新";
          } else authStatus.Text = "登录已保存 · 自动检查并刷新";
        } finally { Array.Clear(bytes, 0, bytes.Length); }
      } catch { authStatus.Text = "登录信息不可用，请重新登录"; }
    }
    void SetBusy(bool value) {
      busy = value; start.Enabled = !value && !currentRunning && !desiredRunning; stop.Enabled = !value && (currentRunning || desiredRunning); save.Enabled = !value; login.Enabled = !value; import.Enabled = !value; refresh.Enabled = !value;
      ssh.Enabled = !value && currentConnected; copy.Enabled = !value && currentConnected;
      port.Enabled = !value; environments.Enabled = !value; startup.Enabled = !value && !backend.IsCustomDataRoot; autoConnect.Enabled = !value; closeToTray.Enabled = !value;
      if (trayStartItem != null) { trayStartItem.Enabled = start.Enabled; trayStopItem.Enabled = stop.Enabled; }
    }
    void AppendLog(string message) {
      if (IsDisposed) return;
      if (InvokeRequired) { try { BeginInvoke(new Action<string>(AppendLog), message); } catch { } return; }
      if (log.TextLength > 100000) log.Text = log.Text.Substring(log.TextLength - 50000);
      string line = DateTime.Now.ToString("HH:mm:ss") + "  " + message + Environment.NewLine;
      log.AppendText(line);
      try { if (Directory.Exists(backend.State)) File.AppendAllText(Path.Combine(backend.State, "desktop.log"), line, new UTF8Encoding(false)); } catch { }
    }
    void Render(Dictionary<string, object> state) {
      bool connected = state != null && Json.Bool(state, "connected");
      if (backend.Npu.KeyPath != null && (!connected || !backend.Npu.Running)) backend.Npu.Stop();
      currentConnected = connected;
      currentRunning = state != null;
      string kind = connected ? "online" : desiredRunning ? "waiting" : "offline";
      tray.Icon = icons[kind]; tray.Text = "CANNLab Tunnel · " + (connected ? "已连接" : desiredRunning ? "连接中" : "已停止");
      status.Text = connected ? "●  已连接" : desiredRunning ? "●  等待连接" : "●  隧道已停止";
      status.ForeColor = connected ? Color.FromArgb(24, 135, 87) : desiredRunning ? Color.FromArgb(174, 124, 30) : Ink;
      int actualPort = state != null ? Json.Int(state, "port", settings.Port) : settings.Port;
      activePort = actualPort;
      endpoint.Text = "127.0.0.1:" + actualPort + "  →  SSH:22";
      if (backend.Npu.Running) endpoint.Text = "CPU :" + actualPort + "   NPU :" + backend.Npu.Port + "   (127.0.0.1)";
      if (connected) { detail.Text = Json.String(state, "name") + "  ·  " + Json.String(state, "username") + "  ·  活动连接 " + Json.Int(state, "connections"); retryCount = 0; nextRetry = DateTime.MinValue; }
      else if (desiredRunning) detail.Text = "等待网络或云环境恢复，稍后自动重试";
      else if (!String.IsNullOrEmpty(blockedReason)) detail.Text = blockedReason;
      else detail.Text = backend.Configured ? Json.String(Json.Read(backend.ProfilePath), "name", "已配置云环境") : "请先登录并选择云环境";
      ssh.Enabled = connected && !busy; copy.Enabled = connected && !busy; start.Enabled = !busy && state == null; stop.Enabled = !busy && (state != null || desiredRunning);
      trayStartItem.Enabled = start.Enabled; trayStopItem.Enabled = stop.Enabled;
    }
    async Task Poll() {
      if (!initialized || busy || polling || closing) return;
      polling = true;
      try {
        Dictionary<string, object> state = await Task.Run(() => backend.Status());
        if (busy || closing) return;
        Process worker = backend.TunnelProcess;
        if (state == null && desiredRunning && worker != null && worker.HasExited && worker.ExitCode == 75) {
          desiredRunning = false;
          blockedReason = backend.LastTunnelError ?? "同一 CPU 云环境的隧道被其他客户端占用。";
          tray.ShowBalloonTip(6000, "CANNLab Tunnel", blockedReason, ToolTipIcon.Warning);
        }
        Render(state); UpdateAuth();
        SaveDiagnostics();
        if (state == null && desiredRunning && DateTime.UtcNow >= nextRetry) await StartTunnel(true);
      } finally { polling = false; }
    }
    async Task StartTunnel(bool automatic) {
      if (!initialized || busy || closing) return;
      blockedReason = null; desiredRunning = true; SetBusy(true); status.Text = "●  正在连接"; status.ForeColor = Color.FromArgb(174, 124, 30); tray.Icon = icons["waiting"];
      Exception failure = null;
      bool conflict = false;
      try {
        if (!backend.Configured) throw new InvalidOperationException("请先登录，并刷新选择云环境。");
        Dictionary<string, object> existing = await Task.Run(() => backend.Status());
        if (existing != null) { Render(existing); return; }
        EnvironmentChoice choice = environments.SelectedItem as EnvironmentChoice;
        Dictionary<string, object> current = Json.Read(backend.ProfilePath);
        string currentId = Json.String(current, "instanceId", Json.String(current, "devEnvId"));
        if (choice != null && choice.Id != currentId) {
          Result configure = await backend.RunCommand("configure", "--env", choice.Id);
          conflict = configure.Code == 75;
          if (configure.Code != 0) throw new InvalidOperationException(configure.Error.Trim());
        }
        if (backend.TunnelProcess != null) await backend.StopTunnel();
        Process process = backend.StartTunnel(settings.Port);
        DateTime deadline = DateTime.UtcNow.AddSeconds(105);
        while (DateTime.UtcNow < deadline) {
          await Task.Delay(500);
          Dictionary<string, object> state = await Task.Run(() => backend.Status());
          if (state != null && Json.Bool(state, "connected")) { Render(state); AppendLog("独立隧道连接成功。"); return; }
          if (process.HasExited) {
            await Task.Run(() => process.WaitForExit());
            conflict = process.ExitCode == 75;
            throw new IOException(backend.LastTunnelError ?? "隧道未能启动，请查看日志；检查网络、登录状态和其他客户端连接。");
          }
        }
        throw new TimeoutException("连接尚未就绪，将等待后重试。");
      } catch (Exception error) {
        failure = error;
      } finally { SetBusy(false); }
      if (failure != null) {
        SetBusy(true);
        AppendLog(failure.Message); await backend.StopTunnel();
        retryCount++; nextRetry = DateTime.UtcNow.AddSeconds(Math.Min(300, 15 * Math.Pow(2, Math.Min(5, retryCount - 1))));
        if (!backend.Configured || conflict) desiredRunning = false;
        if (conflict) blockedReason = failure.Message;
        Render(null); detail.Text = failure.Message;
        if (!automatic || conflict) tray.ShowBalloonTip(6000, "CANNLab Tunnel", failure.Message, ToolTipIcon.Warning);
        SetBusy(false);
      }
    }
    async Task StopTunnel() {
      if (busy || closing) return;
      blockedReason = null; desiredRunning = false; SetBusy(true);
      try { await backend.StopTunnel(); Render(null); AppendLog("隧道已停止。"); }
      finally { SetBusy(false); }
    }
    async Task SaveSettings() {
      if (busy || settings == null) return;
      bool resume = desiredRunning;
      int oldPort = settings.Port;
      EnvironmentChoice selected = environments.SelectedItem as EnvironmentChoice;
      string current = Json.String(Json.Read(backend.ProfilePath), "instanceId", Json.String(Json.Read(backend.ProfilePath), "devEnvId"));
      bool changedEnvironment = selected != null && selected.Id != current;
      SetBusy(true);
      try {
        if (!backend.IsCustomDataRoot) Startup.Set(startup.Checked);
        settings.Port = (int)port.Value; settings.AutoConnect = autoConnect.Checked; settings.CloseToTray = closeToTray.Checked;
        Json.Write(backend.SettingsPath, settings);
        if ((oldPort != settings.Port || changedEnvironment) && resume) { desiredRunning = false; await backend.StopTunnel(); }
        AppendLog("设置已保存。"); Render(await Task.Run(() => backend.Status()));
      } catch (Exception error) { AppendLog(error.Message); detail.Text = "保存失败：" + error.Message; }
      finally { SetBusy(false); }
      if (resume && (oldPort != settings.Port || changedEnvironment)) await StartTunnel(false);
    }
    async Task AccountCommand(string command) {
      if (busy) return;
      desiredRunning = false; SetBusy(true);
      try {
        await backend.StopTunnel();
        if (command == "login") { status.Text = "等待浏览器授权"; detail.Text = "在浏览器完成 GitCode 登录后返回此窗口"; }
        Result result = await backend.RunCommand(command);
        if (result.Code != 0) throw new IOException(result.Error.Trim());
        AppendLog(result.Output.Trim()); LoadProfile(); UpdateAuth(); Render(null);
      } catch (Exception error) { AppendLog(error.Message); detail.Text = error.Message; }
      finally { SetBusy(false); }
      if (command == "login") await RefreshEnvironments();
    }
    async Task RefreshEnvironments() {
      if (busy) return;
      SetBusy(true);
      try {
        Result result = await backend.RunCommand("list"); if (result.Code != 0) throw new IOException(result.Error.Trim());
        Dictionary<string, object> profile = Json.Read(backend.ProfilePath);
        string wanted = Json.String(profile, "instanceId", Json.String(profile, "devEnvId"));
        environments.Items.Clear();
        foreach (string line in result.Output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)) {
          Dictionary<string, object> item = Json.Serializer.Deserialize<Dictionary<string, object>>(line);
          EnvironmentChoice choice = new EnvironmentChoice { Id = Json.String(item, "id"), Name = Json.String(item, "name"), Status = Json.Int(item, "status") };
          environments.Items.Add(choice); if (choice.Id == wanted || Json.String(item, "devEnvId") == wanted) environments.SelectedItem = choice;
        }
        if (environments.SelectedIndex < 0 && environments.Items.Count > 0) environments.SelectedIndex = 0;
        AppendLog("云环境列表已刷新。"); UpdateAuth();
        if (!backend.Configured && environments.Items.Count > 0) {
          EnvironmentChoice choice = environments.SelectedItem as EnvironmentChoice;
          if (choice != null && choice.Status == 2) {
            Result configured = await backend.RunCommand("configure", "--env", choice.Id);
            if (configured.Code != 0) throw new IOException(configured.Error.Trim());
            LoadProfile(); Render(null);
          }
        }
      } catch (Exception error) { AppendLog(error.Message); detail.Text = error.Message; }
      finally { SetBusy(false); }
    }
    string SshCommand() { return "ssh -F " + Backend.Quote(backend.SshConfigPath.Replace('\\', '/')) + " cannlab-tunnel"; }
    void CopySshCommand() {
      try {
        if (!currentConnected) { ShowMain(); detail.Text = "请先启动隧道，连接成功后再复制 SSH 命令。"; return; }
        backend.EnsureSshConfig(activePort);
        Clipboard.SetText(SshCommand()); AppendLog("SSH 配置已检查，命令已复制。");
      } catch (Exception error) { AppendLog(error.Message); ShowMain(); detail.Text = error.Message; }
    }
    [StructLayout(LayoutKind.Sequential)] struct NotifyIdentifier { public uint Size; public IntPtr Window; public uint Id; public Guid Guid; }
    [StructLayout(LayoutKind.Sequential)] struct NativeRect { public int Left, Top, Right, Bottom; }
    [DllImport("shell32.dll")] static extern int Shell_NotifyIconGetRect(ref NotifyIdentifier identifier, out NativeRect rect);
    bool TrayRegistered() {
      try {
        FieldInfo idField = typeof(NotifyIcon).GetField("id", BindingFlags.Instance | BindingFlags.NonPublic);
        FieldInfo windowField = typeof(NotifyIcon).GetField("window", BindingFlags.Instance | BindingFlags.NonPublic);
        NativeWindow window = windowField.GetValue(tray) as NativeWindow;
        NotifyIdentifier identifier = new NotifyIdentifier { Size = (uint)Marshal.SizeOf(typeof(NotifyIdentifier)), Window = window.Handle, Id = Convert.ToUInt32(idField.GetValue(tray)), Guid = Guid.Empty };
        NativeRect rect; return Shell_NotifyIconGetRect(ref identifier, out rect) == 0;
      } catch { return false; }
    }
    void SaveDiagnostics() {
      try {
        Json.Write(Path.Combine(backend.Root, "desktop-status.json"), new {
          Version = "1.1.11", LayoutDpi = LayoutDpi, Executable = Application.ExecutablePath, Pid = Process.GetCurrentProcess().Id,
          NpuMappedPort = backend.Npu.Running ? backend.Npu.Port : 0,
          DataRoot = backend.Root, SshConfigPath = backend.SshConfigPath,
          WindowVisible = Visible, TrayVisible = tray.Visible, TrayRegistered = TrayRegistered(),
          NativeVisible = IsWindowVisible(Handle), Foreground = GetForegroundWindow() == Handle,
          WindowX = Left, WindowY = Top, WindowWidth = Width, WindowHeight = Height,
          Connected = currentConnected, DesiredRunning = desiredRunning, SshConfigExists = File.Exists(backend.SshConfigPath),
          StartupEnabled = Startup.Enabled, AutoConnect = settings.AutoConnect, Port = settings.Port,
          UpdatedAt = DateTime.UtcNow.ToString("o")
        });
      } catch { }
    }
    void ShowSync() {
      if (syncWindow != null) { syncWindow.Activate(); return; }
      if (!initialized || busy || closing) return;
      ShowMain(); SetBusy(true);
      try { using (var window = new SyncForm(backend, currentConnected)) { syncWindow = window; window.Icon = Icon; window.ShowDialog(this); } }
      finally { syncWindow = null; SetBusy(false); }
    }
    void OpenSsh() {
      try {
        if (!currentConnected) { detail.Text = "请先启动隧道。"; return; }
        backend.EnsureSshConfig(activePort);
        ProcessStartInfo info = new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "OpenSSH", "ssh.exe"), "-F " + Backend.Quote(Path.Combine(backend.State, "ssh-config")) + " cannlab-tunnel");
        info.UseShellExecute = true; info.WorkingDirectory = backend.State; Process.Start(info);
      } catch (Exception error) { AppendLog(error.Message); detail.Text = "无法打开 SSH 客户端"; }
    }
    void ShowNpu() {
      if (npuWindow != null) { npuWindow.Activate(); return; }
      if (!initialized || busy || closing) return;
      ShowMain(); SetBusy(true);
      try { using (var window = new NpuForm(backend, currentConnected, activePort)) { npuWindow = window; window.Icon = Icon; window.ShowDialog(this); } }
      finally { npuWindow = null; SetBusy(false); }
    }
    void ShowLog() {
      DpiForm window = new DpiForm { Text = "CANNLab Tunnel · 日志", ClientSize = new Size(760, 440), StartPosition = FormStartPosition.CenterParent, Icon = Icon };
      TextBox text = new TextBox { Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Both, WordWrap = false, Dock = DockStyle.Fill, Font = new Font("Consolas", 9F), Text = log.Text };
      window.Controls.Add(text); window.CompleteDpiLayout(); window.Show(this);
    }
    public void ShowMain() {
      if (IsDisposed || closing) return;
      if (InvokeRequired) { BeginInvoke(new Action(ShowMain)); return; }
      showRequested = true;
      restoringWindow = true;
      try {
        WindowState = FormWindowState.Normal; ShowInTaskbar = true;
        Rectangle area = Screen.FromPoint(Cursor.Position).WorkingArea;
        Location = new Point(area.Left + Math.Max(0, (area.Width - Width) / 2), area.Top + Math.Max(0, (area.Height - Height) / 2));
        Opacity = 1; Show(); ShowWindow(Handle, 9); BringToFront(); Activate(); SetForegroundWindow(Handle);
      }
      finally { restoringWindow = false; }
      if (initialized) SaveDiagnostics();
    }
    [DllImport("user32.dll")] static extern bool ShowWindow(IntPtr window, int command);
    [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr window);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    void HideToTray() {
      if (hidingWindow || restoringWindow) return;
      hidingWindow = true;
      try { Hide(); ShowInTaskbar = false; WindowState = FormWindowState.Normal; tray.Visible = true; }
      finally { hidingWindow = false; }
      if (initialized) SaveDiagnostics();
      if (!hideNotice && initialized && !trayStart) { hideNotice = true; tray.ShowBalloonTip(2500, "CANNLab Tunnel", "程序继续在托盘运行。双击图标打开窗口。", ToolTipIcon.Info); }
    }
    async Task ExitApp() {
      if (syncWindow != null) { syncWindow.Activate(); return; }
      if (npuWindow != null) { npuWindow.Activate(); return; }
      if (closing) return; closing = true; desiredRunning = false; timer.Stop(); SetBusy(true);
      await backend.StopTunnel(); tray.Visible = false; tray.Dispose(); backend.Dispose();
      foreach (Icon icon in icons.Values) icon.Dispose();
      Close(); Application.ExitThread();
    }
  }
  static class Program {
    [DllImport("user32.dll")] static extern bool AllowSetForegroundWindow(int processId);
    [STAThread] static void Main(string[] args) {
      DpiForm.EnableDpiAwareness();
      Application.EnableVisualStyles(); Application.SetCompatibleTextRenderingDefault(false);
      string sid = WindowsIdentity.GetCurrent().User.Value;
      string data = null; bool hidden = false, suppressAutoConnect = false;
      for (int i = 0; i < args.Length; i++) { if (args[i] == "--tray") hidden = true; if (args[i] == "--no-auto-connect") suppressAutoConnect = true; if (args[i] == "--data-dir" && i + 1 < args.Length) data = args[++i]; }
      if (!String.IsNullOrEmpty(data)) {
        using (SHA256 sha = SHA256.Create()) sid += "." + BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(Path.GetFullPath(data).ToLowerInvariant()))).Replace("-", "").Substring(0, 12);
      }
      bool created;
      using (Mutex mutex = new Mutex(true, @"Local\CANNLabTunnel." + sid, out created))
      using (EventWaitHandle show = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\CANNLabTunnel.Show." + sid)) {
        if (!created) {
          string root = data == null ? Backend.DefaultRoot : Path.GetFullPath(data);
          int owner = Json.Int(Json.Read(Path.Combine(root, "desktop-status.json")), "Pid");
          try { Process existing = Process.GetProcessById(owner); if (existing.SessionId == Process.GetCurrentProcess().SessionId && existing.ProcessName.StartsWith("CANNLabTunnel", StringComparison.OrdinalIgnoreCase)) AllowSetForegroundWindow(owner); } catch { }
          show.Set(); return;
        }
        using (Backend backend = new Backend(data)) using (MainForm form = new MainForm(backend, hidden, suppressAutoConnect)) {
          IntPtr readyHandle = form.Handle;
          using (System.Windows.Forms.Timer requests = new System.Windows.Forms.Timer()) {
            requests.Interval = 100;
            requests.Tick += (sender, e) => { if (!form.IsDisposed && show.WaitOne(0)) form.ShowMain(); };
            requests.Start();
            form.Show();
            // Keep the message loop independent of the hidden form's handle.
            Application.Run();
          }
        }
        mutex.ReleaseMutex();
      }
    }
  }
}
