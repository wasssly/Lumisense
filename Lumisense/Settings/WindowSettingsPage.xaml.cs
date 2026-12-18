using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using static Lumisense.BackgroundTask;

namespace Lumisense;

// Создаётся при первом показе страницы (см. SettingsWindow.EnsurePageBuilt).
public sealed partial class WindowSettingsPage : System.Windows.Controls.UserControl, ILazySettingsPage
{
    private readonly AppSettings _settings;
    private readonly ISettingsHost _owner;

    // Глушит Changed-обработчики, пока значения читаются из настроек.
    private bool _isInitializing = true;

    internal WindowSettingsPage(Window window, AppSettings settings, ISettingsHost owner)
    {
        _settings = settings;
        _owner = owner;

        // StaticResource разбирается до того, как элементы попадут в дерево окна, поэтому ресурсы окна подключаются заранее.
        Resources.MergedDictionaries.Add(window.Resources);
        InitializeComponent();

        AlwaysOnTopCheckBox.IsChecked = _settings.AlwaysOnTop;
        MinimizeToTrayCheckBox.IsChecked = _settings.MinimizeToTrayOnClose;
        LaunchOnStartupCheckBox.IsChecked = StartupManager.IsEnabled();
        StartHiddenInTrayCheckBox.IsChecked = _settings.StartHiddenInTray;
        foreach (System.Windows.Controls.CheckBox box in TaskbarActionsPanel.Children.OfType<System.Windows.Controls.CheckBox>())
            box.IsChecked = box.Tag is string id && _settings.TaskbarActions.Contains(id, StringComparer.Ordinal);
        RefreshViewModeRadios();
        MainWindowLayoutClassicRadio.IsChecked = _settings.MainWindowLayout == "Classic";
        MainWindowLayoutGlassRadio.IsChecked = _settings.MainWindowLayout == "Glass";
        MainWindowLayoutVinylRadio.IsChecked = _settings.MainWindowLayout == "Vinyl";
        MainWindowLayoutCompactRadio.IsChecked = _settings.MainWindowLayout == "Compact";
        MainWindowLayoutPosterRadio.IsChecked = _settings.MainWindowLayout == "Poster";
        MainWindowLayoutCenterRadio.IsChecked = _settings.MainWindowLayout == "Center";
        ClassicShowSideButtonsCheckBox.IsChecked = _settings.ClassicShowSideButtons;
        GlassControlsBackgroundCheckBox.IsChecked = _settings.GlassControlsBackground;
        CenterTintedBackgroundCheckBox.IsChecked = _settings.CenterTintedBackground;
        CenterControlsBackgroundCheckBox.IsChecked = _settings.CenterControlsBackground;
        ControlButtonsBackgroundCheckBox.IsChecked = _settings.ControlButtonsBackground;
        PlayButtonAccentRadio.IsChecked = _settings.PlayButtonAccentBackground;
        PlayButtonPlainRadio.IsChecked = !_settings.PlayButtonAccentBackground;
        PlayButtonSquareRadio.IsChecked = !_settings.PlayButtonRound;
        PlayButtonRoundRadio.IsChecked = _settings.PlayButtonRound;
        MoreMenuSpringRadio.IsChecked = _settings.MoreMenuSpring;
        MoreMenuClassicRadio.IsChecked = !_settings.MoreMenuSpring;
        SettingsWindow.SelectComboByTag(CompactCoverAlignmentCombo, _settings.CompactCoverAlignment);
        ClassicSlotsGrid.IsEnabled = _settings.ClassicShowSideButtons;
        SelectClassicSlotCombos(MainWindow.NormalizeClassicSlots(_settings.ClassicControlSlots));

        // Выпадающие списки радиогрупп читают отмеченные радиокнопки, поэтому связываются после загрузки настроек.
        RadioComboLinks.Initialize(this, FindName);
        _isInitializing = false;
    }

    public void MoveContentTo(System.Windows.Controls.Panel host) => LazySettingsPage.MoveChildren(PageWindow, host);

    public FrameworkElement? FindElement(string name) => FindName(name) as FrameworkElement;

    private System.Windows.Controls.ComboBox[] ClassicSlotCombos() =>
        [ClassicSlot0Combo, ClassicSlot1Combo, ClassicSlot2Combo, ClassicSlot3Combo];

