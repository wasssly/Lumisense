using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;
using Wpf.Ui.Controls;

namespace Lumisense;

// Окно редактирования тегов (ID3/Vorbis/MP4 — через ATL.NET) — название, исполнитель,
// альбом, год, номер трека, жанр, комментарий
public partial class TrackTagsWindow : FluentWindow
{
    private readonly string _filePath;
    private readonly MainWindow? _owner;
    private readonly List<Wpf.Ui.Controls.TextBox> _artistBoxes = [];
    private string _originalArtists = "";

    private string ArtistText => ArtistCredits.Join(_artistBoxes.Select(box => box.Text));

    // Новая обложка, выбранная в этом окне (в файл ещё не записана — только по "Сохранить").
    // null — обложка не менялась, если только _coverArtChanged не true — тогда null значит "удалили"
    private byte[]? _pendingCoverBytes;
    private bool _coverArtChanged;

    // true после успешного сохранения — по этому флагу MainWindow решает, обновлять ли
    // название/исполнителя в плеере, если редактировался именно текущий трек
    public bool Saved { get; private set; }

    // Путь файла после сохранения: отличается от исходного, если включено «Переименовать файл по тегам».
    public string FinalPath { get; private set; }

    public TrackTagsWindow(string filePath, MainWindow? owner = null)
    {
        InitializeComponent();
        WindowSizing.FitToWorkArea(this);
        _artistBoxes.Add(ArtistBox);

        _filePath = filePath;
        FinalPath = filePath;
        _owner = owner;
        if (_owner is null) RenameFileCheckBox.Visibility = Visibility.Collapsed;
        if (_owner != null)
            AccessibilityPreferences.ApplyToWindow(this, _owner.Settings);
        FileNameHeader.Text = Path.GetFileName(filePath);
        if (_owner?.Settings.AutoMetadataEnabled == true) AutoMetadataButton.Visibility = Visibility.Visible;

        try
        {
            var tagFile = AtlTrackAccess.Open(filePath, readPictures: true);

            TitleBox.Text = tagFile.Title ?? "";
            SetArtists(tagFile.Artist ?? "", ArtistCredits.HasLiteralCommas(tagFile));
            _originalArtists = ArtistText;
            AlbumBox.Text = tagFile.Album ?? "";
            GenreBox.Text = tagFile.Genre ?? "";
            CommentBox.Text = tagFile.Comment ?? "";
            YearBox.Text = tagFile.Year > 0 ? tagFile.Year.ToString() : "";
            TrackNumberBox.Text = tagFile.TrackNumber > 0 ? tagFile.TrackNumber.ToString() : "";

            if (tagFile.EmbeddedPictures.Count > 0)
            {
                try
                {
                    var bitmap = BitmapFromBytes(tagFile.EmbeddedPictures[0].PictureData);
                    ApplyCoverPreview(bitmap);
                }
                catch
                {
                    // Битые встроенные данные обложки — оставляем плейсхолдер, остальные
                    // теги при этом уже прочитаны и доступны для редактирования как обычно
                }
            }
        }
        catch (IOException)
        {
            // Обычно файл играет сейчас и занят другим процессом. Поля остаются пустыми, но окно не блокируем:
            // можно остановить воспроизведение и открыть заново или вписать теги руками.
            ShowError("Не удалось прочитать теги — возможно, файл сейчас воспроизводится. " +
                       "Остановите воспроизведение этого трека и откройте окно заново, чтобы увидеть текущие значения.");
        }
        catch (Exception ex)
        {
            ShowError($"Не удалось прочитать теги: {ex.Message}");
        }
    }

    // Год/номер трека — только цифры, чтобы не пришлось разбирать и отклонять произвольный
    // текст уже при сохранении
    private void NumericBox_PreviewTextInput(object sender, TextCompositionEventArgs e)
        => e.Handled = !Regex.IsMatch(e.Text, "^[0-9]+$");

