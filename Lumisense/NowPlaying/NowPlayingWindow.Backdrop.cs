using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Lumisense;

// Выбор фона Now Playing (AppSettings.NowPlayingBackground): "Clouds" (по умолчанию) и "Mesh" — движущиеся фоны;
// "Cover" — размытая обложка, "Solid" — цвет NowPlayingBackgroundColor, "None" — простой тёмный фон.
public partial class NowPlayingWindow
{
    private const string MeshBackgroundMode = "Mesh";
    private const string CoverBackgroundMode = "Cover";
    private const string SolidBackgroundMode = "Solid";
    private const string NoneBackgroundMode = "None";
    private const string PlainBackdropColor = "#0F1115";

    // Любое неизвестное значение трактуется как «Облака».
    private string BackgroundMode => _owner.Settings.NowPlayingBackground is MeshBackgroundMode
        or CoverBackgroundMode or SolidBackgroundMode or NoneBackgroundMode
        ? _owner.Settings.NowPlayingBackground : "Clouds";

    private bool IsMeshBackground => BackgroundMode == MeshBackgroundMode;

    // Текущая обложка для фона «Размытая обложка»; хранится, чтобы фон можно было перестроить при смене режима.
    private BitmapSource? _backdropArtwork;

    // Применяет выбранный режим фона. Вызывается при создании окна и из MainWindow при смене настройки.
    internal void ApplyBackgroundMode()
    {
        string mode = BackgroundMode;
        CloudsBackdrop.Visibility = mode == "Clouds" ? Visibility.Visible : Visibility.Collapsed;
        MeshBackdrop.Visibility = mode == MeshBackgroundMode ? Visibility.Visible : Visibility.Collapsed;
        UpdateStaticBackdrops();

        UpdateBackdropGeometry();
        UpdateAmbientAnimation(_owner.IsPlayingNow);
    }

    // Битмапы фонов подгоняются под окно; вызывается при создании окна и при смене размера.
    private void UpdateBackdropGeometry()
    {
        if (ActualWidth <= 0 || ActualHeight <= 0) return;

        UpdateCloudBitmap();
        UpdateMeshBitmap();
    }

    // Обложка сменилась: фон «Размытая обложка» перестраивается.
    private void SetBackdropArtwork(BitmapSource? artwork)
    {
        _backdropArtwork = artwork;
        if (BackgroundMode == CoverBackgroundMode) UpdateStaticBackdrops();
    }

    private void UpdateStaticBackdrops()
    {
        string mode = BackgroundMode;
        BitmapSource? blurred = mode == CoverBackgroundMode ? CreateBlurredBackdrop(_backdropArtwork) : null;
        CoverBackdrop.Source = blurred;
        CoverBackdrop.Visibility = blurred is null ? Visibility.Collapsed : Visibility.Visible;

        // Без обложки фон «Размытая обложка» показывает простой тёмный фон, а не пустое место.
        bool solid = mode is SolidBackgroundMode or NoneBackgroundMode || (mode == CoverBackgroundMode && blurred is null);
        SolidBackdrop.Visibility = solid ? Visibility.Visible : Visibility.Collapsed;
        if (solid)
        {
            string hex = mode == SolidBackgroundMode ? _owner.Settings.NowPlayingBackgroundColor : PlainBackdropColor;
            SolidBackdrop.Background = new SolidColorBrush(ParseBackdropColor(hex));
        }
    }

    private static Color ParseBackdropColor(string? hex)
    {
        try
        {
            if (ColorConverter.ConvertFromString(hex ?? PlainBackdropColor) is Color color) return color;
        }
        catch (FormatException)
        {
            // Повреждённое значение в настройках: ниже берётся тёмный фон по умолчанию.
        }

        return (Color)ColorConverter.ConvertFromString(PlainBackdropColor)!;
    }

    private static BitmapSource? CreateBlurredBackdrop(BitmapSource? artwork) => BackdropBlur.Create(artwork);
}