    private void SelectClassicSlotCombos(IReadOnlyList<string> slots)
    {
        var combos = ClassicSlotCombos();
        for (int i = 0; i < combos.Length; i++) SettingsWindow.SelectComboByTag(combos[i], slots[i]);
    }

    // Кнопки по бокам от «Назад / Пуск / Вперёд» в новом виде: включение и выбор четырёх мест.
    private void ClassicLayoutOptions_Changed(object sender, RoutedEventArgs e)
    {
        if (_isInitializing) return;

        // Список без выбранного пункта значит «ещё не заполнен» (окно в процессе загрузки), а не «Нет»: иначе слоты затираются пустыми.
        if (ClassicSlotCombos().Any(combo => combo.SelectedItem is null)) return;

        _settings.ClassicShowSideButtons = ClassicShowSideButtonsCheckBox.IsChecked == true;
        ClassicSlotsGrid.IsEnabled = _settings.ClassicShowSideButtons;
        List<string> slots = MainWindow.NormalizeClassicSlots(ClassicSlotCombos().Select(combo => SettingsWindow.SelectedTag(combo, string.Empty)));
        _settings.ClassicControlSlots = slots;

        // Повторно выбранная кнопка сбрасывается в «Нет»: показываем это в списках сразу.
        bool wasInitializing = _isInitializing;
        _isInitializing = true;
        try
        {
            SelectClassicSlotCombos(slots);
        }
        finally
        {
            _isInitializing = wasInitializing;
        }

        _owner.ApplyMainWindowLayoutLive();
        FireAndForget(SettingsManager.SaveAsync(_settings), "SaveSettingsAsync");
    }

    private void GlassControlsBackground_Changed(object sender, RoutedEventArgs e)
    {
        if (_isInitializing) return;

        _settings.GlassControlsBackground = GlassControlsBackgroundCheckBox.IsChecked == true;
        _owner.ApplyMainWindowLayoutLive();
        FireAndForget(SettingsManager.SaveAsync(_settings), "SaveSettingsAsync");
    }

    private void CenterOptions_Changed(object sender, RoutedEventArgs e)
    {
        if (_isInitializing) return;
        if (ReferenceEquals(sender, CenterTintedBackgroundCheckBox)) NewFeatureBadges.Dismiss("CenterTinted");
        else if (ReferenceEquals(sender, CenterControlsBackgroundCheckBox)) NewFeatureBadges.Dismiss("CenterControls");


        _settings.CenterTintedBackground = CenterTintedBackgroundCheckBox.IsChecked == true;
        _settings.CenterControlsBackground = CenterControlsBackgroundCheckBox.IsChecked == true;
        _owner.ApplyMainWindowLayoutLive();
        FireAndForget(SettingsManager.SaveAsync(_settings), "SaveSettingsAsync");
    }

    private void ControlButtonsBackground_Changed(object sender, RoutedEventArgs e)
    {
        if (_isInitializing) return;

        _settings.ControlButtonsBackground = ControlButtonsBackgroundCheckBox.IsChecked == true;
        _owner.ApplyMainWindowLayoutLive();
        FireAndForget(SettingsManager.SaveAsync(_settings), "SaveSettingsAsync");
    }

    private void PlayButtonStyle_Changed(object sender, RoutedEventArgs e)
    {
        if (_isInitializing) return;

        _settings.PlayButtonAccentBackground = PlayButtonAccentRadio.IsChecked == true;
        _owner.ApplyMainWindowLayoutLive();
        FireAndForget(SettingsManager.SaveAsync(_settings), "SaveSettingsAsync");
    }

    private void MoreMenuStyle_Changed(object sender, RoutedEventArgs e)
    {
        if (_isInitializing) return;
        NewFeatureBadges.Dismiss("MoreMenuSpring");

        _settings.MoreMenuSpring = MoreMenuSpringRadio.IsChecked == true;
        FireAndForget(SettingsManager.SaveAsync(_settings), "SaveSettingsAsync");
    }

