using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using TriagePlus.App.Views;

namespace TriagePlus.App;

/// <summary>
/// "TriagePlus.exe --render-to folder" opens the window, saves a picture of it, runs a quick
/// collection through the UI, then saves light and dark pictures of the result and quits.
/// CI uses this to check the window actually loads and lays out properly.
/// </summary>
internal static class UiSnapshot
{
    public const string Flag = "--render-to";

    public static async Task RunAsync(Application app, string folder)
    {
        Directory.CreateDirectory(folder);

        try
        {
            var main = new MainWindow();
            app.MainWindow = main;
            main.Show();
            var vm = main.ViewModel;
            vm.Ticket = "J-10482";
            vm.Technician = "Emile";
            vm.Symptoms = "Customer says it restarts on its own while gaming, about twice a day, since last week.";
            await Settle(main);
            await SaveAt(main, 1180, 800, Path.Combine(folder, "main-idle-light.png"));

            vm.SelectedProfile = Collection.Profiles.Gaming;
            vm.LongThermal = true;
            await Settle(main);
            await SaveAt(main, 1180, 800, Path.Combine(folder, "main-idle-gaming-light.png"));
            vm.LongThermal = false;
            vm.SelectedProfile = Collection.Profiles.General;

            // A quick run with the fast parts only, so there are real findings to show.
            foreach (var s in vm.Sections)
            {
                s.IsSelected = s.Collector.Id is "system" or "performance" or "storage" or "security";
            }

            vm.OutputFolder = Path.Combine(folder, "reports");
            await vm.RunAsync();
            await Settle(main);
            await SaveAt(main, 1180, 800, Path.Combine(folder, "main-done-light.png"));

            app.ThemeMode = ThemeMode.Dark;
            await Settle(main);
            await SaveAt(main, 1180, 800, Path.Combine(folder, "main-done-dark.png"));

            app.Shutdown(vm.Result is null ? 3 : 0);
        }
        catch (Exception ex)
        {
            await File.WriteAllTextAsync(Path.Combine(folder, "error.txt"), ex.ToString());
            app.Shutdown(2);
        }
    }

    // Give WPF a moment to finish layout, data binding and rendering.
    private static async Task Settle(Window window)
    {
        await Task.Delay(500);
        await window.Dispatcher.InvokeAsync(() => window.UpdateLayout(), DispatcherPriority.ApplicationIdle);
    }

    // CI screens are small, so scale the content down until a normal desktop size fits, then
    // draw it back at full size. It lays out exactly as it would on a real screen.
    private static async Task SaveAt(Window window, double width, double height, string path)
    {
        if (window.Content is not FrameworkElement content)
        {
            return;
        }

        var fit = Math.Min(1, Math.Min(content.ActualWidth / width, content.ActualHeight / height));
        content.LayoutTransform = new ScaleTransform(fit, fit);

        try
        {
            await Settle(window);
            Save(window, content, content.ActualWidth, content.ActualHeight, path);
        }
        finally
        {
            content.LayoutTransform = Transform.Identity;
            await Settle(window);
        }
    }

    private static void Save(Window window, FrameworkElement content, double width, double height, string path)
    {
        const double scale = 1.25;

        var background = window.Background is SolidColorBrush { Color.A: 255 } solid
            ? solid
            : new SolidColorBrush(Application.Current.ThemeMode == ThemeMode.Dark ? Color.FromRgb(0x20, 0x20, 0x20) : Color.FromRgb(0xF3, 0xF3, 0xF3));

        var visual = new DrawingVisual();
        using (var context = visual.RenderOpen())
        {
            context.DrawRectangle(background, null, new Rect(0, 0, width, height));

            // A brush stretches everything the visual draws into the rectangle, including parts
            // scrolled out of view, which squashes the picture. Draw exactly the window's area,
            // worked out in the parent's coordinates so the layout transform is included.
            var brush = new VisualBrush(content);
            if (VisualTreeHelper.GetParent(content) is Visual parent)
            {
                brush.ViewboxUnits = BrushMappingMode.Absolute;
                brush.Viewbox = content.TransformToAncestor(parent).TransformBounds(new Rect(0, 0, width, height));
            }

            context.DrawRectangle(brush, null, new Rect(0, 0, width, height));
        }

        var bitmap = new RenderTargetBitmap(
            (int)Math.Ceiling(width * scale),
            (int)Math.Ceiling(height * scale),
            96 * scale,
            96 * scale,
            PixelFormats.Pbgra32);
        bitmap.Render(visual);

        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var file = File.Create(path);
        encoder.Save(file);
    }
}
