using System.Windows;
using System.Windows.Media;
using Wpf.Ui.Controls;

namespace Lumisense;

// Строка «Экспорт / импорт раздела» внизу страницы настроек: <local:SettingsSectionTransferRow Section="Lyrics" />.
// Список свойств раздела и правила применения живут в LumiSections.
internal sealed class SettingsSectionTransferRow : System.Windows.Controls.UserControl
{
    public static readonly DependencyProperty SectionProperty = DependencyProperty.Register(
        nameof(Section), typeof(string), typeof(SettingsSectionTransferRow), new PropertyMetadata(""));

    public string Section
    {
        get => (string)GetValue(SectionProperty);
        set => SetValue(SectionProperty, value);
    }

    public SettingsSectionTransferRow()
    {
        Margin = new Thickness(0, 24, 0, 0);
        Loaded += (_, _) =>
        {
            if (Content is null) Build();
        };
    }

    private void Build()
    {
        LumiSection? section = LumiSections.Find(Section);
        if (section is null) return;

        var title = new System.Windows.Controls.TextBlock
        {
            Text = LocalizationService.Translate("Перенос настроек раздела"),
            FontWeight = FontWeights.SemiBold,
        };
        var hint = new System.Windows.Controls.TextBlock
        {
            Text = string.Format(LocalizationService.Translate("Сохраняет настройки раздела «{0}» в маленький файл, который можно отправить другому человеку, и загружает такой файл обратно."),
                LocalizationService.Translate(section.Title)),
            FontSize = 12,
            Opacity = 0.65,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 2, 0, 0),
        };
        var export = new Wpf.Ui.Controls.Button { Content = LocalizationService.Translate("Экспортировать…"), Appearance = ControlAppearance.Secondary, Margin = new Thickness(0, 0, 8, 0), Padding = new Thickness(14, 8, 14, 8) };
        var import = new Wpf.Ui.Controls.Button { Content = LocalizationService.Translate("Импортировать…"), Appearance = ControlAppearance.Secondary, Padding = new Thickness(14, 8, 14, 8) };
        export.Click += (_, _) => Export(section);
        import.Click += (_, _) => Import(section);

        var text = new System.Windows.Controls.StackPanel { VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(title);
        text.Children.Add(hint);
        var buttons = new System.Windows.Controls.StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal, Margin = new Thickness(16, 0, 0, 0) };
        buttons.Children.Add(export);
        buttons.Children.Add(import);

        var grid = new System.Windows.Controls.Grid { Margin = new Thickness(0) };
        grid.ColumnDefinitions.Add(new System.Windows.Controls.ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new System.Windows.Controls.ColumnDefinition { Width = GridLength.Auto });
        System.Windows.Controls.Grid.SetColumn(buttons, 1);
        grid.Children.Add(text);
        grid.Children.Add(buttons);

        var row = new System.Windows.Controls.Border { Child = grid };
        row.SetResourceReference(StyleProperty, "SettingsRowStyle");
        Content = row;
    }

    private SettingsWindow? Window => System.Windows.Window.GetWindow(this) as SettingsWindow;

    private void Export(LumiSection section)
    {
        if (Window is not { } window) return;

        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Filter = LocalizationService.Translate(LumiSections.FileFilter),
            DefaultExt = LumiSections.FileExtension,
            FileName = $"Lumisense-{section.Id}{LumiSections.FileExtension}",
        };
        if (dialog.ShowDialog(window) != true) return;

        try
        {
            LumiSections.Export(dialog.FileName, window.SettingsForTransfer, section);
            LocalizedMessageBox.Show(window, "Настройки раздела сохранены.", "Экспорт завершён",
                System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            LocalizedMessageBox.Show(window, $"Не удалось сохранить файл:\n{ex.Message}", "Ошибка экспорта",
                System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Error);
        }
    }

    private void Import(LumiSection section)
    {
        if (Window is not { } window) return;

        var dialog = new Microsoft.Win32.OpenFileDialog { Filter = LocalizationService.Translate(LumiSections.FileFilter) };
        if (dialog.ShowDialog(window) != true) return;

        AppSettings settings = window.SettingsForTransfer;
        if (!SettingsResetRecoveryService.TryCreateSnapshot(settings))
        {
            LocalizedMessageBox.Show(window, LocalizationService.Get(LocalizationKey.ProfileImportSnapshotCreateFailed),
                LocalizationService.Get(LocalizationKey.ProfileResetCancelledTitle),
                System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Error);
            return;
        }

        int? changed = LumiSections.TryApply(dialog.FileName, settings, section);
        if (changed is null)
        {
            LocalizedMessageBox.Show(window, "Не удалось прочитать этот файл: он повреждён или относится к другому разделу.",
                "Ошибка импорта", System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Error);
            return;
        }

        window.FinishSectionImport(section.Id);
    }
}
