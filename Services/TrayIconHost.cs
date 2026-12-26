using System.Diagnostics;
using System.Drawing;
using System.Windows.Forms;

namespace PoB2UpgradeFinder.Services;

public sealed class TrayIconHost : IDisposable
{
    private Thread? _thread;
    private ApplicationContext? _context;
    private NotifyIcon? _notifyIcon;
    private Icon? _icon;
    private readonly ManualResetEventSlim _ready = new(false);
    private bool _disposed;

    public void Start(string localUrl, string dataDir, IHostApplicationLifetime lifetime)
    {
        if (_thread != null) return;

        _thread = new Thread(() =>
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            _icon = LoadAppIcon();
            var menu = new ContextMenuStrip();

            var openItem = new ToolStripMenuItem("Abrir no navegador");
            openItem.Font = new Font(openItem.Font, FontStyle.Bold);
            openItem.Click += (_, _) => OpenUrl(localUrl);
            menu.Items.Add(openItem);

            var dataItem = new ToolStripMenuItem("Abrir pasta de dados");
            dataItem.Click += (_, _) => OpenFolder(dataDir);
            menu.Items.Add(dataItem);

            menu.Items.Add(new ToolStripSeparator());

            var exitItem = new ToolStripMenuItem("Sair");
            exitItem.Click += (_, _) =>
            {
                HideIcon();
                lifetime.StopApplication();
            };
            menu.Items.Add(exitItem);

            var tipText = $"PoB2 Upgrade Finder (v{AppUpdateService.CurrentVersion})";
            if (tipText.Length > 63) tipText = tipText[..63];

            _notifyIcon = new NotifyIcon
            {
                Icon = _icon,
                Text = tipText,
                ContextMenuStrip = menu,
                Visible = true
            };

            _notifyIcon.MouseClick += (_, e) =>
            {
                if (e.Button == MouseButtons.Left)
                    OpenUrl(localUrl);
            };
            _notifyIcon.DoubleClick += (_, _) => OpenUrl(localUrl);

            _context = new ApplicationContext();
            lifetime.ApplicationStopping.Register(ExitThread);

            _ready.Set();
            Application.Run(_context);

            HideIcon();
            menu.Dispose();
            _notifyIcon?.Dispose();
            _notifyIcon = null;
            _icon?.Dispose();
            _icon = null;
        })
        {
            IsBackground = true,
            Name = "PoB2-Tray-STA"
        };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
        _ready.Wait(TimeSpan.FromSeconds(2));
    }

    private void HideIcon()
    {
        try
        {
            if (_notifyIcon != null)
                _notifyIcon.Visible = false;
        }
        catch { }
    }

    private void ExitThread()
    {
        try
        {
            HideIcon();
            _context?.ExitThread();
        }
        catch { }
    }

    private static Icon LoadAppIcon()
    {
        try
        {
            var exe = Environment.ProcessPath;
            if (!string.IsNullOrEmpty(exe) && File.Exists(exe))
            {
                var extracted = Icon.ExtractAssociatedIcon(exe);
                if (extracted != null) return extracted;
            }
        }
        catch { }

        try
        {
            var icoPath = Path.Combine(AppContext.BaseDirectory, "wwwroot", "favicon.ico");
            if (File.Exists(icoPath))
                return new Icon(icoPath);
        }
        catch { }

        return SystemIcons.Application;
    }

    private static void OpenUrl(string url)
    {
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch { }
    }

    private static void OpenFolder(string path)
    {
        try
        {
            if (Directory.Exists(path))
                Process.Start(new ProcessStartInfo("explorer.exe", path) { UseShellExecute = true });
        }
        catch { }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        ExitThread();
        _thread?.Join(TimeSpan.FromSeconds(2));
        _context?.Dispose();
        _ready.Dispose();
    }
}
