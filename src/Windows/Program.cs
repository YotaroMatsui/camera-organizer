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
        private readonly Button import = new() { Text = "スマホから写真を取り込む", Width = 540, Height = 66 };
        private readonly Button cancelImport = new() { Text = "取り込みを中止", Width = 220, Height = 46, Visible = false };
        private CancellationTokenSource? importCancellation;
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
            ClientSize = new Size(620, 455);
            MinimumSize = new Size(630, 485);
            Icon = System.Drawing.Icon.ExtractAssociatedIcon(Environment.ProcessPath!);
            var layout = new FlowLayoutPanel {
                Dock = DockStyle.Fill, AutoScroll = true, FlowDirection = FlowDirection.TopDown,
                WrapContents = false, Padding = new Padding(18)
            };
            layout.Controls.Add(new Label { Text = "写真を年・月別に整理", AutoSize = true, Font = new Font(Font.FontFamily, 19F, FontStyle.Bold) });
            folder.Margin = new Padding(3, 14, 3, 10);
            layout.Controls.Add(folder);
            layout.Controls.Add(new Label { Text = "撮影日時が分かる写真を移動します。元の写真は上書きしません。", AutoSize = true, MaximumSize = new Size(560, 0) });
            layout.Controls.Add(import);
            layout.Controls.Add(cancelImport);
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
            import.Click += async (_, _) => await ImportAsync();
            cancelImport.Click += (_, _) => { importCancellation?.Cancel(); status.Text = "中止しています…"; };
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

        private T? Choose<T>(string title, string prompt, T[] entries, bool verifyOption, out bool verify) where T : class
        {
            using var dialog = new Form { Text = title, Font = Font, Icon = Icon,
                StartPosition = FormStartPosition.CenterParent, ClientSize = new Size(570,240),
                FormBorderStyle = FormBorderStyle.FixedDialog, MaximizeBox = false, MinimizeBox = false };
            var label = new Label { Text = prompt, Location = new Point(15,15), Size = new Size(540,70) };
            var combo = new ComboBox { Location = new Point(15,90), Width = 540,
                DropDownStyle = ComboBoxStyle.DropDownList };
            combo.Items.AddRange(entries.Cast<object>().ToArray()); combo.SelectedIndex = 0;
            var check = new CheckBox { Text = "毎回全ファイルを読み直して厳密に比較する", AutoSize = true,
                Location = new Point(15,130), Visible = verifyOption };
            var ok = new Button { Text = "この項目を選ぶ", DialogResult = DialogResult.OK, Location = new Point(180,180), Size = new Size(175,44) };
            var no = new Button { Text = "キャンセル", DialogResult = DialogResult.Cancel, Location = new Point(365,180), Size = new Size(155,44) };
            dialog.Controls.AddRange(new Control[] { label,combo,check,ok,no });
            dialog.AcceptButton = ok; dialog.CancelButton = no;
            bool accepted = dialog.ShowDialog(this) == DialogResult.OK;
            verify = accepted && check.Checked;
            return accepted ? combo.SelectedItem as T : null;
        }

        private async Task ImportAsync()
        {
            if (running) return;
            running = true;
            importCancellation = new CancellationTokenSource();
            var token = importCancellation.Token;
            foreach (var b in new[] { import,execute,preview,change,logs,close }) b.Enabled = false;
            MediaDevices.MediaDevice? device = null;
            try
            {
                Organizer.ValidateRoot(root);
                status.Text = "USBで接続された端末を探しています…";
                var devices = await Task.Run(UsbDevices.ListDevices);
                if (devices.Length == 0)
                {
                    MessageBox.Show(this,"USBでスマホをつないでロックを解除してください。\niPhoneは「信頼」または「許可」、Androidは「ファイル転送」または「写真転送」を選んでください。","端末が見つかりません",MessageBoxButtons.OK,MessageBoxIcon.Information);
                    return;
                }
                var choice = Choose("スマートフォンを選択","取り込む端末を選んでください。",devices,false,out _);
                if (choice is null) return;
                device = choice.Device;
                status.Text = "端末のフォルダーを読み込んでいます…";
                var folders = await Task.Run(() => UsbDevices.ListFolders(device));
                var source = Choose("取り込む場所","端末全体、または DCIM / Pictures などを選んでください。\n写真・動画のみが対象です。",folders,true,out bool verifyAll);
                if (source is null) return;
                cancelImport.Visible = true;
                status.Text = "既存の写真を確認しています…";
                string dir = Path.Combine(Home,"logs");
                Directory.CreateDirectory(dir);
                string logPath = Path.Combine(dir,DateTime.Now.ToString("yyyyMMdd-HHmmss-fff")+"-import-"+Guid.NewGuid().ToString("N")[..8]+".jsonl");
                int scanErrors = 0;
                var progress = new Progress<(int Count,string Name)>(p =>
                {
                    if (!token.IsCancellationRequested) status.Text = $"取り込み確認中：{p.Count} 件\n{p.Name}";
                });
                var result = await Task.Run(() =>
                {
                    using var log = new StreamWriter(logPath,false,new UTF8Encoding(true)) { AutoFlush = true };
                    var items = UsbDevices.Enumerate(source.Folder,token,message =>
                    {
                        scanErrors++;
                        log.WriteLine(JsonSerializer.Serialize(new { action = "device-scan-error",detail = message }));
                    });
                    return UsbImporter.Run(root,Path.Combine(Home,"imports.sqlite"),device.DeviceId,items,log,
                        verifyAll,token,(n,name)=>((IProgress<(int Count,string Name)>)progress).Report((n,name)));
                });
                status.Text = result.Cancelled ? "取り込みを中止しました。" : "取り込みが終了しました。";
                MessageBox.Show(this,
                    $"新しく取り込んだ写真・動画：{result.Imported} 件\n取り込み済み：{result.FastSkipped} 件\n同じ内容のためスキップ：{result.Duplicate} 件\n撮影日時不明（専用フォルダー）：{result.UnknownDate} 件\nエラー：{result.Errors+scanErrors} 件\n\nスマートフォンの写真は削除していません。\n詳しい結果は「記録を開く」から確認できます。",
                    status.Text,MessageBoxButtons.OK,result.Errors+scanErrors > 0 ? MessageBoxIcon.Warning : MessageBoxIcon.Information);
            }
            catch (Exception ex)
            {
                status.Text = "取り込みを終了しました。";
                MessageBox.Show(this,"端末の接続・ロック・転送設定を確認して再度お試しください。\n取り込み済みの写真はそのまま残ります。\n\n"+ex.Message,"取り込みのエラー",MessageBoxButtons.OK,MessageBoxIcon.Warning);
            }
            finally
            {
                if (device != null)
                {
                    try { await Task.Run(device.Disconnect); } catch { }
                }
                importCancellation.Dispose(); importCancellation = null;
                cancelImport.Visible = false;
                running = false;
                foreach (var b in new[] { import,execute,preview,change,logs,close }) b.Enabled = true;
            }
        }

        private async Task RunAsync(bool dryRun)
        {
            if (running) return;
            if (!dryRun && MessageBox.Show(this,
                "次のフォルダー内の写真を移動します。\n\n" + root +
                "\n\n写真の取り込みは終わりましたか？\n初めての場合はバックアップと移動予定の確認をおすすめします。",
                "写真を整理する", MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK) return;
            running = true;
            foreach (var b in new[] { import, execute, preview, change, logs, close }) b.Enabled = false;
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
                foreach (var b in new[] { import, execute, preview, change, logs, close }) b.Enabled = true;
            }
        }
    }
}