    private void SetArtists(string credits, bool literalCommas)
    {
        OtherArtists.Children.Clear();
        _artistBoxes.RemoveRange(1, _artistBoxes.Count - 1);
        var names = ArtistCredits.Split(credits, literalCommas).ToArray();
        ArtistBox.Text = names[0];
        foreach (var name in names.Skip(1)) AddArtist(name);
        RenameInputs_Changed(this, new RoutedEventArgs());
    }

    private void AddArtist_Click(object sender, RoutedEventArgs e)
    {
        var box = AddArtist("");
        box.Focus();
        box.BringIntoView();
    }

    private Wpf.Ui.Controls.TextBox AddArtist(string name)
    {
        var row = new System.Windows.Controls.DockPanel { Margin = new Thickness(0, 6, 0, 0) };
        var box = new Wpf.Ui.Controls.TextBox
        {
            Text = name,
            PlaceholderText = LocalizationService.Translate("Не указано в файле")
        };
        var remove = new Wpf.Ui.Controls.Button
        {
            Width = 36, Height = 36, Padding = new Thickness(0), Margin = new Thickness(8, 0, 0, 0),
            ToolTip = LocalizationService.Translate("Убрать исполнителя"),
            Content = new SvgPathIcon { Icon = "IconDismiss", Size = 14 }
        };
        System.Windows.Controls.DockPanel.SetDock(remove, System.Windows.Controls.Dock.Right);
        row.Children.Add(remove);
        row.Children.Add(box);
        OtherArtists.Children.Add(row);
        _artistBoxes.Add(box);
        box.TextChanged += RenameInputs_Changed;
        remove.Click += (_, e) =>
        {
            _artistBoxes.Remove(box);
            OtherArtists.Children.Remove(row);
            RenameInputs_Changed(this, e);
        };
        return box;
    }

    // Показывает под галочкой, как будет называться файл после сохранения.
    private void RenameInputs_Changed(object sender, RoutedEventArgs e)
    {
        // Событие приходит и во время InitializeComponent, когда подпись ещё не создана.
        if (RenamePreviewText is null || RenameFileCheckBox is null || _owner is null) return;

        if (RenameFileCheckBox.IsChecked != true)
        {
            RenamePreviewText.Visibility = Visibility.Collapsed;
            return;
        }

        int.TryParse(TrackNumberBox.Text, out int track);
        string? name = FileNameNormalizer.TryBuildFileName(_filePath, _owner.Settings.FileNameNormalizationTemplate,
            ArtistText, TitleBox.Text, AlbumBox.Text, track);
        RenamePreviewText.Text = name is null
            ? LocalizationService.Translate("Не получится подобрать имя по шаблону из настроек.")
            : LocalizationService.Translate("Новое имя файла:") + " " + name;
        RenamePreviewText.Visibility = Visibility.Visible;
    }

    private void CoverArtBorder_MouseLeftButtonDown(object sender, MouseButtonEventArgs e) => PickNewCover();

    private void ChangeCoverButton_Click(object sender, RoutedEventArgs e) => PickNewCover();

    // Ищет обложку по текущим значениям исполнителя и названия из формы; найденная применяется как выбранная
    // с диска — запись в файл только по кнопке "Сохранить".
    private void FindCoverOnlineButton_Click(object sender, RoutedEventArgs e)
    {
        var searchWindow = new CoverArtSearchWindow(ArtistText, TitleBox.Text, _owner?.Settings) { Owner = this };
        if (searchWindow.ShowDialog() != true) return;
        if (searchWindow.SelectedImageBytes is not { } bytes) return;

        try
        {
            var bitmap = BitmapFromBytes(bytes);

            _pendingCoverBytes = bytes;
            _coverArtChanged = true;

            ApplyCoverPreview(bitmap);
        }
        catch (Exception ex)
        {
            ShowError($"Не удалось применить найденную обложку: {ex.Message}");
        }
    }

