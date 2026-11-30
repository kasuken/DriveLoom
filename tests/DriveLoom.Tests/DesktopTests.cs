using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using DriveLoom.App;

namespace DriveLoom.Tests;

public class DesktopTests
{
    [Fact]
    public async Task Desktop_NavigatesReadOnlySample_AndScansChosenLocalFolder()
    {
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            dispatcher.BeginInvoke(new Action(async () =>
            {
                MainWindow? window = null;
                var fixture = Directory.CreateTempSubdirectory("driveloom-desktop-");
                try
                {
                    var app = Application.Current ?? new DriveLoom.App.App();
                    if (!app.Resources.Contains("Ink")) ((DriveLoom.App.App)app).InitializeComponent();
                    app.ShutdownMode = ShutdownMode.OnExplicitShutdown;
                    window = new MainWindow(Path.Combine(fixture.FullName, "state")) { ShowInTaskbar = false, ShowActivated = false };
                    window.Show();
                    window.SampleButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    window.UpdateLayout();
                    Assert.Contains("illustrative", window.ScopeLabel.Text);
                    Assert.False(window.RescanButton.IsEnabled);
                    Assert.NotEmpty(window.Tiles.Children);
                    if (Environment.GetEnvironmentVariable("DRIVELOOM_SAMPLE_SCREENSHOT") is { Length: > 0 } path)
                    {
                        var visual = (FrameworkElement)window.Content;
                        var bitmap = new RenderTargetBitmap((int)visual.ActualWidth, (int)visual.ActualHeight, 96, 96, PixelFormats.Pbgra32);
                        bitmap.Render(visual);
                        var encoder = new PngBitmapEncoder();
                        encoder.Frames.Add(BitmapFrame.Create(bitmap));
                        using var stream = File.Create(path);
                        encoder.Save(stream);
                    }
                    ((Button)window.Tiles.Children[0]).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Assert.True(window.UpButton.IsEnabled);
                    Assert.Equal("Model library", window.MapHeading.Text);
                    window.UpButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Assert.Equal("Sample workspace", window.MapHeading.Text);
                    window.Nav.SelectedIndex = 1;
                    window.FindingsGrid.SelectedIndex = 0;
                    Assert.False(window.StageButton.IsEnabled);
                    window.FilterBox.Text = "diagnostics";
                    Assert.Equal(2, window.FindingsGrid.Items.Count);
                    var folder = fixture.CreateSubdirectory("workspace");
                    foreach (var name in new[] { "copy.zip", "original.zip" })
                    {
                        var archivePath = Path.Combine(folder.FullName, name);
                        await File.WriteAllTextAsync(archivePath, "duplicate fixture content");
                        File.SetLastWriteTimeUtc(archivePath, DateTime.UtcNow.AddDays(-40));
                    }
                    window.FilterBox.Text = "";
                    window.HashBox.IsChecked = true;
                    await window.Scan(folder.FullName);
                    Assert.Equal(folder.FullName, window.ScopeLabel.Text);
                    Assert.True(window.RescanButton.IsEnabled);
                    Assert.Equal("2", window.FileMetric.Text);
                    Assert.Equal(2, window.FindingsGrid.Items.Count);
                    Assert.Single(window.DupGrid.Items);
                    Assert.Single(window.GrowthGrid.Items);
                    Assert.False(window.StageButton.IsEnabled);
                    finished.SetResult();
                }
                catch (Exception ex) { finished.TrySetException(ex); }
                finally { window?.Close(); fixture.Delete(true); dispatcher.BeginInvokeShutdown(DispatcherPriority.Background); }
            }));
            Dispatcher.Run();
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        await finished.Task.WaitAsync(TimeSpan.FromSeconds(45));
    }
}
