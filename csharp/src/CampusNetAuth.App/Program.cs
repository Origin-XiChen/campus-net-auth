using System.Text.Json.Nodes;
using CampusNetAuth;
using CampusNetAuth.App;
using CampusNetAuth.Ui;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        // Velopack：处理安装/更新/卸载生命周期钩子（必须在任何 UI 之前调用）
        try
        {
            Velopack.VelopackApp.Build()
                // 卸载会删程序文件但不知道我们的 Run 键：只移除指向本安装根目录的值，
                // 避免连带删掉另一份绿色部署的自启
                .OnBeforeUninstallFastCallback(_ => Autostart.UninstallIfOwned())
                .Run();
        }
        catch { }

        // 安装版：数据目录在 %APPDATA%；首次启动从 exe 同目录迁移旧数据
        AppInfo.MigrateDataIfNeeded();
        // 守护/界面进程都注册：后台也能弹自绘横幅（懒启动独立 UI 线程）
        NotificationUi.Register();

        var command = args.Length > 0 ? args[0].ToLowerInvariant() : "";
        if (command is "" or "ui") return RunUi(args);
        return Cli.Run(args);
    }

    private static int RunUi(string[] args)
    {
        // 视觉样式要先于任何窗口（包括「界面已在运行」提示）
        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        Application.SetDefaultFont(new Font("Microsoft YaHei UI", 9F));

        using var mutex = new Mutex(true, "CampusNetAuth.UI", out var createdNew);
        if (!createdNew)
        {
            // 已有界面在跑：把它带到前台；窗口还没建出来（正在启动）再提示
            if (!NotificationUi.ActivateMainWindow())
                ThemedDialog.Info(null, AppInfo.AppName, "界面已在运行。");
            return 0;
        }

        // 目录搬走 / 绿色版迁移到安装版：先导入旧数据并登记待清理目录（要在自启自愈之前读 Run 值）
        var legacyDir = LegacyCleanup.Prepare();
        // 然后才把旧的 Run 值改指当前 exe（静默，失败无感）
        Autostart.Repair();

        var firstDeploy = !File.Exists(AppInfo.StatePath);
        if (firstDeploy)
        {
            State.Update(new JsonObject
            {
                ["first_run_at"] = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
            });
        }

        using var server = new ApiServer(firstDeploy, ForeignFiles());
        var url = server.Start();
        // 与 Python 版一致：把本次运行的本地接口地址写进 _ui_trace.log，
        // 供冒烟/排障读取（不含任何凭据）
        try
        {
            File.WriteAllText(Path.Combine(AppInfo.BaseDir, "_ui_trace.log"),
                "cmd_ui entered argv=" + string.Join(' ', args) +
                " version=" + AppInfo.Version + Environment.NewLine +
                "url=" + url + Environment.NewLine);
        }
        catch { }

        // 旧版目录清理放后台：先让窗口出来，再停旧守护/删目录（SHFileOperation 需要 STA）
        if (legacyDir != null)
        {
            var cleanup = new Thread(() =>
            {
                try
                {
                    Thread.Sleep(1200);
                    LegacyCleanup.Cleanup(legacyDir);
                }
                catch (Exception e)
                {
                    Log.Warn("旧版目录清理线程异常: {0}", e.Message);
                }
            })
            {
                IsBackground = true,
                Name = "cna-legacy-cleanup",
            };
            cleanup.SetApartmentState(ApartmentState.STA);
            cleanup.Start();
        }

        // 界面一起来就确保后台守护在跑；关闭界面不会停守护。
        // 只接管"同一份程序"的旧守护，端口被别的部署占用时不动手。
        new Thread(() =>
        {
            try
            {
                Thread.Sleep(2000);
                DaemonGuard.EnsureAfterUiStart();
            }
            catch (Exception e)
            {
                Log.Warn("界面启动守护自检异常: {0}", e.Message);
            }
        })
        {
            IsBackground = true,
            Name = "cna-daemon-guard",
        }.Start();

        Application.Run(new MainForm(server));
        return 0;
    }

    private static List<string> ForeignFiles()
    {
        var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "CampusNetAuth.exe", "CampusNetAuthUninstall.exe", "config.json",
            "cred.bin", "state.json", "campusnet.log", "campusnet.log.1",
            "daemon.pid", "autostart.log", "CampusNetAuthDaemon.vbs",
            "CampusNetAuthUI.vbs", "config.example.json", "README.md",
            "_ui_trace.log",
        };
        var result = new List<string>();
        try
        {
            foreach (var file in Directory.EnumerateFiles(AppInfo.BaseDir))
            {
                var name = Path.GetFileName(file);
                if (known.Contains(name)) continue;
                if (name.EndsWith(AppInfo.UpgradeBackupSuffix, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (name.StartsWith("_CampusNetAuth_update", StringComparison.OrdinalIgnoreCase))
                    continue;
                result.Add(name);
                if (result.Count >= 10) break;
            }
        }
        catch { }
        return result;
    }
}