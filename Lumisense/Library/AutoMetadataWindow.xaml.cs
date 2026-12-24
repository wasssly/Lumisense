using System.Net.Http;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using static Lumisense.AutoMetadataService;

namespace Lumisense;

// Экспериментальное окно подбора тегов и обложки: показывает варианты, сравнение «было → станет» и отдаёт выбранные поля
// в TrackTagsWindow. Сам в файл ничего не пишет.
public partial class AutoMetadataWindow : Wpf.Ui.Controls.FluentWindow
{
    private sealed record Row(Candidate Candidate)
    {
        public string Headline => string.IsNullOrWhiteSpace(Candidate.Artist) ? Candidate.Title : $"{Candidate.Artist} — {Candidate.Title}";
        public string Details => string.Join(" · ", new[] { Candidate.Album, Candidate.Year > 0 ? Candidate.Year.ToString() : "", Candidate.Source }
            .Where(x => !string.IsNullOrWhiteSpace(x)));
        public string ScoreText => Candidate.Score > 0 ? $"{Candidate.Score}%" : string.Empty;
    }

    private readonly string _filePath;
    private readonly AppSettings? _settings;
    private readonly (string Title, string Artist, string Album, string Year, string Track) _current;
    private readonly Dictionary<string, (CheckBox Check, string Value)> _fieldChecks = new();
    private CancellationTokenSource? _cts;
    private byte[]? _foundCover;

    // Выбранное пользователем: null — поле не трогать.
    public string? NewTitle { get; private set; }
    public string? NewArtist { get; private set; }
    public string? NewAlbum { get; private set; }
    public string? NewYear { get; private set; }
    public string? NewTrackNumber { get; private set; }
    public byte[]? NewCoverBytes { get; private set; }

    public AutoMetadataWindow(string filePath, string title, string artist, string album, string year, string track,
        byte[]? currentCover, AppSettings? settings, Window? owner)
    {
        InitializeComponent();
        WindowSizing.FitToWorkArea(this);
        _filePath = filePath;
        _settings = settings;
        _current = (title, artist, album, year, track);
        FileNameHeader.Text = Path.GetFileName(filePath);
        if (owner is not null) Owner = owner;

        SourcesPicker.Load(settings);
        if (currentCover is not null) CurrentCoverImage.Source = Decode(currentCover);
        CurrentCoverSize.Text = currentCover is null ? string.Empty : SizeText(currentCover);
        FingerprintButton.Visibility = settings is { AutoMetadataFingerprint: true } ? Visibility.Visible : Visibility.Collapsed;

        Loaded += async (_, _) => await SearchByTagsAsync();
        Closed += (_, _) => { _cts?.Cancel(); _cts?.Dispose(); };
    }

    private static BitmapImage? Decode(byte[] bytes)
    {
        try
        {
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.DecodePixelWidth = 256;
            image.StreamSource = new MemoryStream(bytes);
            image.EndInit();
            image.Freeze();
            return image;
        }
        catch
        {
            return null;
        }
    }

    private static string SizeText(byte[] bytes)
    {
        var (width, height) = ImageDimensions(bytes);
        return width > 0 ? $"{width}×{height}" : string.Empty;
    }

    private CancellationToken BeginOperation(string status)
    {
        _cts?.Cancel();
        _cts = new CancellationTokenSource();
        StatusText.Text = LocalizationService.Translate(status);
        StatusText.Foreground = (Brush)FindResource("TextFillColorPrimaryBrush");
        LoadingIndicator.Visibility = Visibility.Visible;
        FingerprintButton.IsEnabled = SearchAgainButton.IsEnabled = false;
        CandidatesList.ItemsSource = null;
        CandidatesList.Visibility = CandidatesLabel.Visibility = DiffSection.Visibility = Visibility.Collapsed;
        ApplyButton.IsEnabled = false;
        return _cts.Token;
    }

