using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace VoiceToHotkey;

public partial class App : Application
{
    public static bool IsRenderPreviewMode { get; private set; }

    public App()
    {
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            LogException(args.ExceptionObject as Exception);
        };
    }

    protected override async void OnStartup(StartupEventArgs e)
    {
        int idx = Array.IndexOf(e.Args, "--render-preview");
        IsRenderPreviewMode = idx >= 0 && idx + 1 < e.Args.Length;

        base.OnStartup(e);

        if (IsRenderPreviewMode)
        {
            string outPath = e.Args[idx + 1];
            await Task.Delay(3800);
            if (MainWindow?.Content is FrameworkElement content && content.ActualWidth > 0 && content.ActualHeight > 0)
            {
                int w = (int)MainWindow.ActualWidth;
                int h = (int)MainWindow.ActualHeight;
                var dv = new DrawingVisual();
                using (var dc = dv.RenderOpen())
                {
                    dc.DrawRectangle(MainWindow.Background, null, new Rect(0, 0, w, h));
                    dc.DrawRectangle(new VisualBrush(content), null, new Rect(14, 14, content.ActualWidth, content.ActualHeight));
                }
                var rtb = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
                rtb.Render(dv);

                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(rtb));
                await using var fs = File.Create(outPath);
                encoder.Save(fs);
            }
            Shutdown(0);
        }
    }

    private static void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        LogException(e.Exception);
        MessageBox.Show(
            $"Ocurrió un error inesperado:\n\n{e.Exception.Message}",
            "VoiceToHotkey — Error",
            MessageBoxButton.OK,
            MessageBoxImage.Error);
        e.Handled = true;
    }

    private static void LogException(Exception? ex)
    {
        if (ex is null)
            return;

        try
        {
            var path = Path.Combine(AppContext.BaseDirectory, "error.log");
            File.AppendAllText(path, $"[{DateTime.Now:O}]\n{ex}\n\n");
        }
        catch
        {
            // Ignore logging error
        }
    }
}
