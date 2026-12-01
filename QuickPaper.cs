using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using Forms = System.Windows.Forms;

internal sealed class QuickPaper : Application
{
    private const int HotKeyId = 1;
    private const string HotKeyLabel = "Ctrl+Alt+F8";
    private const int OpenMessage = 0x8001;
    private const string ListenerName = "QuickPaper.WallpaperPicker";
    private static readonly IntPtr MessageParent = new IntPtr(-3);
    private readonly string settings = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "QuickPaper", "folder.txt");
    private readonly Random random = new Random();
    private HwndSource listener;
    private Forms.NotifyIcon tray;
    private Carousel panel;
    private bool applying;
    private string folder;

    [STAThread]
    private static void Main(string[] args)
    {
        bool firstInstance;
        using (var instance = new Mutex(true, @"Local\QuickPaper.WallpaperPicker", out firstInstance))
        {
            if (!firstInstance)
            {
                IntPtr handle = Native.FindWindowEx(MessageParent, IntPtr.Zero, null, ListenerName);
                if (handle != IntPtr.Zero)
                {
                    uint owner;
                    Native.GetWindowThreadProcessId(handle, out owner);
                    Native.AllowSetForegroundWindow(owner);
                    Native.PostMessage(handle, OpenMessage, IntPtr.Zero, IntPtr.Zero);
                }
                return;
            }

            var application = new QuickPaper { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            application.Startup += delegate { application.Initialize(args); };
            application.Run();
        }
    }

    private void Initialize(string[] args)
    {
        folder = GetFolder();
        listener = new HwndSource(new HwndSourceParameters(ListenerName) {
            ParentWindow = MessageParent, WindowStyle = 0, Width = 0, Height = 0
        });
        listener.AddHook(OnMessage);
        bool hotKey = Native.RegisterHotKey(listener.Handle, HotKeyId, 0x4003, 0x77);

        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("Открыть обои", null, delegate { Open(); });
        menu.Items.Add("Выбрать папку…", null, delegate { ChangeFolder(); });
        menu.Items.Add("Выход", null, delegate { Shutdown(); });
        tray = new Forms.NotifyIcon {
            Icon = System.Drawing.SystemIcons.Application,
            ContextMenuStrip = menu,
            Text = hotKey ? "QuickPaper (" + HotKeyLabel + ")" : "QuickPaper",
            Visible = true
        };
        tray.MouseClick += delegate(object sender, Forms.MouseEventArgs e) {
            if (e.Button == Forms.MouseButtons.Left) Open();
        };
        if (!hotKey)
            tray.ShowBalloonTip(4500, "QuickPaper", HotKeyLabel + " занято. Открыть панель можно значком в трее.", Forms.ToolTipIcon.Info);
        if (!args.Contains("--tray"))
            Dispatcher.BeginInvoke(new Action(Open), DispatcherPriority.ApplicationIdle);
    }

    private string GetFolder()
    {
        if (File.Exists(settings))
        {
            string saved = File.ReadAllText(settings).Trim();
            if (Directory.Exists(saved)) return saved;
        }

        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Web", "Wallpaper");
    }

    private IntPtr OnMessage(IntPtr handle, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (message == OpenMessage || (message == 0x0312 && wParam.ToInt32() == HotKeyId))
        {
            handled = true;
            Dispatcher.BeginInvoke(new Action(delegate {
                if (panel != null && message != OpenMessage) panel.Close();
                else Open();
            }));
        }
        return IntPtr.Zero;
    }

    private static IEnumerable<string> FindImages(string path)
    {
        IEnumerable<string> files;
        string[] children;
        try
        {
            files = Directory.GetFiles(path);
            children = Directory.GetDirectories(path);
        }
        catch (UnauthorizedAccessException) { yield break; }
        catch (IOException) { yield break; }

        foreach (string file in files)
        {
            string extension = Path.GetExtension(file).ToLowerInvariant();
            if (extension == ".jpg" || extension == ".jpeg" || extension == ".png" || extension == ".bmp")
                yield return file;
        }
        foreach (string child in children)
        {
            FileAttributes attributes;
            try { attributes = File.GetAttributes(child); }
            catch (IOException) { continue; }
            catch (UnauthorizedAccessException) { continue; }
            if ((attributes & FileAttributes.ReparsePoint) != 0) continue;
            foreach (string file in FindImages(child)) yield return file;
        }
    }

    private bool ChooseFolder()
    {
        string start = Directory.Exists(folder) && File.Exists(settings) ? folder :
            Environment.GetFolderPath(Environment.SpecialFolder.MyPictures);
        using (var dialog = new Forms.FolderBrowserDialog { SelectedPath = start, ShowNewFolderButton = false,
            Description = "Выберите папку с обоями. Картинки в подпапках тоже появятся в карусели." })
        {
            while (dialog.ShowDialog() == Forms.DialogResult.OK)
            {
                string chosen = dialog.SelectedPath;
                if (!FindImages(chosen).Any())
                {
                    Forms.MessageBox.Show("В папке нет изображений JPG, PNG или BMP. Выберите другую папку.", "QuickPaper");
                    continue;
                }
                Directory.CreateDirectory(Path.GetDirectoryName(settings));
                File.WriteAllText(settings, chosen);
                folder = chosen;
                return true;
            }
        }
        return false;
    }

    private void ChangeFolder()
    {
        bool reopen = panel != null;
        if (reopen) panel.Close();
        if (ChooseFolder() || reopen) Open();
    }

    private void Open()
    {
        if (applying) return;
        if (panel != null) { panel.Activate(); return; }
        string[] images;
        do
        {
            images = FindImages(folder).OrderBy(path => path, StringComparer.CurrentCultureIgnoreCase).ToArray();
        } while (images.Length == 0 && ChooseFolder());
        if (images.Length == 0) return;

        panel = new Carousel(images, Forms.Screen.FromPoint(Forms.Cursor.Position).Bounds, Apply, ChangeFolder);
        panel.Closed += delegate { panel = null; };
        panel.Show();
        panel.Activate();
    }

    private async void Apply(string path)
    {
        applying = true;
        try
        {
            panel.Close();
            bool animated = await DesktopTransition.Apply(path, random);
            if (!animated)
                tray.ShowBalloonTip(4500, "QuickPaper", "Обои сменились сразу. Слой анимации рабочего стола недоступен.", Forms.ToolTipIcon.Info);
        }
        catch (Exception error)
        {
            Trace.WriteLine(error);
            tray.ShowBalloonTip(4500, "QuickPaper", "Не удалось применить обои. " + error.Message, Forms.ToolTipIcon.Error);
        }
        finally { applying = false; }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        if (tray != null)
        {
            tray.Visible = false;
            tray.ContextMenuStrip.Dispose();
            tray.Dispose();
        }
        if (listener != null)
        {
            Native.UnregisterHotKey(listener.Handle, HotKeyId);
            listener.Dispose();
        }
        base.OnExit(e);
    }
}

