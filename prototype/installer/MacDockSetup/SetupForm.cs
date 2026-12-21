using System.Diagnostics;
using System.IO;
using Drawing = System.Drawing;
using WinForms = System.Windows.Forms;

namespace MacDockSetup;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        var silent = args.Any(a => a.Equals("--silent", StringComparison.OrdinalIgnoreCase) ||
                                   a.Equals("/S", StringComparison.OrdinalIgnoreCase) ||
                                   a.Equals("/silent", StringComparison.OrdinalIgnoreCase));

        if (silent)
        {
            // 无人值守安装：默认选项（开机自启 + 桌面/开始菜单快捷方式）。
            //
            // 自动更新调用时会多带两个参数，缺了它们就会出问题：
            //   --dir "路径"  装到原安装目录。不带的话永远装到默认路径，
            //                 用户在界面版里改过目录的，更新后就变成两份程序同时存在。
            //   --launch      装完启动新版本。自动更新的整个过程中用户是不在场的，
            //                 装完不启动就等于 Dock 消失了。
            //
            // 全程写 setup.log：--silent 没有界面，失败必须留下痕迹。
            // 之前这里 catch 完直接 return 1，实测出现过"点了立即重启更新、Dock 退掉后再没起来，
            // 注册表版本没变、也找不到任何错误"的死胡同。
            var logPath = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "MacDockPrototype", "setup.log");
            void Log(string s)
            {
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(logPath)!);
                    File.AppendAllText(logPath, $"{DateTime.Now:HH:mm:ss.fff} {s}{Environment.NewLine}");
                }
                catch { /* 连日志都写不了就只能放弃记录 */ }
            }

            var opt = new Installer.Options();
            var finalDir = opt.Dir;
            try
            {
                var dirArg = ArgValue(args, "--dir");
                if (!string.IsNullOrWhiteSpace(dirArg)) opt.Dir = dirArg!;

                Log($"start dir={opt.Dir} args={string.Join(' ', args)}");
                finalDir = Installer.Run(opt, Log);
                Log("install ok, version=" + InstallInfo.Version + " dir=" + finalDir);

                if (args.Any(a => a.Equals("--launch", StringComparison.OrdinalIgnoreCase)))
                {
                    var exe = Path.Combine(finalDir, "MacDockPrototype.exe");
                    if (File.Exists(exe))
                    {
                        // 用 ShellExecute 启动：脱离安装器进程树，
                        // 安装器退得快，不会拖住新程序的句柄
                        try
                        {
                            Process.Start(new ProcessStartInfo(exe) { UseShellExecute = true });
                            Log("launched " + exe);
                        }
                        catch (Exception ex) { Log("launch failed: " + ex.Message); }
                    }
                    else Log("exe missing: " + exe);
                }
                return 0;
            }
            catch (Exception ex)
            {
                Log("FAILED " + ex);
                // 装坏了不能静默消失：先从备份还原旧版本并重新拉起，再弹一个可见的失败提示。
                var recovered = false;
                try { recovered = Installer.RecoverFromBackup(finalDir, Log); }
                catch (Exception rex) { Log("recover failed " + rex); }
                Log("silent failure handled: recovered=" + recovered);
                try { ShowSilentFailure(ex, recovered, logPath); }
                catch (Exception dex) { Log("failure dialog failed: " + dex.Message); }
                return 1;
            }
        }

        WinForms.Application.EnableVisualStyles();
        WinForms.Application.SetCompatibleTextRenderingDefault(false);
        WinForms.Application.Run(new SetupForm());
        return 0;
    }

    /// <summary>取 "--dir 值" 或 "--dir=值" 两种写法里的值。</summary>
    private static string? ArgValue(string[] args, string name)
    {
        for (var i = 0; i < args.Length; i++)
        {
            if (args[i].Equals(name, StringComparison.OrdinalIgnoreCase))
                return i + 1 < args.Length ? args[i + 1] : null;
            if (args[i].StartsWith(name + "=", StringComparison.OrdinalIgnoreCase))
                return args[i][(name.Length + 1)..];
        }
        return null;
    }

    /// <summary>
    /// --silent 失败时的可见提示（30 秒自动关闭）。
    /// 以前失败只写 setup.log 就 return 1：用户点了「立即重启更新」，Dock 退掉后什么都没发生。
    /// </summary>
    private static void ShowSilentFailure(Exception ex, bool recovered, string logPath)
    {
        using var dlg = new WinForms.Form
        {
            Text = "MacDock 更新失败",
            FormBorderStyle = WinForms.FormBorderStyle.FixedDialog,
            MaximizeBox = false,
            MinimizeBox = false,
            StartPosition = WinForms.FormStartPosition.CenterScreen,
            TopMost = true,
            ClientSize = new Drawing.Size(520, 220),
            BackColor = Drawing.Color.White,
            Font = new Drawing.Font("Microsoft YaHei UI", 9.5F),
        };
        dlg.Controls.Add(new WinForms.Label
        {
            Text = "MacDock 自动更新失败",
            Location = new Drawing.Point(20, 16),
            AutoSize = true,
            Font = new Drawing.Font("Microsoft YaHei UI", 13F, Drawing.FontStyle.Bold),
        });
        dlg.Controls.Add(new WinForms.Label
        {
            Text = (recovered
                       ? "已自动恢复到更新前的版本并重新启动 MacDock。"
                       : "自动恢复旧版本也失败了，请重新下载安装包手动安装。") +
                   "\n\n原因：" + ex.Message +
                   "\n日志：" + logPath,
            Location = new Drawing.Point(20, 52),
            Size = new Drawing.Size(480, 110),
            AutoEllipsis = true,
        });
        var ok = new WinForms.Button
        {
            Text = "知道了",
            Location = new Drawing.Point(416, 172),
            Size = new Drawing.Size(88, 30),
            FlatStyle = WinForms.FlatStyle.System,
        };
        ok.Click += (_, _) => dlg.Close();
        dlg.Controls.Add(ok);
        using var timer = new WinForms.Timer { Interval = 30000 };
        timer.Tick += (_, _) => { timer.Stop(); dlg.Close(); };
        dlg.Shown += (_, _) => timer.Start();
        dlg.ShowDialog();
    }
}