    private void EndOperation(string? message, bool error = false)
    {
        LoadingIndicator.Visibility = Visibility.Collapsed;
        FingerprintButton.IsEnabled = SearchAgainButton.IsEnabled = true;
        StatusText.Text = message is null ? string.Empty : LocalizationService.Translate(message);
        StatusText.Foreground = (Brush)FindResource(error ? "SystemFillColorCriticalBrush" : "TextFillColorSecondaryBrush");
    }

    private async Task SearchByTagsAsync()
    {
        var token = BeginOperation("Ищу в выбранных источниках…");
        try
        {
            var (guessArtist, guessTitle) = GuessFromFileName(_filePath);
            string title = _current.Title.Trim().Length > 0 ? _current.Title : guessTitle;
            string artist = _current.Artist.Trim().Length > 0 ? _current.Artist : guessArtist;

            // Трек один, поэтому спрашиваются все отмеченные источники. Альбом не передаётся: опечатка в нём сузила бы поиск до нуля.
            var outcome = await AutoMetadataService.SearchAsync(artist, title, string.Empty, token, SourcesPicker.Selected, queryAll: true);
            var list = outcome.Candidates;
            string failed = string.Join(", ", outcome.FailedSources);
            if (list.Count == 0 && failed.Length > 0)
            {
                EndOperation(string.Format(LocalizationService.Translate("Ничего не нашлось. Не ответили: {0}."), failed), error: true);
                return;
            }

            ShowCandidates(list, "Ничего не нашлось. Проверьте название и исполнителя в окне тегов или попробуйте определить по звуку.");
            if (failed.Length > 0 && list.Count > 0)
                StatusText.Text += " " + string.Format(LocalizationService.Translate("Не ответили: {0}."), failed);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (CoverArtProviders.MusicBrainzBusyException)
        {
            EndOperation("MusicBrainz сейчас ограничивает число запросов, а другие источники ничего не нашли. Подождите минуту и попробуйте ещё раз.", error: true);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            EndOperation("Нет связи с источниками тегов. Проверьте интернет и попробуйте ещё раз.", error: true);
        }
        catch (Exception ex)
        {
            Logger.Warn($"Автоопределение тегов: {ex.Message}");
            EndOperation("Не получилось выполнить поиск. Попробуйте позже.", error: true);
        }
    }

    private async void SearchAgainButton_Click(object sender, RoutedEventArgs e) => await SearchByTagsAsync();

    private async void FingerprintButton_Click(object sender, RoutedEventArgs e)
    {
        string key = _settings?.AcoustIdApiKey?.Trim() ?? string.Empty;
        if (key.Length == 0)
        {
            EndOperation("Укажите ключ AcoustID в настройках: «Библиотека и файлы» → «Экспериментальные функции».", error: true);
            return;
        }
        if (AutoMetadataService.FindFpcalc() is null)
        {
            EndOperation("Не найден fpcalc (Chromaprint). Положите fpcalc.exe рядом с программой или добавьте его в PATH.", error: true);
            return;
        }

        var token = BeginOperation("Слушаю трек и ищу по звуку…");
        try
        {
            var list = await SearchByFingerprintAsync(_filePath, key, token);
            ShowCandidates(list, "По звуку трек не определился. Такое бывает с редкими записями и ремиксами.");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (HttpRequestException)
        {
            EndOperation("Нет связи с AcoustID. Проверьте интернет и ключ.", error: true);
        }
        catch (Exception ex)
        {
            Logger.Warn($"Отпечаток трека: {ex.Message}");
            EndOperation("Не получилось определить трек по звуку.", error: true);
        }
    }

    private void ShowCandidates(List<Candidate> list, string emptyMessage)
    {
        if (list.Count == 0)
        {
            EndOperation(emptyMessage);
            return;
        }

        EndOperation(list.Count == 1 ? "Найден 1 вариант." : $"Найдено вариантов: {list.Count}.");
        CandidatesList.ItemsSource = list.Select(c => new Row(c)).ToList();
        CandidatesList.Visibility = CandidatesLabel.Visibility = Visibility.Visible;
        CandidatesList.SelectedIndex = 0;
    }

    private async void CandidatesList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (CandidatesList.SelectedItem is not Row row) return;
        BuildDiff(row.Candidate);
        ApplyButton.IsEnabled = true;

        // Обложка подгружается отдельно, чтобы выбор варианта не ждал сеть.
        _foundCover = null;
        FoundCoverImage.Source = null;
        FoundCoverSize.Text = string.Empty;
        FoundCoverHint.Text = LocalizationService.Translate("ищу…");
        FoundCoverHint.Visibility = Visibility.Visible;
        ApplyCoverCheck.IsEnabled = false;
        ApplyCoverCheck.IsChecked = false;

        var selected = row.Candidate;
        try
        {
            byte[]? cover = await FindCoverAsync(selected, _cts?.Token ?? CancellationToken.None, SourcesPicker.Selected);
            if (CandidatesList.SelectedItem is not Row now || now.Candidate != selected) return;
            if (cover is not null && Decode(cover) is { } image)
            {
                _foundCover = cover;
                FoundCoverImage.Source = image;
                FoundCoverSize.Text = SizeText(cover);
                FoundCoverHint.Visibility = Visibility.Collapsed;
                ApplyCoverCheck.IsEnabled = true;
                // Заменяем по умолчанию только пустую обложку: чужую хорошую картинку молча не трогаем.
                ApplyCoverCheck.IsChecked = CurrentCoverImage.Source is null;
            }
            else
            {
                FoundCoverHint.Text = LocalizationService.Translate("нет");
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private void BuildDiff(Candidate c)
    {
        DiffPanel.Children.Clear();
        _fieldChecks.Clear();
        AddRow("Название", _current.Title, c.Title, "title");
        AddRow("Исполнитель", _current.Artist, c.Artist, "artist");
        AddRow("Альбом", _current.Album, c.Album, "album");
        AddRow("Год", _current.Year, c.Year > 0 ? c.Year.ToString() : "", "year");
        AddRow("Трек №", _current.Track, c.TrackNumber > 0 ? c.TrackNumber.ToString() : "", "track");
        DiffSection.Visibility = Visibility.Visible;
    }

    private void AddRow(string label, string before, string after, string key)
    {
        after = after.Trim();
        if (after.Length == 0) return;

        bool same = string.Equals(before.Trim(), after, StringComparison.Ordinal);
        var check = new CheckBox { IsEnabled = !same, Margin = new Thickness(0, 0, 10, 0), VerticalAlignment = VerticalAlignment.Center };
        // По умолчанию отмечено всё, что отличается; совпадающее не отмечается и не меняется.
        check.IsChecked = !same;

        var text = new StackPanel();
        text.Children.Add(new TextBlock { Text = LocalizationService.Translate(label), FontSize = 11, Opacity = 0.6 });
        if (same)
        {
            text.Children.Add(new TextBlock { Text = after, TextTrimming = TextTrimming.CharacterEllipsis, Opacity = 0.6 });
        }
        else
        {
            if (before.Trim().Length > 0)
                text.Children.Add(new TextBlock { Text = before, TextTrimming = TextTrimming.CharacterEllipsis, Opacity = 0.5, TextDecorations = TextDecorations.Strikethrough });
            text.Children.Add(new TextBlock { Text = after, TextTrimming = TextTrimming.CharacterEllipsis, FontWeight = FontWeights.SemiBold });
        }

        var row = new Grid { Margin = new Thickness(0, 0, 0, 8) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Grid.SetColumn(text, 1);
        row.Children.Add(check);
        row.Children.Add(text);
        DiffPanel.Children.Add(row);
        _fieldChecks[key] = (check, after);
    }

    private string? Picked(string key) => _fieldChecks.TryGetValue(key, out var f) && f.Check.IsChecked == true ? f.Value : null;

    private void ApplyButton_Click(object sender, RoutedEventArgs e)
    {
        NewTitle = Picked("title");
        NewArtist = Picked("artist");
        NewAlbum = Picked("album");
        NewYear = Picked("year");
        NewTrackNumber = Picked("track");
        NewCoverBytes = ApplyCoverCheck.IsChecked == true ? _foundCover : null;
        DialogResult = true;
    }

    private void CancelButton_Click(object sender, RoutedEventArgs e) => DialogResult = false;
}
