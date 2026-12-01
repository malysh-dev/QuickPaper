using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;

using System.Windows;
using System.Windows.Interop;

using Forms = System.Windows.Forms;

internal sealed class QuickPaper : Application
{
    private readonly string settings = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "QuickPaper", "folder.txt");
    private readonly Random random = new Random();
    private Carousel panel;
    private bool applying, choosing;
    private string folder;

    [STAThread]
    private static void Main(string[] args)
    {
        var app = new QuickPaper { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.Startup += delegate {
            app.folder = app.GetFolder();
            if (args.Contains("--folder")) app.ChangeFolder();
            else app.Open();
            app.ExitIfIdle();
        };
        app.Run();
    }

    private void ExitIfIdle()
    {
        if (panel == null && !applying && !choosing) Shutdown();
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
        if (choosing) return;
        choosing = true;
        bool reopen = panel != null;
        if (reopen) panel.Close();
        try { if (ChooseFolder() || reopen) Open(); }
        finally { choosing = false; ExitIfIdle(); }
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

        panel = new Carousel(images, Forms.Screen.FromPoint(Forms.Cursor.Position).Bounds, Apply);
        panel.SourceInitialized += delegate {
            var source = (HwndSource)PresentationSource.FromVisual(panel);
            source.AddHook(delegate(IntPtr hwnd, int message, IntPtr wp, IntPtr lp, ref bool handled) {
                if (message == 0x8002 && wp.ToInt32() == 2)
                {
                    handled = true;
                    Dispatcher.BeginInvoke(new Action(ChangeFolder));
                }
                return IntPtr.Zero;
            });
        };
        panel.Closed += delegate { panel = null; ExitIfIdle(); };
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
                Trace.WriteLine("Explorer wallpaper layer unavailable.");
        }
        catch (Exception error)
        {
            Trace.WriteLine(error);
            Forms.MessageBox.Show("Не удалось применить обои. " + error.Message, "QuickPaper");
        }
        finally { applying = false; ExitIfIdle(); }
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