internal sealed class SetupForm : WinForms.Form
{
    private readonly WinForms.TextBox _dirBox;
    private readonly WinForms.CheckBox _chkAutoStart;
    private readonly WinForms.CheckBox _chkDesktop;
    private readonly WinForms.CheckBox _chkStartMenu;
    private readonly WinForms.CheckBox _chkLaunch;
    private readonly WinForms.CheckBox _chkMiniCode;
    private readonly WinForms.ProgressBar _bar;
    private readonly WinForms.Label _status;
    private readonly WinForms.Button _btnInstall;
    private readonly WinForms.Button _btnClose;
    private readonly WinForms.TextBox _log;

    private bool _busy;
    private bool _installed;

    public SetupForm()
    {
        Text = "MacDock 安装程序";
        FormBorderStyle = WinForms.FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        StartPosition = WinForms.FormStartPosition.CenterScreen;
        ClientSize = new Drawing.Size(560, 470);
        BackColor = Drawing.Color.FromArgb(0xF7, 0xF7, 0xFA);
        Font = new Drawing.Font("Microsoft YaHei UI", 9F);
        Icon = TryLoadIcon();

        var icon = new WinForms.PictureBox
        {
            Location = new Drawing.Point(20, 18),
            Size = new Drawing.Size(48, 48),
            SizeMode = WinForms.PictureBoxSizeMode.Zoom,
            Image = Icon?.ToBitmap(),
        };
        Controls.Add(icon);

        Controls.Add(new WinForms.Label
        {
            Text = "MacDock Desktop",
            Location = new Drawing.Point(80, 18),
            AutoSize = true,
            Font = new Drawing.Font("Microsoft YaHei UI", 15F, Drawing.FontStyle.Bold),
        });
        Controls.Add(new WinForms.Label
        {
            Text = "桌面 Dock · 顶部灵动岛 · 音乐与录屏控制 · MiniCode",
            Location = new Drawing.Point(82, 50),
            AutoSize = true,
            ForeColor = Drawing.Color.FromArgb(0x66, 0x66, 0x70),
        });

        Controls.Add(new WinForms.Label
        {
            Text = "安装位置",
            Location = new Drawing.Point(20, 84),
            AutoSize = true,
        });

        _dirBox = new WinForms.TextBox
        {
            Location = new Drawing.Point(20, 108),
            Width = 440,
            Text = InstallInfo.DefaultInstallDir,
        };
        Controls.Add(_dirBox);

        var browse = new WinForms.Button
        {
            Text = "浏览…",
            Location = new Drawing.Point(468, 107),
            Size = new Drawing.Size(72, 26),
            FlatStyle = WinForms.FlatStyle.System,
        };
        browse.Click += OnBrowse;
        Controls.Add(browse);

        _chkAutoStart = NewCheck("开机自动启动（推荐）", 148);
        _chkAutoStart.Checked = true;
        _chkDesktop = NewCheck("在桌面创建快捷方式", 174);
        _chkDesktop.Checked = true;
        _chkStartMenu = NewCheck("创建开始菜单快捷方式", 200);
        _chkStartMenu.Checked = true;
        _chkLaunch = NewCheck("安装完成后立即启动 MacDock", 226);
        _chkLaunch.Checked = true;
        _chkMiniCode = NewCheck("启动时开启灵动岛与 MiniCode 联动", 226);
        _chkMiniCode.Left = 270;
        _chkMiniCode.Checked = true;
        _chkLaunch.CheckedChanged += (_, _) => _chkMiniCode.Enabled = _chkLaunch.Checked;

        _bar = new WinForms.ProgressBar
        {
            Location = new Drawing.Point(20, 264),
            Size = new Drawing.Size(520, 8),
            Style = WinForms.ProgressBarStyle.Continuous,
            Maximum = 100,
        };
        Controls.Add(_bar);

        _status = new WinForms.Label
        {
            Text = "点「安装」开始",
            Location = new Drawing.Point(20, 280),
            AutoSize = true,
            ForeColor = Drawing.Color.FromArgb(0x44, 0x44, 0x4C),
        };
        Controls.Add(_status);

        _log = new WinForms.TextBox
        {
            Location = new Drawing.Point(20, 304),
            Size = new Drawing.Size(520, 106),
            Multiline = true,
            ReadOnly = true,
            ScrollBars = WinForms.ScrollBars.Vertical,
            BackColor = Drawing.Color.White,
            BorderStyle = WinForms.BorderStyle.FixedSingle,
            Font = new Drawing.Font("Consolas", 8.5F),
        };
        Controls.Add(_log);

        _btnInstall = new WinForms.Button
        {
            Text = "安装",
            Location = new Drawing.Point(348, 420),
            Size = new Drawing.Size(104, 32),
            FlatStyle = WinForms.FlatStyle.Flat,
            BackColor = Drawing.Color.FromArgb(0x0A, 0x84, 0xFF),
            ForeColor = Drawing.Color.White,
        };
        _btnInstall.FlatAppearance.BorderSize = 0;
        _btnInstall.Click += OnInstall;
        Controls.Add(_btnInstall);

        _btnClose = new WinForms.Button
        {
            Text = "取消",
            Location = new Drawing.Point(460, 420),
            Size = new Drawing.Size(80, 32),
            FlatStyle = WinForms.FlatStyle.System,
        };
        _btnClose.Click += (_, _) => Close();
        Controls.Add(_btnClose);

        Log("无需管理员权限：文件装到当前用户的 LocalAppData，快捷方式和开机自启都在 HKCU。");
        if (!Installer.DesktopRuntimePresent())
        {
            Log("警告：没有检测到 .NET 8 桌面运行时，MacDock 装完可能起不来。");
            Log("下载：https://dotnet.microsoft.com/download/dotnet/8.0 （Desktop Runtime x64）");
        }
    }

