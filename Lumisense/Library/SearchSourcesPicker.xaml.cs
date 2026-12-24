using System.Windows;
using System.Windows.Controls;
using static Lumisense.AutoMetadataService;

namespace Lumisense;

// Выбор источников тегов, общий для окна одного трека и окна папки; запоминается в настройках.
public partial class SearchSourcesPicker : System.Windows.Controls.UserControl
{
    private const SearchSources Known = SearchSources.All | SearchSources.Yandex | SearchSources.YouTubeMusic | SearchSources.NetEase;

    private AppSettings? _settings;
    private bool _loading;

    public SearchSourcesPicker() => InitializeComponent();

    public SearchSources Selected
    {
        get
        {
            var sources = SearchSources.None;
            foreach (var (box, source) in Boxes)
                if (box.IsChecked == true) sources |= source;
            return sources;
        }
    }

    private (System.Windows.Controls.CheckBox Box, SearchSources Source)[] Boxes =>
    [
        (MusicBrainzCheck, SearchSources.MusicBrainz), (ItunesCheck, SearchSources.Itunes), (DeezerCheck, SearchSources.Deezer),
        (YandexCheck, SearchSources.Yandex), (YouTubeMusicCheck, SearchSources.YouTubeMusic), (NetEaseCheck, SearchSources.NetEase)
    ];

    public void Load(AppSettings? settings)
    {
        _settings = settings;
        var saved = (SearchSources)(settings?.AutoMetadataSourceFlags ?? (int)SearchSources.All) & Known;
        if (saved == SearchSources.None) saved = SearchSources.All;

        _loading = true;
        foreach (var (box, source) in Boxes) box.IsChecked = saved.HasFlag(source);
        _loading = false;
    }

    private void Source_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading) return;

        // Хотя бы один источник должен остаться, иначе искать негде.
        if (Selected == SearchSources.None && sender is System.Windows.Controls.CheckBox box)
        {
            box.IsChecked = true;
            return;
        }

        if (_settings is not null) _settings.AutoMetadataSourceFlags = (int)Selected;
    }
}