    private void PlayButtonShape_Changed(object sender, RoutedEventArgs e)
    {
        if (_isInitializing) return;

        _settings.PlayButtonRound = PlayButtonRoundRadio.IsChecked == true;
        _owner.ApplyMainWindowLayoutLive();
        FireAndForget(SettingsManager.SaveAsync(_settings), "SaveSettingsAsync");
    }

    private void CompactCoverAlignment_Changed(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (_isInitializing) return;

        _settings.CompactCoverAlignment = SettingsWindow.SelectedTag(CompactCoverAlignmentCombo, "Left");
        _owner.ApplyMainWindowLayoutLive();
        FireAndForget(SettingsManager.SaveAsync(_settings), "SaveSettingsAsync");
    }

    private void MainWindowLayoutRadio_Checked(object sender, RoutedEventArgs e)
    {
        if (_isInitializing || sender is not System.Windows.Controls.RadioButton { Tag: string layout }) return;

        _settings.MainWindowLayout = layout;
        NewFeatureBadges.Dismiss("MainWindowLayoutCenter");
        _owner.ApplyMainWindowLayoutLive();
        FireAndForget(SettingsManager.SaveAsync(_settings), "SaveSettingsAsync");
    }

    private void PlayerViewModeRadio_Checked(object sender, RoutedEventArgs e)
    {
        if (_isInitializing) return;
        if (sender is not System.Windows.Controls.RadioButton { Tag: string modeName }) return;
        _owner.SetPlayerViewModeByName(modeName);
    }

    private void AlwaysOnTopCheckBox_Changed(object sender, RoutedEventArgs e)
    {
        if (_isInitializing) return;

        _settings.AlwaysOnTop = AlwaysOnTopCheckBox.IsChecked == true;

        // Пока активен мини-плеер, поверх окон управляет отдельная мини-настройка —
        // обычную применяем только когда плеер в обычном виде
        if (!_owner.IsMiniMode)
            _owner.Topmost = _settings.AlwaysOnTop;
    }

    private void MinimizeToTrayCheckBox_Changed(object sender, RoutedEventArgs e)
    {
        if (_isInitializing) return;

        _settings.MinimizeToTrayOnClose = MinimizeToTrayCheckBox.IsChecked == true;
    }

    private void LaunchOnStartupCheckBox_Changed(object sender, RoutedEventArgs e)
    {
        if (_isInitializing) return;

        if (StartupManager.SetEnabled(LaunchOnStartupCheckBox.IsChecked == true)) return;

        // Реестр не изменился — возвращаем флажок к фактическому состоянию.
        bool wasInitializing7 = _isInitializing;
        _isInitializing = true;
        try
        {
            LaunchOnStartupCheckBox.IsChecked = StartupManager.IsEnabled();
        }
        finally
        {
            _isInitializing = wasInitializing7;
        }
    }

    private void TaskbarActionCheckBox_Changed(object sender, RoutedEventArgs e)
    {
        if (_isInitializing) return;

        // Порядок в меню Windows задаёт каталог, а не порядок включения.
        _settings.TaskbarActions = TaskbarActionsPanel.Children.OfType<System.Windows.Controls.CheckBox>()
            .Where(box => box.IsChecked == true && box.Tag is string)
            .Select(box => (string)box.Tag)
            .ToList();
        _owner.RefreshTaskbarJumpList();
    }

    private void StartHiddenInTrayCheckBox_Changed(object sender, RoutedEventArgs e)
    {
        if (_isInitializing) return;

        _settings.StartHiddenInTray = StartHiddenInTrayCheckBox.IsChecked == true;
    }

    // Отмечает миниатюру текущего вида плеера — при открытии окна и извне (MainWindow), когда вид сменили меню заголовка
    // или кнопкой мини-плеера, чтобы страница не отставала от состояния.
    public void RefreshViewModeRadios()
    {
        bool wasInitializing2 = _isInitializing;
        _isInitializing = true;
        try
        {
            switch (_owner.CurrentViewModeName)
            {
                case "Square": ViewModeSquareRadio.IsChecked = true; break;
                case "Rectangular": ViewModeRectangularRadio.IsChecked = true; break;
                case "Mini": ViewModeMiniRadio.IsChecked = true; break;
            }
        }
        finally
        {
            _isInitializing = wasInitializing2;
        }
    }
}