    private WinForms.CheckBox NewCheck(string text, int y)
    {
        var c = new WinForms.CheckBox { Text = text, Location = new Drawing.Point(22, y), AutoSize = true };
        Controls.Add(c);
        return c;
    }

    private static Drawing.Icon? TryLoadIcon()
    {
        try { return Drawing.Icon.ExtractAssociatedIcon(WinForms.Application.ExecutablePath); }
        catch { return null; }
    }

    private void OnBrowse(object? sender, EventArgs e)
    {
        using var dlg = new WinForms.FolderBrowserDialog
        {
            Description = "选择安装位置",
            SelectedPath = Directory.Exists(_dirBox.Text) ? _dirBox.Text : InstallInfo.DefaultInstallDir,
            UseDescriptionForTitle = true,
        };
        if (dlg.ShowDialog(this) == WinForms.DialogResult.OK) _dirBox.Text = dlg.SelectedPath;
    }

    private void Log(string line) => _log.AppendText(line + Environment.NewLine);

    private void SetStatus(string text, int percent)
    {
        _status.Text = text;
        _bar.Value = Math.Clamp(percent, 0, 100);
        _status.Refresh();
    }

    // ---------------- 安装 ----------------

    private async void OnInstall(object? sender, EventArgs e)
    {
        if (_busy) return;

        if (_installed)
        {
            Close();
            return;
        }

        var dir = _dirBox.Text.Trim();
        if (dir.Length == 0)
        {
            WinForms.MessageBox.Show(this, "请先选一个安装位置。", "MacDock", WinForms.MessageBoxButtons.OK,
                WinForms.MessageBoxIcon.Warning);
            return;
        }

        // 已经在跑的话必须关掉：单实例锁会让新装的程序静默退出，用户会以为装失败
        if (Installer.IsRunning(out var runningPath))
        {
            var ans = WinForms.MessageBox.Show(this,
                "检测到 MacDock 正在运行" +
                (string.IsNullOrEmpty(runningPath) ? "" : "（" + runningPath + "）") +
                "。\n\n安装程序需要先关闭它（关闭时会自动恢复 Windows 任务栏）。是否继续？",
                "MacDock 安装程序", WinForms.MessageBoxButtons.YesNo, WinForms.MessageBoxIcon.Question);
            if (ans != WinForms.DialogResult.Yes) return;
        }

        _busy = true;
        _btnInstall.Enabled = false;
        _btnClose.Enabled = false;
        _dirBox.Enabled = false;
        foreach (var c in new[] { _chkAutoStart, _chkDesktop, _chkStartMenu, _chkLaunch, _chkMiniCode }) c.Enabled = false;

        var opt = new Installer.Options
        {
            Dir = dir,
            AutoStart = _chkAutoStart.Checked,
            DesktopShortcut = _chkDesktop.Checked,
            StartMenuShortcut = _chkStartMenu.Checked,
        };

        var finalDir = dir;
        try
        {
            finalDir = await Task.Run(() => Installer.Run(opt, Log, (text, percent) => Ui(() => SetStatus(text, percent))));
            _dirBox.Text = finalDir;   // 可能自动改成子目录了，界面显示真实安装位置
            _installed = true;
            _btnInstall.Enabled = true;
            _btnInstall.Text = "完成";
            _btnClose.Text = "关闭";
            _btnClose.Enabled = true;
            SetStatus("安装完成", 100);
            Log("—— 安装完成 ——");
        }
        catch (Exception ex)
        {
            _busy = false;
            _btnInstall.Enabled = true;
            _btnClose.Enabled = true;
            SetStatus("安装失败：" + ex.Message, 0);
            Log("错误：" + ex);
            WinForms.MessageBox.Show(this, "安装失败：" + ex.Message, "MacDock 安装程序",
                WinForms.MessageBoxButtons.OK, WinForms.MessageBoxIcon.Error);
            return;
        }

        _busy = false;

        if (_chkLaunch.Checked)
        {
            var exe = Path.Combine(finalDir, InstallInfo.ExeName);
            if (File.Exists(exe))
            {
                try
                {
                    var start = new ProcessStartInfo(exe) { UseShellExecute = true, WorkingDirectory = finalDir };
                    if (_chkMiniCode.Checked) start.ArgumentList.Add("--enable-minicode");
                    Process.Start(start);
                    Log("已启动 MacDock。");
                }
                catch (Exception ex)
                {
                    Log("启动失败：" + ex.Message);
                }
            }
        }
    }

    private void Ui(Action action)
    {
        if (IsDisposed) return;
        if (InvokeRequired) BeginInvoke(action);
        else action();
    }
}
