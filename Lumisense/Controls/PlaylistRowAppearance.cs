using System.ComponentModel;

namespace Lumisense;

// Общий признак «плоских» строк плейлиста (виды «Чистый», «Карточка», «Обложка») для шаблона строки и стиля контейнера.
public sealed class PlaylistRowAppearance : INotifyPropertyChanged
{
    public static PlaylistRowAppearance Instance { get; } = new();

    private bool _isFlat;
    private bool _animatePlayback;

    public bool AnimatePlayback
    {
        get => _animatePlayback;
        private set
        {
            if (_animatePlayback == value) return;
            _animatePlayback = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(AnimatePlayback)));
        }
    }

    internal void UpdatePlayback(bool playing, bool reduceMotion) => AnimatePlayback = playing && !reduceMotion;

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