    // Экспериментально: подбор тегов и обложки. Выбранное только подставляется в поля — в файл пишет обычное «Сохранить».
    private void AutoMetadataButton_Click(object sender, RoutedEventArgs e)
    {
        byte[]? currentCover = _coverArtChanged ? _pendingCoverBytes : null;
        if (!_coverArtChanged)
        {
            try
            {
                var tagFile = AtlTrackAccess.Open(_filePath, readPictures: true);
                if (tagFile.EmbeddedPictures.Count > 0) currentCover = tagFile.EmbeddedPictures[0].PictureData;
            }
            catch
            {
                // Файл занят или тег повреждён: сравнение обложек просто покажет пустое «Сейчас».
            }
        }

        var window = new AutoMetadataWindow(_filePath, TitleBox.Text, ArtistText, AlbumBox.Text,
            YearBox.Text, TrackNumberBox.Text, currentCover, _owner?.Settings, this);
        if (window.ShowDialog() != true) return;

        if (window.NewTitle is { } title) TitleBox.Text = title;
        if (window.NewArtist is { } artist) SetArtists(artist, literalCommas: false);
        if (window.NewAlbum is { } album) AlbumBox.Text = album;
        if (window.NewYear is { } year) YearBox.Text = year;
        if (window.NewTrackNumber is { } track) TrackNumberBox.Text = track;
        if (window.NewCoverBytes is { } bytes)
        {
            try
            {
                ApplyCoverPreview(BitmapFromBytes(bytes));
                _pendingCoverBytes = bytes;
                _coverArtChanged = true;
            }
            catch (Exception ex)
            {
                ShowError($"Не удалось применить найденную обложку: {ex.Message}");
            }
        }
    }

    private void PickNewCover()
    {
        var dialog = new OpenFileDialog
        {
            Title = LocalizationService.Translate("Выберите обложку"),
            Filter = LocalizationService.Translate("Изображения (*.jpg;*.jpeg;*.png;*.bmp;*.gif)|*.jpg;*.jpeg;*.png;*.bmp;*.gif|Все файлы (*.*)|*.*")
        };

        if (dialog.ShowDialog() != true) return;

        try
        {
            var bytes = File.ReadAllBytes(dialog.FileName);
            var bitmap = BitmapFromBytes(bytes);

            _pendingCoverBytes = bytes;
            _coverArtChanged = true;

            ApplyCoverPreview(bitmap);
        }
        catch (Exception ex)
        {
            ShowError($"Не удалось загрузить изображение: {ex.Message}");
        }
    }

    private void RemoveCoverButton_Click(object sender, RoutedEventArgs e)
    {
        _pendingCoverBytes = null;
        _coverArtChanged = true;
        ResetCoverPreview();
    }

    private static BitmapImage BitmapFromBytes(byte[] bytes)
    {
        using var ms = new MemoryStream(bytes);
        var bitmap = new BitmapImage();
        bitmap.BeginInit();
        bitmap.CacheOption = BitmapCacheOption.OnLoad;
        bitmap.StreamSource = ms;
        bitmap.EndInit();
        bitmap.Freeze();
        return bitmap;
    }

    private void ApplyCoverPreview(BitmapImage bitmap)
    {
        CoverArtBorder.Background = new ImageBrush(bitmap) { Stretch = Stretch.UniformToFill };
        CoverArtPlaceholderIcon.Visibility = Visibility.Collapsed;
        RemoveCoverButton.Visibility = Visibility.Visible;
    }

    private void ResetCoverPreview()
    {
        CoverArtBorder.Background = (Brush)FindResource("ControlFillColorSecondaryBrush");
        CoverArtPlaceholderIcon.Visibility = Visibility.Visible;
        RemoveCoverButton.Visibility = Visibility.Collapsed;
    }

