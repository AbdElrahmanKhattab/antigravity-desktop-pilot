using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace DesktopPilot.Installer;

public partial class App : System.Windows.Application
{
    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        if (e.Args.Any(a => a.Equals("--verify-self", StringComparison.OrdinalIgnoreCase)))
        {
            var hasPayload = InstallerEngine.HasEmbeddedPayload(out long payloadBytes);
            var agyPath = InstallerEngine.FindAgyPath();
            Console.WriteLine($"INSTALLER_VERIFY: hasPayload={hasPayload} payloadBytes={payloadBytes} agyFound={!string.IsNullOrWhiteSpace(agyPath)}");
            Shutdown(hasPayload && payloadBytes > 1_000_000 ? 0 : 1);
            return;
        }

        for (int i = 0; i < e.Args.Length - 1; i++)
        {
            if (e.Args[i].Equals("--render-preview", StringComparison.OrdinalIgnoreCase))
            {
                var outPng = e.Args[i + 1];
                var previewWin = new InstallerWindow();
                previewWin.Show();
                await Task.Delay(250);
                previewWin.UpdateLayout();
                var rtb = new RenderTargetBitmap(
                    Math.Max(1, (int)Math.Ceiling(previewWin.ActualWidth)),
                    Math.Max(1, (int)Math.Ceiling(previewWin.ActualHeight)),
                    96, 96, PixelFormats.Pbgra32);
                rtb.Render(previewWin);
                var enc = new PngBitmapEncoder();
                enc.Frames.Add(BitmapFrame.Create(rtb));
                using (var fs = File.Create(outPng)) enc.Save(fs);
                previewWin.Close();
                Console.WriteLine($"PREVIEW_SAVED={outPng}");
                Shutdown(0);
                return;
            }
        }

        if (e.Args.Any(a => a.Equals("--silent-install", StringComparison.OrdinalIgnoreCase)))
        {
            string? targetDir = null;
            for (int i = 0; i < e.Args.Length - 1; i++)
            {
                if (e.Args[i].Equals("--dir", StringComparison.OrdinalIgnoreCase))
                    targetDir = e.Args[i + 1];
            }
            var opts = new InstallOptions(
                InstallDirectory: targetDir ?? InstallerEngine.DefaultInstallDir,
                DownloadWhisperVoice: e.Args.Any(a => a.Equals("--with-voice", StringComparison.OrdinalIgnoreCase)),
                CreateDesktopShortcut: false,
                CreateStartMenuShortcut: false,
                LaunchAfterInstall: false);
            try
            {
                await InstallerEngine.RunInstallAsync(opts, new Progress<InstallProgress>(p =>
                    Console.WriteLine($"[{p.Percent:0}%] {p.Status}")));
                Console.WriteLine("SILENT_INSTALL_RESULT: OK");
                Shutdown(0);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"SILENT_INSTALL_ERROR: {ex.Message}");
                Shutdown(1);
            }
            return;
        }

        var win = new InstallerWindow();
        MainWindow = win;
        win.Show();
    }
}
