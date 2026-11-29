using System.ComponentModel;

namespace Lumisense;

// Общий вид всех ToggleSwitch (AppSettings.ToggleStyle): шаблон подписан на IsMiuix, поэтому смена видна сразу во всех окнах.
public sealed class ToggleAppearance : INotifyPropertyChanged
{
    public static ToggleAppearance Instance { get; } = new();

    private bool _isMiuix;

    private ToggleAppearance()
    {
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public bool IsMiuix
    {
        get => _isMiuix;
        private set
        {
            if (_isMiuix == value) return;
            _isMiuix = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsMiuix)));
        }
    }

    // "Miuix" включает скруглённый вид, любое другое значение — обычный.
    public void Apply(string? style) => IsMiuix = style == "Miuix";
}
