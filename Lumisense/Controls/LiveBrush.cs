using System.ComponentModel;
using System.Windows.Data;
using System.Windows.Media;

namespace Lumisense;

// Кисть для ресурсов приложения, цвет которой меняется на месте: замена самой записи обходит деревья всех окон.
internal sealed class LiveBrush : INotifyPropertyChanged
{
    private Color _color;

    public LiveBrush()
    {
        // Application замораживает кисти в своих ресурсах; кисть с привязкой заморозить нельзя.
        BindingOperations.SetBinding(Brush, SolidColorBrush.ColorProperty, new Binding(nameof(Color)) { Source = this });
    }

    public SolidColorBrush Brush { get; } = new();

    public Color Color
    {
        get => _color;
        set
        {
            if (_color == value) return;
            _color = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Color)));
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
}
