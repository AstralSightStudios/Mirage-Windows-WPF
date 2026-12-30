using System.IO;
using System.Windows;
using System.Windows.Media;

namespace Mirage.Desktop;

public partial class App : Application
{
    static readonly string path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Mirage", "WPF", "theme.txt");
    public bool Dark { get; private set; } = true;

    protected override void OnStartup(StartupEventArgs e)
    {
        bool dark = true;
        try { dark = !File.Exists(path) || File.ReadAllText(path).Trim() != "light"; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        ApplyTheme(dark);
        base.OnStartup(e);
    }

    public bool SwitchTheme()
    {
        ApplyTheme(!Dark);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, Dark ? "dark" : "light");
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    void ApplyTheme(bool dark)
    {
        Dark = dark;
#pragma warning disable WPF0001
        ThemeMode = dark ? ThemeMode.Dark : ThemeMode.Light;
#pragma warning restore WPF0001
        void Set(string key, string night, string day)
        {
            var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(dark ? night : day));
            brush.Freeze();
            Resources[key] = brush;
        }
        Set("Ink", "#F0F1F3", "#191C20");
        Set("Muted", "#AEB5BE", "#58616A");
        Set("CanvasBrush", "#15171A", "#ECEEEF");
        Set("SurfaceBrush", "#1C1F23", "#FFFFFF");
        Set("ControlBrush", "#26292E", "#FFFFFF");
        Set("Line", "#42464D", "#BEC3C7");
        Set("GroupBrush", "#2B2F34", "#E7E9EB");
        Set("SelectedBrush", "#383C42", "#191C20");
        Set("HoverBrush", "#32363C", "#FFF4C2");
        Set("Danger", "#FF8884", "#AF2836");
        Set("Stage", "#202327", "#373C41");
        Set("RailButton", "#34383D", "#191C20");
    }
}