    private async void SaveButton_Click(object sender, RoutedEventArgs e)
    {
        ErrorText.Visibility = Visibility.Collapsed;
        SaveButton.IsEnabled = false;

        // Играющий файл держит NAudio, и ATL может не суметь его переписать (блок обложки мог вырасти). Хендл плеера
        // освобождается на время записи (после плавного затухания, без щелчка), воспроизведение возобновляется с той же
        // позиции при любом исходе.
        var resumeInfo = _owner is null ? null : await _owner.ReleaseFileForExternalWriteAsync(_filePath);

        try
        {
            var tagFile = AtlTrackAccess.Open(_filePath, readPictures: true);

            tagFile.Title = string.IsNullOrWhiteSpace(TitleBox.Text) ? "" : TitleBox.Text.Trim();
            // Оставляем исходные разделители, если пользователь редактировал другие поля.
            string artistText = ArtistText;
            if (artistText != _originalArtists)
                ArtistCredits.Write(tagFile, artistText, literalCommas: true);
            tagFile.Album = string.IsNullOrWhiteSpace(AlbumBox.Text) ? "" : AlbumBox.Text.Trim();
            tagFile.Genre = string.IsNullOrWhiteSpace(GenreBox.Text) ? "" : GenreBox.Text.Trim();
            tagFile.Comment = string.IsNullOrWhiteSpace(CommentBox.Text) ? "" : CommentBox.Text.Trim();
            tagFile.Year = int.TryParse(YearBox.Text, out var year) ? year : 0;
            tagFile.TrackNumber = int.TryParse(TrackNumberBox.Text, out var trackNumber) ? trackNumber : 0;

            if (_coverArtChanged)
            {
                tagFile.EmbeddedPictures.Clear();
                if (_pendingCoverBytes is { } coverBytes)
                {
                    var picture = ATL.PictureInfo.fromBinaryData(coverBytes, ATL.PictureInfo.PIC_TYPE.Front);
                    tagFile.EmbeddedPictures.Add(picture);
                }
            }

            if (!AtlTrackAccess.Save(tagFile))
                throw new IOException(LocalizationService.Translate("Не удалось записать теги в файл."));
            Saved = true;

            // Переименование идёт, пока плеер ещё не вернул себе файл: так Windows не держит его, а воспроизведение
            // потом продолжится уже по новому пути.
            if (RenameFileCheckBox.IsChecked == true && _owner is not null)
            {
                string? skipReason = _owner.ExplainTrackRenameSkip(_filePath);
                FileNameNormalizer.RenameResult renameResult = _owner.RenameTrackFileAfterTagEdit(_filePath);
                if (renameResult.RenamedPaths.TryGetValue(_filePath, out string? renamedPath))
                {
                    FinalPath = renamedPath;
                }
                else if (renameResult.Errors.Count > 0 || skipReason is not null)
                {
                    string reason = renameResult.Errors.FirstOrDefault() ?? skipReason!;
                    ShowError($"Теги сохранены, но файл не переименован: {reason}");
                    RenameFileCheckBox.IsChecked = false;
                    SaveButton.IsEnabled = true;
                    return;
                }
            }

            Close();
        }
        catch (Exception ex)
        {
            // Файл может быть занят, доступен только для чтения, без поддержки записи тегов
            // для этого формата и т.п. — сообщаем прямо в окне, а не роняем весь плеер
            ShowError($"Не удалось сохранить: {ex.Message}");
            SaveButton.IsEnabled = true;
        }
        finally
        {
            if (resumeInfo != null) _owner!.ResumeAfterExternalWrite(FinalPath, resumeInfo.Value);
        }
    }

    // Копирование названия трека (имени файла) из шапки окна. Иконка на кнопке на секунду
    // сменяется на галочку — простой способ подтвердить копирование без Toast/MessageBox.
    private void CopyFileNameButton_Click(object sender, RoutedEventArgs e)
    {
        // В буфер копируем название без расширения (.mp3 и т.п.) — в отличие от заголовка
        // выше, где расширение оставлено для наглядности, какой именно файл открыт.
        System.Windows.Clipboard.SetText(Path.GetFileNameWithoutExtension(_filePath));

        CopyFileNameIcon.Icon = "IconCheckmark";
        var revertTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(1.1) };
        revertTimer.Tick += (_, _) =>
        {
            CopyFileNameIcon.Icon = "IconCopy";
            revertTimer.Stop();
        };
        revertTimer.Start();
    }

    private void CancelButton_Click(object sender, RoutedEventArgs e) => Close();

    private void ShowError(string message)
    {
        ErrorText.Text = message;
        ErrorText.Visibility = Visibility.Visible;
    }
}
