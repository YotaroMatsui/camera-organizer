using CameraOrganizer.Core;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Drawing;
using System.Windows.Forms;

namespace CameraOrganizer.Windows;

internal sealed record Settings(string CameraPath);
internal static class Program
{
    private static readonly string Home = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CameraOrganizer");
    private static readonly string ConfigPath = Path.Combine(Home, "settings.json");

    [STAThread]
    private static void Main(string[] args)
    {
        ApplicationConfiguration.Initialize();
        try
        {
            Directory.CreateDirectory(Home);
            using var singleRun = new FileStream(Path.Combine(Home, "run.lock"),
                FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            bool preview = args.Contains("--dry-run", StringComparer.OrdinalIgnoreCase);
            bool configure = args.Contains("--configure", StringComparer.OrdinalIgnoreCase);
            string? root = null;
            if (File.Exists(ConfigPath))
            {
                var settings = JsonSerializer.Deserialize<Settings>(File.ReadAllText(ConfigPath));
                root = settings?.CameraPath;
            }
            if (configure || string.IsNullOrWhiteSpace(root))
            {
                root = PickFolder(root);
                if (root is null) return;
            }
            Application.Run(new MainForm(root!, preview));
        }
        catch (Exception ex)
        {
            MessageBox.Show("起動できませんでした。\n別の整理処理が動いていないか、設定を確認してください。\n\n" + ex.Message,
                "写真の整理", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private static string? PickFolder(string? current)
    {
        using var dialog = new FolderBrowserDialog {
            Description = "写真が保存されている Camera フォルダーを選んでください。",
            UseDescriptionForTitle = true,
            ShowNewFolderButton = false
        };
        if (Directory.Exists(current)) dialog.SelectedPath = current!;
        else
        {
            string candidate = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "Camera");
            if (Directory.Exists(candidate)) dialog.SelectedPath = candidate;
        }
        if (dialog.ShowDialog() != DialogResult.OK) return null;
        string root = Organizer.ValidateRoot(dialog.SelectedPath);
        if (MessageBox.Show("整理するフォルダーを確認してください。\n\n" + root +
            "\n\nこのフォルダーの写真を年・月別に整理します。",
            "フォルダーの確認", MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK)
            return null;
        string temp = ConfigPath + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(new Settings(root),
            new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }), new UTF8Encoding(false));
        File.Move(temp, ConfigPath, overwrite: true);
        return root;
    }

    private sealed class MainForm : Form
    {
        private string root;
        private readonly Label folder = new() { AutoSize = true, MaximumSize = new Size(560, 0) };
        private readonly Label status = new() { AutoSize = true, MaximumSize = new Size(560, 0) };
        private readonly Button execute = new() { Text = "写真を整理する", Width = 265, Height = 62 };
        private readonly Button preview = new() { Text = "移動予定を確認", Width = 265, Height = 62 };
        private readonly Button change = new() { Text = "フォルダー変更", Width = 180, Height = 46 };
        private readonly Button logs = new() { Text = "記録を開く", Width = 180, Height = 46 };
        private readonly Button close = new() { Text = "閉じる", Width = 110, Height = 46 };
        private bool running;

        public MainForm(string root, bool initialPreview)
        {
            this.root = root;
            Text = "写真の整理";
            Font = new Font("Yu Gothic UI", 12F);
            AutoScaleMode = AutoScaleMode.Dpi;
            StartPosition = FormStartPosition.CenterScreen;
            ClientSize = new Size(620, 360);
            MinimumSize = new Size(630, 390);
            var layout = new FlowLayoutPanel {
                Dock = DockStyle.Fill, AutoScroll = true, FlowDirection = FlowDirection.TopDown,
                WrapContents = false, Padding = new Padding(18)
            };
            layout.Controls.Add(new Label { Text = "写真を年・月別に整理", AutoSize = true, Font = new Font(Font.FontFamily, 19F, FontStyle.Bold) });
            folder.Margin = new Padding(3, 14, 3, 10);
            layout.Controls.Add(folder);
            layout.Controls.Add(new Label { Text = "撮影日時が分かる写真を移動します。元の写真は上書きしません。", AutoSize = true, MaximumSize = new Size(560, 0) });
            var actions = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(0, 15, 0, 5) };
            actions.Controls.Add(execute);
            actions.Controls.Add(preview);
            layout.Controls.Add(actions);
            var secondary = new FlowLayoutPanel { AutoSize = true, WrapContents = false };
            secondary.Controls.Add(change);
            secondary.Controls.Add(logs);
            secondary.Controls.Add(close);
            layout.Controls.Add(secondary);
            status.Margin = new Padding(3, 15, 3, 3);
            layout.Controls.Add(status);
            Controls.Add(layout);
            RefreshFolder();
            execute.Click += async (_, _) => await RunAsync(false);
            preview.Click += async (_, _) => await RunAsync(true);
            change.Click += (_, _) =>
            {
                try { root = PickFolder(root) ?? root; RefreshFolder(); }
                catch (Exception ex) { MessageBox.Show(this, ex.Message, "フォルダー変更", MessageBoxButtons.OK, MessageBoxIcon.Warning); }
            };
            logs.Click += (_, _) => OpenLogs();
            close.Click += (_, _) => Close();
            FormClosing += (_, e) => { if (running) e.Cancel = true; };
            if (initialPreview) Shown += async (_, _) => await RunAsync(true);
        }

        private void RefreshFolder() => folder.Text = "整理するフォルダー\n" + root;

        private void OpenLogs()
        {
            try
            {
                string dir = Path.Combine(Home, "logs");
                Directory.CreateDirectory(dir);
                Process.Start(new ProcessStartInfo("explorer.exe") { ArgumentList = { dir }, UseShellExecute = false });
            }
            catch (Exception ex) { MessageBox.Show(this, ex.Message, "記録を開く"); }
        }

        private async Task RunAsync(bool dryRun)
        {
            if (running) return;
            if (!dryRun && MessageBox.Show(this,
                "次のフォルダー内の写真を移動します。\n\n" + root +
                "\n\n写真の取り込みは終わりましたか？\n初めての場合はバックアップと移動予定の確認をおすすめします。",
                "写真を整理する", MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK) return;
            running = true;
            foreach (var b in new[] { execute, preview, change, logs, close }) b.Enabled = false;
            status.Text = dryRun ? "移動予定を確認しています…" : "整理しています…";
            string logPath = "";
            try
            {
                var result = await Task.Run(() =>
                {
                    string dir = Path.Combine(Home, "logs");
                    Directory.CreateDirectory(dir);
                    logPath = Path.Combine(dir, DateTime.Now.ToString("yyyyMMdd-HHmmss-fff") +
                        "-" + Guid.NewGuid().ToString("N")[..8] + ".jsonl");
                    using var fs = new FileStream(logPath, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
                    using var writer = new StreamWriter(fs, new UTF8Encoding(true)) { AutoFlush = true };
                    return Organizer.Run(root, dryRun, writer);
                });
                status.Text = dryRun ? "移動予定の確認が完了しました。" : "写真の整理が終了しました。";
                string message = (dryRun ? "移動予定" : "整理した写真") + $"：{(dryRun ? result.Planned : result.Moved)} 枚\n" +
                    $"整理済み：{result.Already} 枚\n同名のため別名{(dryRun ? "予定" : "保存")}：{result.Renamed} 枚\n" +
                    $"撮影日時不明：{result.Unknown} 枚\n取り込み直後・使用中：{result.Busy} 枚\n" +
                    $"対象外ファイル：{result.Unsupported} 件\nリンク等：{result.Reparse} 件\nエラー：{result.Errors} 件\n\n" +
                    (dryRun ? "写真は移動していません。\n" : "") +
                    (result.Busy > 0 ? "取り込み完了後、1分以上待って再度実行してください。\n" : "") +
                    "詳しい移動先は「記録を開く」から確認できます。";
                MessageBox.Show(this, message, status.Text, MessageBoxButtons.OK,
                    result.Errors > 0 ? MessageBoxIcon.Warning : MessageBoxIcon.Information);
            }
            catch (Exception ex)
            {
                status.Text = "途中で停止しました。";
                MessageBox.Show(this, "一部の写真は移動済みの可能性があります。記録を確認してください。\n"
                    + logPath + "\n\n" + ex.Message, "整理中にエラー", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            finally
            {
                running = false;
                foreach (var b in new[] { execute, preview, change, logs, close }) b.Enabled = true;
            }
        }
    }
}
