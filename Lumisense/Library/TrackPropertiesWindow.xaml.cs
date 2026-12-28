using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Wpf.Ui.Controls;

namespace Lumisense;

// Своё окно "Свойства" для трека вместо системного shell-диалога — те же данные
// (имя, папка, размер, даты) плюс аудио-параметры и обложка, в стиле остальных окон плеера
public partial class TrackPropertiesWindow : FluentWindow
{
    public TrackPropertiesWindow(string filePath, AppSettings settings)
    {
        InitializeComponent();
        WindowSizing.FitToWorkArea(this);
        AccessibilityPreferences.ApplyToWindow(this, settings);
        Load(filePath);
    }

    private void Load(string filePath)
    {
        var fileInfo = new FileInfo(filePath);

        string title = fileInfo.Name;
        string artist = "";
        string durationText = "—";
        string bitrateText = "—";
        string sampleRateText = "—";
        string channelsText = "—";
        string formatText = fileInfo.Extension.TrimStart('.').ToUpperInvariant();
        var tagRows = new List<(string Label, string Value)>();
        var extraAudioRows = new List<(string Label, string Value)>();

        try
        {
            var tagFile = AtlTrackAccess.Open(filePath, readPictures: true);

            if (!string.IsNullOrWhiteSpace(tagFile.Title)) title = tagFile.Title;
            artist = tagFile.Artist ?? "";

            var duration = TimeSpan.FromSeconds(tagFile.Duration);
            durationText = duration.TotalHours >= 1
                ? duration.ToString(@"h\:mm\:ss")
                : duration.ToString(@"m\:ss");

            if (tagFile.Bitrate > 0)
                bitrateText = $"{tagFile.Bitrate} кбит/с";

            if (tagFile.SampleRate > 0)
                sampleRateText = $"{tagFile.SampleRate} Гц";

            if (tagFile.ChannelsArrangement?.NbChannels > 0)
                channelsText = tagFile.ChannelsArrangement.NbChannels switch
                {
                    1 => "Моно",
                    2 => "Стерео",
                    var n => $"{n}"
                };

            AddRow(tagRows, "Название", tagFile.Title);
            AddRow(tagRows, "Исполнитель", tagFile.Artist);
            AddRow(tagRows, "Альбом", tagFile.Album);
            AddRow(tagRows, "Исполнитель альбома", tagFile.AlbumArtist);
            AddRow(tagRows, "Жанр", tagFile.Genre);
            AddRow(tagRows, "Год", tagFile.Year is > 0 ? tagFile.Year.ToString() : null);
            AddRow(tagRows, "Номер трека", FormatPosition(tagFile.TrackNumber, tagFile.TrackTotal));
            AddRow(tagRows, "Номер диска", FormatPosition(tagFile.DiscNumber, tagFile.DiscTotal));
            AddRow(tagRows, "Композитор", tagFile.Composer);
            AddRow(tagRows, "Издатель", tagFile.Publisher);
            AddRow(tagRows, "Авторские права", tagFile.Copyright);
            AddRow(tagRows, "Комментарий", tagFile.Comment);

            if (!string.IsNullOrWhiteSpace(tagFile.AudioFormat?.Name))
                AddRow(extraAudioRows, "Кодек", tagFile.AudioFormat.Name);
            if (tagFile.BitDepth > 0)
                AddRow(extraAudioRows, "Разрядность", $"{tagFile.BitDepth} {LocalizationService.Translate("бит")}");
            if (tagFile.Bitrate > 0)
                AddRow(extraAudioRows, "Тип битрейта", LocalizationService.Translate(tagFile.IsVBR ? "Переменный (VBR)" : "Постоянный"));

            var pictures = tagFile.EmbeddedPictures;
            if (pictures.Count > 0)
            {
                using var ms = new MemoryStream(pictures[0].PictureData);
                var bitmap = new BitmapImage();
                bitmap.BeginInit();
                bitmap.CacheOption = BitmapCacheOption.OnLoad;
                bitmap.StreamSource = ms;
                bitmap.EndInit();
                bitmap.Freeze();

                ArtBorder.Background = new ImageBrush(bitmap) { Stretch = Stretch.UniformToFill };
                ArtPlaceholder.Visibility = Visibility.Collapsed;
            }
        }
        catch
        {
            // Файл повреждён, формат не распознан библиотекой и т.п. — просто показываем
            // то немногое, что уже знаем из System.IO, без падения всего окна
        }

        FillRows(TagsPanel, tagRows);
        TagsHeader.Visibility = TagsCard.Visibility = tagRows.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        FillRows(ExtraAudioPanel, extraAudioRows);

        TitleText.Text = title;
        ArtistText.Text = artist;
        ArtistText.Visibility = string.IsNullOrWhiteSpace(artist) ? Visibility.Collapsed : Visibility.Visible;

        FileNameValue.Text = fileInfo.Name;
        FolderValue.Text = fileInfo.DirectoryName ?? "";
        SizeValue.Text = FormatFileSize(fileInfo.Length);
        FormatValue.Text = formatText;

        int playCount = PlayCountManager.GetCount(filePath);
        PlayCountValue.Text = playCount == 0 ? "ещё не проигрывался" : playCount.ToString();

        DurationValue.Text = durationText;
        BitrateValue.Text = bitrateText;
        SampleRateValue.Text = sampleRateText;
        ChannelsValue.Text = channelsText;

        CreatedValue.Text = fileInfo.CreationTime.ToString("d MMMM yyyy, HH:mm");
        ModifiedValue.Text = fileInfo.LastWriteTime.ToString("d MMMM yyyy, HH:mm");
    }

    private static void AddRow(List<(string Label, string Value)> rows, string label, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value)) rows.Add((label, value.Trim()));
    }

    private static string? FormatPosition(int? number, int? total)
    {
        if (number is not > 0) return null;
        return total is > 0 ? $"{number} / {total}" : number.ToString();
    }

    // Строки рисуем в коде: набор тегов у файлов разный, пустые не показываем.
    private void FillRows(System.Windows.Controls.Panel panel, List<(string Label, string Value)> rows)
    {
        panel.Children.Clear();
        bool first = panel == TagsPanel;
        foreach (var (label, value) in rows)
        {
            if (!first)
                panel.Children.Add(new System.Windows.Controls.Border { Style = (Style)FindResource("PropDividerStyle") });
            first = false;

            var grid = new System.Windows.Controls.Grid { Style = (Style)FindResource("PropRowStyle") };
            grid.ColumnDefinitions.Add(new System.Windows.Controls.ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new System.Windows.Controls.ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var labelBlock = new System.Windows.Controls.TextBlock
            {
                Text = LocalizationService.Translate(label),
                Style = (Style)FindResource("PropLabelStyle")
            };
            var valueBlock = new System.Windows.Controls.TextBlock
            {
                Text = value,
                Style = (Style)FindResource("PropValueStyle")
            };
            System.Windows.Controls.Grid.SetColumn(valueBlock, 1);
            grid.Children.Add(labelBlock);
            grid.Children.Add(valueBlock);
            panel.Children.Add(grid);
        }
    }

    private static string FormatFileSize(long bytes)
    {
        const double mb = 1024 * 1024;
        const double kb = 1024;

        if (bytes >= mb) return $"{bytes / mb:0.0} МБ";
        if (bytes >= kb) return $"{bytes / kb:0.0} КБ";
        return $"{bytes} байт";
    }
}
