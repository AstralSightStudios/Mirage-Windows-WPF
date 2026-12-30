using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;

namespace Mirage.Desktop;

public partial class MainWindow
{
    SharedPanel? panel;
    string panelName = "";
    long nextAttempt, waitingSince;
    long sampleStart;
    uint startSequence;
    int updates;
    string? bootDevice;
    long bootTime;
    readonly Dictionary<string, (string Panel, long Elapsed)> firstPicture = new();
    bool pressed, autoFit = true;
    readonly Dictionary<string, int> angles = new();
    int angle;
    double scale = 1;
    int lastX, lastY;

    void StartPanel(State s)
    {
        if (panelName == s.Panel) return;
        StopPanel();
        panelName = s.Panel;
        nextAttempt = waitingSince = Environment.TickCount64;
        CompositionTarget.Rendering += RenderFrame;
    }

    void StopPanel()
    {
        ReleaseFinger();
        CompositionTarget.Rendering -= RenderFrame;
        panel?.Dispose();
        panel = null;
        panelName = "";
        sampleStart = 0;
        Rate.Text = "";
        Screen.Source = null;
        Shot.IsEnabled = false;
    }

    void RenderFrame(object? sender, EventArgs args)
    {
        if (WindowState == WindowState.Minimized || Device is not { } device || panelName == "") return;
        long now = Environment.TickCount64;
        if (panel == null && now < nextAttempt) return;
        try
        {
            panel ??= new SharedPanel(panelName);
            bool changed = panel.ReadFrame();
            CountUpdates(now, changed);
            if (!changed)
            {
                if (Screen.Source == null && now - waitingSince > 8000) PanelHint.Text = "尚未出图，请查看控制台";
                return;
            }
            if (panel.HasPicture && bootDevice == device.Id)
            {
                firstPicture[device.Id] = (panelName, now - bootTime);
                bootDevice = null;
                UpdateState();
            }
            if (Screen.Source == panel.Image) return;
            bool first = Screen.Source == null;
            Screen.Source = panel.Image;
            Standby.Visibility = Visibility.Collapsed;
            Shot.IsEnabled = true;
            ResizePanel();
            if (first) _ = PanelReady(device.Id, panelName);
        }
        catch (FileNotFoundException)
        {
            nextAttempt = now + 300;
            if (now - waitingSince > 5000) PanelHint.Text = "未找到共享画面，请关机后从此版本重新启动";
        }
        catch (Exception ex)
        {
            StopPanel();
            Message.Text = ex.Message;
            PanelHint.Text = "画面读取失败";
            Standby.Visibility = Visibility.Visible;
        }
    }

    private void CountUpdates(long now, bool changed)
    {
        if (panel == null || panel.Image == null) return;
        if (sampleStart != 0)
        {
            if (changed) updates++;
            var elapsed = now - sampleStart;
            if (elapsed < 1000) return;
            // 共享区每次提交递增两次。最小化和休眠产生的长间隔不计入统计。
            var frames = unchecked(panel.Sequence - startSequence) / 2;
            Rate.Text = elapsed > 2500 ? "" : $"模拟器 {frames * 1000d / elapsed:F0}   ·   界面 {updates * 1000d / elapsed:F0}";
        }
        updates = 0;
        startSequence = panel.Sequence;
        sampleStart = now;
    }

    async Task PanelReady(string id, string name)
    {
        try { await host.Call<bool>("panel", id, name); }
        catch (Exception ex) { if (name == panelName) Message.Text = ex.Message; }
    }

    void SetRotation(int degrees)
    {
        angle = degrees;
        Chassis.LayoutTransform = new RotateTransform(angle);
        Standby.LayoutTransform = new RotateTransform(-angle);
    }

    void RotateScreen(object sender, RoutedEventArgs e)
    {
        if (Device is not { } d) return;
        ReleaseFinger();
        angles[d.Id] = (angle + 270) % 360;
        SetRotation(angles[d.Id]);
        ResizePanel();
        Viewport.ScrollToHorizontalOffset(0);
        Viewport.ScrollToVerticalOffset(0);
    }

