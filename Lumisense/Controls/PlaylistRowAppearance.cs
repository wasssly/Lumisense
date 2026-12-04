using System.ComponentModel;

namespace Lumisense;

// Общий признак «плоских» строк плейлиста (виды «Чистый», «Карточка», «Обложка») для шаблона строки и стиля контейнера.
public sealed class PlaylistRowAppearance : INotifyPropertyChanged
{
    public static PlaylistRowAppearance Instance { get; } = new();

    private bool _isFlat;

    public bool IsFlat
    {
        get => _isFlat;
        set
        {
            if (_isFlat == value) return;
            _isFlat = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsFlat)));
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
}