internal static class Native
{
    internal delegate bool EnumWindow(IntPtr window, IntPtr context);

    [DllImport("user32.dll")] internal static extern bool RegisterHotKey(IntPtr hwnd, int id, uint modifiers, uint key);
    [DllImport("user32.dll")] internal static extern bool UnregisterHotKey(IntPtr hwnd, int id);
    [DllImport("user32.dll")] internal static extern bool PostMessage(IntPtr hwnd, int message, IntPtr wparam, IntPtr lparam);
    [DllImport("user32.dll")] internal static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
    [DllImport("user32.dll")] internal static extern bool AllowSetForegroundWindow(uint pid);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] internal static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string cls, string name);
    [DllImport("user32.dll")] internal static extern bool EnumWindows(EnumWindow callback, IntPtr context);
    [DllImport("user32.dll")] internal static extern IntPtr SendMessageTimeout(IntPtr hwnd, uint message, IntPtr wparam, IntPtr lparam, uint flags, uint timeout, out IntPtr result);
    [DllImport("user32.dll")] internal static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int width, int height, uint flags);
    [DllImport("user32.dll")] internal static extern bool SetLayeredWindowAttributes(IntPtr hwnd, uint key, byte alpha, uint flags);
    [DllImport("user32.dll")] internal static extern bool IsWindowVisible(IntPtr hwnd);
    [DllImport("user32.dll")] internal static extern bool ScreenToClient(IntPtr hwnd, ref System.Drawing.Point point);
    [DllImport("user32.dll")] internal static extern uint GetDpiForWindow(IntPtr hwnd);
}

