using System.ComponentModel;

namespace Lumisense;

// Общий вид карточек и строк настроек (AppSettings.CardStyle): стили в SettingsWindow подписаны на Kind, смена видна сразу.
public sealed class CardAppearance : INotifyPropertyChanged
{
    public static CardAppearance Instance { get; } = new();

    private static readonly string[] Known = ["Glass", "Depth"];

    private string _kind = "Default";

    private CardAppearance()
    {
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    // "Default" или одно из значений Known; неизвестное значение даёт обычный вид.
    public string Kind
    {
        get => _kind;
        private set
        {
            if (_kind == value) return;
            _kind = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Kind)));
        }
    }

    public void Apply(string? style) => Kind = Array.IndexOf(Known, style) >= 0 ? style! : "Default";
}
