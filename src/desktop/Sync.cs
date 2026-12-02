using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace CannlabTunnel {
  public sealed class SyncPath {
    public string Source { get; set; }
    public string Target { get; set; }
  }

  public sealed class SyncPreferences {
    public int SchemaVersion { get; set; }
    public bool Pull { get; set; }
    public List<SyncPath> ToNpu { get; set; }
    public List<SyncPath> FromNpu { get; set; }
    public SyncPreferences() {
      ToNpu = new List<SyncPath> {
        new SyncPath { Source = "/mnt/workspace/", Target = "/mnt/workspace/" },
        new SyncPath { Source = "/home/developer/Ascend/", Target = "/home/developer/Ascend/" },
        new SyncPath { Source = "/home/developer/.bashrc", Target = "/home/developer/.bashrc" }
      };
      FromNpu = new List<SyncPath> { new SyncPath { Source = "/mnt/workspace/output/", Target = "/mnt/workspace/npu-output/" } };
    }
    public static SyncPreferences Normalize(SyncPreferences settings) {
      var defaults = new SyncPreferences();
      if (settings == null) settings = defaults;
      var paths = settings.ToNpu;
      if (paths == null || (settings.SchemaVersion == 0 && paths.Count == 1 && paths[0] != null &&
          paths[0].Source == "/mnt/workspace/" && paths[0].Target == "/mnt/workspace/")) settings.ToNpu = defaults.ToNpu;
      if (settings.FromNpu == null) settings.FromNpu = defaults.FromNpu;
      settings.SchemaVersion = 1;
      return settings;
    }
  }

  public sealed class SyncPlan {
    public const string Script = "/usr/local/bin/remote_tool.sh";
    public bool Pull { get; private set; }
    readonly List<SyncPath> paths;
    public SyncPlan(bool pull, IEnumerable<SyncPath> items) {
      Pull = pull;
      paths = items.Select(x => new SyncPath { Source = ValidatePath(x.Source), Target = ValidatePath(x.Target) }).ToList();
      if (paths.Count == 0 || paths.Count > 12) throw new ArgumentException("请输入 1 到 12 组同步路径。");
      if (!Pull && paths.Any(x => x.Source.EndsWith("/") != x.Target.EndsWith("/")))
        throw new ArgumentException("同步目录的源和目标都要以 / 结尾；同步单个文件时，两边都不要以 / 结尾。");
      var targets = paths.Select(x => x.Target.TrimEnd('/')).ToArray();
      for (int i = 0; i < targets.Length; i++) for (int j = i + 1; j < targets.Length; j++) {
        if (targets[i] == targets[j] || targets[i].StartsWith(targets[j] + "/", StringComparison.Ordinal) || targets[j].StartsWith(targets[i] + "/", StringComparison.Ordinal))
          throw new ArgumentException("目标路径不能相同或互相包含。");
      }
    }
    static string ValidatePath(string raw) {
      string value = (raw ?? "").Trim();
      if (value.Length < 2 || value.Length > 240 || !Regex.IsMatch(value, @"\A/[\p{L}\p{N}_.+@/-]+\z") || value.Contains("//") || value.Split('/').Any(x => x == "." || x == ".."))
        throw new ArgumentException("请使用 Linux 绝对路径。路径不能是根目录，也不能包含空格、逗号、通配符或 ..。");
      return value;
    }
    static string QuoteShell(string value) { return "'" + value.Replace("'", "'\"'\"'") + "'"; }
    public List<SyncPath> Paths() { return paths.Select(x => new SyncPath { Source = x.Source, Target = x.Target }).ToList(); }
    public string Summary { get { return String.Join("\r\n", paths.Select(x => x.Source + "  →  " + x.Target)); } }
    public string ConfigText { get { return Pull ? "" : String.Concat(paths.Select((x, i) => "sync_" + (i + 1) + " " + x.Source + " " + x.Target + " yes\n")); } }
    public string RemoteCommand {
      get {
        const string check = "test -r " + Script + " || exit 66; ";
        if (Pull) return check + "exec bash -ic 'exec bash " + Script + " pull \"$1\" -v --dest \"$2\"' cannlab-sync " +
          QuoteShell(String.Join(",", paths.Select(x => x.Source))) + " " + QuoteShell(String.Join(",", paths.Select(x => x.Target)));
        // ASCII transport avoids encoding/preamble changes in Windows SSH stdin.
        string config = Convert.ToBase64String(Encoding.UTF8.GetBytes(ConfigText));
        return check + "umask 077; cfg=$(mktemp /tmp/cannlab-sync.XXXXXXXX) || exit 67; " +
          "trap 'rm -f -- \"$cfg\"' EXIT; trap 'exit 130' INT; trap 'exit 143' TERM; trap 'exit 129' HUP; " +
          "printf '%s' " + QuoteShell(config) + " | base64 -d > \"$cfg\" || exit 67; bash -ic 'exec bash " + Script +
          " sync -v --config \"$1\"' cannlab-sync \"$cfg\"";
      }
    }
    public ProcessStartInfo CreateProcess(string ssh, string configFile) {
      return new ProcessStartInfo(ssh, "-n -T -F " + Backend.Quote(configFile) +
        " -o BatchMode=yes -o StrictHostKeyChecking=yes -o ConnectTimeout=10 cannlab-tunnel " + Backend.Quote(RemoteCommand)) {
        UseShellExecute = false, CreateNoWindow = true,
        RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
      };
    }
  }

  public static class SyncRunner {
    static readonly Dictionary<string, string> stages = new Dictionary<string, string> {
      {"ENSURE_ON_START", "正在检查或启动 NPU"}, {"ENSURE_ON_DONE", "NPU 已就绪"},
      {"SSH_CHECK_START", "正在检查 CPU 到 NPU 的 SSH"}, {"SSH_CHECK_DONE", "SSH 检查通过"},
      {"SYNC_PUSH_START", "正在同步到 NPU"}, {"SYNC_PUSH_DONE", "已完成 CPU → NPU"}, {"SYNC_PUSH_FAIL", "CPU → NPU 同步失败"},
      {"PULL_DIRS_START", "正在从 NPU 回传"}, {"PULL_DIR_DONE", "一组路径回传完成"},
      {"PULL_DIRS_DONE", "已完成 NPU → CPU"}, {"PULL_DIRS_FAIL", "NPU → CPU 回传失败"}, {"PULL_DIR_FAIL", "某组路径回传失败"},
      {"SYNC_FAIL", "同步脚本报告失败"}
    };
    public static string TranslateStage(string line) {
      if (String.IsNullOrEmpty(line) || !line.StartsWith("[STAGE_", StringComparison.Ordinal)) return null;
      int end = line.IndexOf(']'); string value;
      return end > 7 && stages.TryGetValue(line.Substring(7, end - 7), out value) ? value : null;
    }
    public static Task<int> Run(ProcessStartInfo command, IProgress<string> progress) {
      return Task.Run(() => {
        using (Process process = new Process { StartInfo = command }) {
          DataReceivedEventHandler receive = (sender, e) => {
            string stage = TranslateStage(e.Data);
            if (stage != null && progress != null) progress.Report(stage);
          };
          process.OutputDataReceived += receive; process.ErrorDataReceived += receive;
          process.Start(); process.BeginOutputReadLine(); process.BeginErrorReadLine();
          process.WaitForExit();
          return process.ExitCode;
        }
      });
    }
  }

  public sealed class SyncForm : DpiForm {
    readonly Backend backend;
    readonly string settingsPath;
    readonly Func<SyncPlan, Task<int>> execute;
    readonly bool canRun;
    readonly DpiComboBox direction = new DpiComboBox();
    readonly DataGridView grid = new DataGridView();
    readonly Label rule = new Label(), status = new Label();
    readonly TextBox output = new TextBox();
    readonly Button start = new DpiButton(), save = new DpiButton(), defaults = new DpiButton(), close = new DpiButton(), remove = new DpiButton();
    SyncPreferences settings;
    List<SyncPath> toNpu, fromNpu;
    bool pull, loading, running;
    public SyncForm(Backend backend, bool connected) {
      this.backend = backend; canRun = connected;
      settingsPath = Path.Combine(backend.Root, "sync-settings.json");
      try { settings = Json.Serializer.Deserialize<SyncPreferences>(File.ReadAllText(settingsPath)); } catch { }
      settings = SyncPreferences.Normalize(settings);
      toNpu = settings.ToNpu; fromNpu = settings.FromNpu;
      execute = RunPlan;
      Text = "NPU 同步设置"; ClientSize = new Size(704, 516);
      StartPosition = FormStartPosition.CenterParent; FormBorderStyle = FormBorderStyle.FixedDialog; MaximizeBox = false; MinimizeBox = false;
      AutoScaleMode = AutoScaleMode.None; Font = new Font("Microsoft YaHei UI", 9F); BackColor = Color.FromArgb(245, 247, 252);
      AddLabel("手动同步 CPU 与 NPU", 20, 15, 650, 31, true);
      AddLabel("路径填写远端 Linux 绝对路径；目录以 / 结尾。", 20, 50, 660, 24, false);
      direction.DropDownStyle = ComboBoxStyle.DropDownList; direction.Items.AddRange(new object[] { "CPU → NPU：同步", "NPU → CPU：回传" });
      direction.SetBounds(20, 82, 263, 29); Controls.Add(direction);
      AddButton(defaults, "填入常用路径", 409, 80, 132, (s, e) => FillDefaults());
      AddButton(remove, "移除所选行", 550, 80, 134, (s, e) => {
        foreach (DataGridViewRow row in grid.SelectedRows.Cast<DataGridViewRow>().Where(x => !x.IsNewRow).ToArray()) grid.Rows.Remove(row);
      });
      grid.SetBounds(20, 122, 664, 154); grid.BackgroundColor = Color.White; grid.AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill;
      grid.AllowUserToResizeRows = false; grid.SelectionMode = DataGridViewSelectionMode.FullRowSelect; grid.RowHeadersWidth = 28;
      grid.Columns.Add("source", "源路径"); grid.Columns.Add("target", "目标路径"); Controls.Add(grid);
      rule.SetBounds(20, 288, 664, 47); rule.ForeColor = Color.FromArgb(148, 80, 18); Controls.Add(rule);
      output.SetBounds(20, 342, 664, 92); output.Multiline = true; output.ReadOnly = true; output.ScrollBars = ScrollBars.Vertical; Controls.Add(output);
      status.SetBounds(20, 446, 664, 22); Controls.Add(status);
      AddButton(save, "保存设置", 303, 473, 118, (s, e) => SavePlan());
      AddButton(start, "开始同步…", 430, 473, 125, async (s, e) => await StartPlan());
      AddButton(close, "关闭", 564, 473, 120, (s, e) => Close());
      start.BackColor = Color.FromArgb(100, 78, 223); start.ForeColor = Color.White; start.FlatStyle = FlatStyle.Flat;
      direction.SelectedIndexChanged += (s, e) => {
        if (loading) return;
        if (pull) fromNpu = ReadRows(); else toNpu = ReadRows();
        LoadDirection(direction.SelectedIndex == 1);
      };
      FormClosing += (s, e) => { if (running) e.Cancel = true; };
      LoadDirection(settings.Pull);
      start.Enabled = canRun; status.Text = canRun ? "就绪，保存设置不会执行同步。" : "隧道未连接，可以先保存设置。";
      CompleteDpiLayout();
    }
    void AddLabel(string value, int x, int y, int w, int h, bool bold) {
      Label l = new Label { Text = value, AutoEllipsis = true }; l.SetBounds(x, y, w, h);
      if (bold) l.Font = new Font(Font.FontFamily, 15F, FontStyle.Bold); Controls.Add(l);
    }
    void AddButton(Button b, string value, int x, int y, int w, EventHandler click) {
      b.Text = value; b.SetBounds(x, y, w, 31); b.Click += click; Controls.Add(b);
    }
    void LoadDirection(bool value) {
      loading = true; pull = value; direction.SelectedIndex = pull ? 1 : 0;
      grid.Columns[0].HeaderText = pull ? "NPU 源路径" : "CPU 源路径";
      grid.Columns[1].HeaderText = pull ? "CPU 目标路径" : "NPU 目标路径";
      rule.Text = pull ? "回传会覆盖 CPU 目标处的同名文件，保留其他文件。NPU 关机时可能开机。" :
        "以 CPU 为准：会覆盖 NPU 同名文件，并删除同步目标目录内仅存在于 NPU 的文件。NPU 关机时可能开机。";
      start.Text = pull ? "开始回传…" : "开始同步…";
      ShowRows(pull ? fromNpu : toNpu); loading = false;
    }
    void ShowRows(IEnumerable<SyncPath> rows) {
      grid.Rows.Clear(); foreach (SyncPath row in rows.Take(12)) if (row != null) grid.Rows.Add(row.Source, row.Target);
    }
    List<SyncPath> ReadRows() {
      grid.EndEdit();
      return grid.Rows.Cast<DataGridViewRow>().Where(r => !r.IsNewRow)
        .Select(r => new SyncPath { Source = Convert.ToString(r.Cells[0].Value), Target = Convert.ToString(r.Cells[1].Value) })
        .Where(p => !String.IsNullOrWhiteSpace(p.Source) || !String.IsNullOrWhiteSpace(p.Target)).ToList();
    }
    void FillDefaults() {
      var rows = new SyncPreferences();
      ShowRows(pull ? rows.FromNpu : rows.ToNpu);
    }
    void SavePlan() {
      try {
        var plan = new SyncPlan(pull, ReadRows());
        var next = new SyncPreferences { SchemaVersion = 1, Pull = pull, ToNpu = pull ? settings.ToNpu : plan.Paths(), FromNpu = pull ? plan.Paths() : settings.FromNpu };
        Json.Write(settingsPath, next); settings = next; status.Text = "设置已保存。";
      } catch (Exception error) { status.Text = error.Message; }
    }
    async Task StartPlan() {
      if (!canRun || running) return;
      SyncPlan plan;
      try { plan = new SyncPlan(pull, ReadRows()); } catch (ArgumentException error) { status.Text = error.Message; return; }
      string label = pull ? "NPU → CPU" : "CPU → NPU";
      string environment = Json.String(Json.Read(backend.ProfilePath), "name", "当前 CPU 环境");
      if (MessageBox.Show(this, environment + " · " + label + "\r\n\r\n" + plan.Summary + "\r\n\r\n" + rule.Text,
          "确认 " + label, MessageBoxButtons.OKCancel, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.OK) return;
      running = true; start.Enabled = save.Enabled = close.Enabled = defaults.Enabled = remove.Enabled = grid.Enabled = direction.Enabled = false;
      output.Clear(); status.Text = "正在通过 CPU 隧道执行…";
      try {
        int code = await execute(plan);
        status.Text = code == 0 ? "已完成。" : code == 66 ? "CPU 环境缺少同步脚本。" : "执行失败（退出码 " + code + "）。部分文件可能已更新，请核对后再重试。";
        output.AppendText(status.Text + Environment.NewLine);
      } catch (Exception error) { status.Text = error.Message; output.AppendText(status.Text + Environment.NewLine); }
      finally { running = false; start.Enabled = save.Enabled = close.Enabled = defaults.Enabled = remove.Enabled = grid.Enabled = direction.Enabled = true; }
    }
    async Task<int> RunPlan(SyncPlan plan) {
      var profile = Json.Read(backend.ProfilePath);
      var state = await Task.Run(() => backend.Status());
      int port = state == null ? 0 : Json.Int(state, "port");
      string id = Json.String(profile, "devEnvId");
      if (state == null || !Json.Bool(state, "connected") || port <= 0 || String.IsNullOrEmpty(id) || id != Json.String(state, "devEnvId") || Json.String(profile, "username") != Json.String(state, "username"))
        throw new IOException("CPU 隧道已断开或环境已切换，请重新连接。");
      backend.EnsureSshConfig(port);
      string ssh = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "OpenSSH", "ssh.exe");
      var progress = new Progress<string>(message => { if (!IsDisposed) output.AppendText(message + Environment.NewLine); });
      return await SyncRunner.Run(plan.CreateProcess(ssh, backend.SshConfigPath), progress);
    }
  }
}