    void ResizePanel()
    {
        if (Device is not { } d || Viewport.ActualWidth <= 0 || Viewport.ActualHeight <= 0) return;
        int w = panel?.Image?.PixelWidth ?? Math.Max(1, d.Width);
        int h = panel?.Image?.PixelHeight ?? Math.Max(1, d.Height);
        var (viewWidth, viewHeight) = angle % 180 == 0 ? (w, h) : (h, w);
        if (autoFit)
        {
            double fit = Math.Min((Viewport.ActualWidth - 48) / viewWidth,
                (Viewport.ActualHeight - 48) / viewHeight);
            scale = Math.Clamp(fit, 0.25, 2.5);
        }
        double radius = (d.Circle ? Math.Min(w, h) / 2.0 : d.Radius) * scale;
        PanelArea.Width = w * scale;
        PanelArea.Height = h * scale;
        PanelArea.Clip = new RectangleGeometry(new Rect(0, 0, w * scale, h * scale), radius, radius);
        Chassis.CornerRadius = new CornerRadius(radius + 8);
        ScaleText.Text = $"{scale:P0}";
        Resolution.Text = $"{viewWidth} × {viewHeight}";
    }

    void StageSizeChanged(object sender, SizeChangedEventArgs e) { if (autoFit) ResizePanel(); }
    void Zoom(double value) { autoFit = false; scale = Math.Clamp(value, 0.25, 4); ResizePanel(); }
    void ZoomIn(object sender, RoutedEventArgs e) => Zoom(scale + 0.25);
    void ZoomOut(object sender, RoutedEventArgs e) => Zoom(scale - 0.25);
    void Fit(object sender, RoutedEventArgs e) { autoFit = true; ResizePanel(); }
    void ActualSize(object sender, RoutedEventArgs e) => Zoom(1 / VisualTreeHelper.GetDpi(PanelArea).DpiScaleX);

    void FingerDown(object sender, MouseButtonEventArgs e)
    {
        if (Current?.StateName != "Booted" || Screen.Source == null || !PanelArea.CaptureMouse()) return;
        pressed = true;
        lastX = lastY = -1;
        PointAt(e);
        e.Handled = true;
    }

    void PointAt(MouseEventArgs e)
    {
        if (panel?.Image is not { } frame || Device == null || !pressed) return;
        // WPF 已将鼠标位置逆变换到旋转前的设备坐标系。
        var p = e.GetPosition(PanelArea);
        int x = Math.Clamp((int)(p.X * frame.PixelWidth / PanelArea.ActualWidth), 0, frame.PixelWidth - 1);
        int y = Math.Clamp((int)(p.Y * frame.PixelHeight / PanelArea.ActualHeight), 0, frame.PixelHeight - 1);
        if (x == lastX && y == lastY) return;
        host.Touch(Device.Id, lastX = x, lastY = y, true);
    }

    void ReleaseFinger()
    {
        if (!pressed) return;
        pressed = false;
        if (Device != null && lastX >= 0) host.Touch(Device.Id, lastX, lastY, false);
        PanelArea.ReleaseMouseCapture();
    }

    void FingerMove(object sender, MouseEventArgs e) => PointAt(e);
    void FingerUp(object sender, MouseButtonEventArgs e) { PointAt(e); ReleaseFinger(); }
    void CaptureLost(object sender, MouseEventArgs e) => ReleaseFinger();

    async void Screenshot(object sender, RoutedEventArgs e)
    {
        if (panel?.Image == null) return;
        var save = new SaveFileDialog { FileName = $"Mirage-{DateTime.Now:yyyyMMdd-HHmmss}.png", Filter = "PNG 图片|*.png" };
        if (save.ShowDialog(this) != true || panel?.Image is not { } image) return;
        var copy = image.Clone();
        copy.Freeze();
        int orientation = angle;
        try
        {
            await Task.Run(() =>
            {
                using var file = File.Create(save.FileName);
                var encoder = new PngBitmapEncoder();
                BitmapSource frame = orientation == 0 ? copy : new TransformedBitmap(copy, new RotateTransform(orientation));
                encoder.Frames.Add(BitmapFrame.Create(frame));
                encoder.Save(file);
            });
            Message.Text = "已保存截图  ·  " + save.FileName;
        }
        catch (Exception ex) { ShowError(ex.Message); }
    }
}
