using System.Windows;

namespace Lumisense;

// Вид главного окна (AppSettings.MainWindowLayout): Classic, Glass, Vinyl, Compact, Poster, Center.
// Это один набор элементов с разными размерами и расстановкой (последние три вида — в MainWindow.Designs.cs).
public partial class MainWindow
{
    // Новые виды (все, кроме классического): размеры, ряд кнопок и высота окна общие, отличия — в MainWindow.Layouts.cs.
    private bool IsClassicLayout => _settings.MainWindowLayout is "Classic" or "Glass" or "Vinyl" or "Compact" or "Poster" or "Center";

    private string LayoutName => _settings.MainWindowLayout;

    // Кнопки, которые можно ставить по бокам от «Назад / Пуск / Вперёд». Первые четыре живут в этом ряду всегда, остальные
    // переезжают из своих мест (шапка плейлиста, строка громкости, заголовок трека) и возвращаются, когда их убирают из слотов.
    internal static readonly IReadOnlyList<string> ClassicSlotActions =
        ["Shuffle", "Repeat", "Stop", "Mini", "Favorite", "Mute", "Speed", "Settings", "More", "Statistics", "Playlist", "Queue", "Lyrics"];

    private static readonly string[] TransportSlotActions = ["Shuffle", "Repeat", "Stop", "Mini"];

    internal const int ClassicSlotCount = 4;

    // Приводит список слотов к четырём допустимым значениям без повторов: повторная кнопка не может стоять в двух местах.
    internal static List<string> NormalizeClassicSlots(IEnumerable<string>? slots)
    {
        var result = new List<string>(ClassicSlotCount);
        var used = new HashSet<string>(StringComparer.Ordinal);
        foreach (string? slot in (slots ?? []).Take(ClassicSlotCount))
        {
            string value = slot is not null && ClassicSlotActions.Contains(slot) && used.Add(slot) ? slot : string.Empty;
            result.Add(value);
        }

        while (result.Count < ClassicSlotCount) result.Add(string.Empty);
        return result;
    }

    private Wpf.Ui.Controls.Button? ClassicSlotButton(string action) => action switch
    {
        "Shuffle" => ShuffleButton,
        "Repeat" => RepeatButton,
        "Stop" => StopButton,
        "Mini" => MiniModeButton,
        "Favorite" => FavoritesButton,
        "Mute" => MuteButton,
        "Speed" => PlaybackControlButton,
        "Settings" => SettingsButton,
        "More" => MoreActionsButton,
        "Statistics" => StatisticsButton,
        "Playlist" => TogglePlaylistButton,
        "Queue" => QueueButton,
        "Lyrics" => LyricsPanelButton,
        _ => null,
    };

    // Где кнопка жила в разметке и как была оформлена: нужно, чтобы вернуть её на место, когда её убирают из слотов.
    private sealed record SlotButtonHome(
        System.Windows.Controls.Panel Parent, int Index, double Width, double Height,
        Thickness Margin, Thickness Padding, Wpf.Ui.Controls.ControlAppearance Appearance, object? Content);

    private readonly Dictionary<string, SlotButtonHome> _slotButtonHomes = new();

    private void CaptureSlotButtonHomes()
    {
        if (_slotButtonHomes.Count > 0) return;

        foreach (string action in ClassicSlotActions)
        {
            if (TransportSlotActions.Contains(action) || ClassicSlotButton(action) is not { } button) continue;
            if (button.Parent is not System.Windows.Controls.Panel parent) continue;

            _slotButtonHomes[action] = new SlotButtonHome(
                parent, parent.Children.IndexOf(button), button.Width, button.Height, button.Margin, button.Padding, button.Appearance, button.Content);
        }
    }


    // Вызывается из окна настроек при смене вида: пересчитывает размеры и подгоняет высоту окна под новую обложку.
    public void ApplyMainWindowLayoutLive()
    {
        string? previous = _appliedLayout;
        ApplyControlButtonsStyle();
        ApplyContentScale(_isFullscreenLayout || _viewMode == PlayerViewMode.Square);
        UpdateContentMaxWidth();
        if (_isMiniMode) return;

        // При входе в «Обложку» показываем крупную обложку, при выходе из неё возвращаем открытый плейлист.
        if (previous != LayoutName && (previous == "Center" || IsStudioDesign))
            SetPlaylistVisibility(!IsStudioDesign);

        if (_isPlaylistVisible || IsStudioDesign)
        {
            // Окну нужен запас под обложку нового размера; прежнюю (возможно, большую) высоту не уменьшаем.
            double minHeight = MinHeightWithPlaylist;
            if (_viewMode == PlayerViewMode.Square)
                minHeight = Math.Max(minHeight, Math.Min(SquareMinHeightWithPlaylist, SystemParameters.WorkArea.Height - 40));

            MinHeight = minHeight;
            if (Height < minHeight) Height = minHeight;
        }
        else
        {
            // Плейлист свёрнут: высоту окна задаёт только содержимое, поэтому замеряем её заново.
            FitWindowToCollapsedPlaylist();
        }

        ClampWindowToWorkArea();
    }
}
