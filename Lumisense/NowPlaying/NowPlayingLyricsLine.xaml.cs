using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;

namespace Lumisense;

/// <summary>
/// Строка синхронизированного текста в Now Playing: один TextBlock и не больше одного эффекта (свечение или размытие).
/// </summary>
public partial class NowPlayingLyricsLine : UserControl
{
    private static readonly Color InitialTextColor = Color.FromArgb(0xA6, 0xFF, 0xFF, 0xFF);
    private static readonly Color TransparentWhite = Color.FromArgb(0x00, 0xFF, 0xFF, 0xFF);

    private readonly SolidColorBrush _textBrush = new(InitialTextColor);
    private readonly SolidColorBrush _pillBrush = new(TransparentWhite);
    private readonly ScaleTransform _scaleTransform = new(1, 1);

    // ScaleY и LineHeight меняются от одного значения: две отдельные анимации расходятся и дёргают базовые линии.
    private static readonly DependencyProperty AnimatedScaleYProperty = DependencyProperty.Register(
        nameof(AnimatedScaleY),
        typeof(double),
        typeof(NowPlayingLyricsLine),
        new PropertyMetadata(1.0, OnAnimatedScaleYChanged));

    private double AnimatedScaleY
    {
        get => (double)GetValue(AnimatedScaleYProperty);
        set => SetValue(AnimatedScaleYProperty, value);
    }

    private static void OnAnimatedScaleYChanged(DependencyObject sender, DependencyPropertyChangedEventArgs e)
    {
        if (sender is NowPlayingLyricsLine owner && e.NewValue is double scale)
            owner.ApplyVerticalScaleValue(scale);
    }

    private bool _hasState;
    private Color _targetTextColor = InitialTextColor;
    private Color _targetPillColor = TransparentWhite;
    private double _targetBarOpacity;
    private double _targetScale = 1.0;
    private bool _targetGlow;
    private double _targetGlowRadius;
    private double _targetGlowOpacity;
    private double _targetBlurRadius;

    // У каждого свойства своё поколение: смена одного не должна обрывать переход другого.
    private int _textGeneration;
    private int _pillGeneration;
    private int _scaleXGeneration;
    private int _scaleYGeneration;
    private int _barGeneration;
    private int _effectGeneration;

    // ScaleTransform растягивает и интервал между перенесёнными строками, поэтому LineHeight делится на тот же масштаб.
    private bool _hasMultipleVisualLines;
    private double _naturalLineSpacing;
    private double _naturalTextHeight;
    private double _lineMetricsFontSize;
    private bool _pendingVerticalScale;
    private double _pendingScaleYTarget = 1.0;
    private TimeSpan _pendingScaleYDuration;
    private TimeSpan _pendingScaleYDelay;
    private IEasingFunction _pendingScaleYEasing = new CubicEase();
    private bool _pendingScaleYAnimate;

    public NowPlayingLyricsLine()
    {
        InitializeComponent();
        LineText.Foreground = _textBrush;
        PillBackground.Background = _pillBrush;
        // Масштабируется только LineText: эффект висит на TextHost и не растягивается вместе с буквами.
        LineText.RenderTransform = _scaleTransform;
        LineText.SizeChanged += (_, _) => UpdateTransformOrigin();
        Loaded += (_, _) =>
        {
            // Состояние могли задать до загрузки элемента, а переносы строк измеряются только по готовой разметке.
            LineText.UpdateLayout();
            RefreshLineMetrics(LineText.FontSize);
            UpdateTransformOrigin();

            if (_pendingVerticalScale)
            {
                _pendingVerticalScale = false;
                AnimateVerticalScale(
                    _pendingScaleYTarget,
                    _pendingScaleYDuration,
                    _pendingScaleYEasing,
                    _pendingScaleYDelay,
                    _pendingScaleYAnimate);
            }
            else if (_hasMultipleVisualLines && _naturalLineSpacing > 0
                && double.IsNaN(LineText.LineHeight) && Math.Abs(_scaleTransform.ScaleY - 1.0) > 0.0005)
            {
                // Элемент загрузился после задания состояния: интервал строк поправляется под текущий масштаб.
                ApplyLineHeightForCurrentScale();
            }
        };
        DataContextChanged += (_, _) => ResetForRecycledItem();
    }

    private void ResetForRecycledItem()
    {
        // Контейнер переиспользуется: старые обработчики и анимации не должны повлиять на новую строку.
        _textGeneration++;
        _pillGeneration++;
        _scaleXGeneration++;
        _scaleYGeneration++;
        _barGeneration++;
        _effectGeneration++;
        _pendingVerticalScale = false;
        _hasMultipleVisualLines = false;
        _naturalLineSpacing = 0;
        _naturalTextHeight = 0;
        _lineMetricsFontSize = 0;
        _hasState = false;

        _targetTextColor = InitialTextColor;
        _targetPillColor = TransparentWhite;
        _targetBarOpacity = 0;
        _targetScale = 1.0;
        _targetGlow = false;
        _targetGlowRadius = 0;
        _targetGlowOpacity = 0;
        _targetBlurRadius = 0;

        _textBrush.BeginAnimation(SolidColorBrush.ColorProperty, null);
        _textBrush.Color = InitialTextColor;
        _pillBrush.BeginAnimation(SolidColorBrush.ColorProperty, null);
        _pillBrush.Color = TransparentWhite;
        _scaleTransform.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        _scaleTransform.ScaleX = 1;
        BeginAnimation(AnimatedScaleYProperty, null);
        SetValue(AnimatedScaleYProperty, 1.0);
        _scaleTransform.ScaleY = 1;
        LineText.BeginAnimation(TextBlock.LineHeightProperty, null);
        LineText.ClearValue(TextBlock.LineHeightProperty);
        LineText.LineStackingStrategy = LineStackingStrategy.MaxHeight;
        LineText.VerticalAlignment = VerticalAlignment.Center;
        TextHost.MinHeight = 0;
        ActiveBar.BeginAnimation(UIElement.OpacityProperty, null);
        ActiveBar.Opacity = 0;
        // Эффект висит на TextHost, чтобы его границы не влияли на раскладку букв.
        if (TextHost.Effect is BlurEffect oldBlur)
            oldBlur.BeginAnimation(BlurEffect.RadiusProperty, null);
        TextHost.Effect = null;
    }

    public void ApplyVisualState(
        double textOpacity,
        bool useGlow,
        double glowRadius,
        double glowOpacity,
        double blurRadius,
        double scale,
        bool showBar,
        Color pillColor,
        double fontSize,
        TextAlignment textAlignment,
        double horizontalPadding,
        TimeSpan duration,
        IEasingFunction easing,
        TimeSpan delay,
        bool animate)
    {
        bool firstState = !_hasState;
        _hasState = true;

        Color nextTextColor = Color.FromArgb(
            (byte)Math.Round(Math.Clamp(textOpacity, 0, 1) * 255), 0xFF, 0xFF, 0xFF);
        Color nextPillColor = pillColor;
        double nextBarOpacity = showBar ? 1.0 : 0.0;
        double nextScale = Math.Max(0.1, scale);
        double nextGlowRadius = Math.Max(0, glowRadius);
        double nextGlowOpacity = Math.Clamp(glowOpacity, 0, 1);
        double nextBlurRadius = Math.Max(0, blurRadius);

        bool textChanged = firstState || _targetTextColor != nextTextColor;
        bool pillChanged = firstState || _targetPillColor != nextPillColor;
        bool barChanged = firstState || Math.Abs(_targetBarOpacity - nextBarOpacity) > 0.001;
        bool scaleChanged = firstState || Math.Abs(_targetScale - nextScale) > 0.001;
        bool effectChanged = firstState
            || _targetGlow != useGlow
            || (useGlow && (Math.Abs(_targetGlowRadius - nextGlowRadius) > 0.01
                || Math.Abs(_targetGlowOpacity - nextGlowOpacity) > 0.001))
            || (!useGlow && Math.Abs(_targetBlurRadius - nextBlurRadius) > 0.01);

        _targetTextColor = nextTextColor;
        _targetPillColor = nextPillColor;
        _targetBarOpacity = nextBarOpacity;
        _targetScale = nextScale;
        _targetGlow = useGlow;
        _targetGlowRadius = nextGlowRadius;
        _targetGlowOpacity = nextGlowOpacity;
        _targetBlurRadius = nextBlurRadius;

        // Метрики шрифта не анимируются, меняется только RenderTransform: соседние строки не двигаются.
        LineText.FontSize = fontSize;
        LineText.TextAlignment = textAlignment;

        double side = Math.Max(14, horizontalPadding);
        Thickness margin = new(side, 10, side, 10);
        bool marginChanged = !TextHost.Margin.Equals(margin);
        if (marginChanged)
            TextHost.Margin = margin;

        // Переносы измеряются до масштаба, чтобы сохранить расстояние между базовыми линиями.
        if (firstState || marginChanged || !LineText.IsMeasureValid || !LineText.IsArrangeValid)
            LineText.UpdateLayout();
        bool lineMetricsChanged = RefreshLineMetrics(fontSize);
        UpdateTransformOrigin(textAlignment);

        if (textChanged)
            AnimateColor(_textBrush, nextTextColor, duration, easing, delay, animate, ++_textGeneration,
                () => _textGeneration);
        if (pillChanged)
            AnimateColor(_pillBrush, nextPillColor, duration, easing, delay, animate, ++_pillGeneration,
                () => _pillGeneration);
        if (scaleChanged || lineMetricsChanged)
            AnimateScale(nextScale, duration, easing, delay, animate);
        if (barChanged)
            AnimateBar(nextBarOpacity, duration, easing, delay, animate);
        if (effectChanged)
            UpdateTextEffect(duration, easing, delay, animate, ++_effectGeneration);
    }


    private bool RefreshLineMetrics(double fontSize)
    {
        bool metricsChanged = false;
        if (_lineMetricsFontSize > 0 && double.IsFinite(fontSize)
            && Math.Abs(_lineMetricsFontSize - fontSize) > 0.01)
        {
            double fontScale = fontSize / _lineMetricsFontSize;
            if (_naturalLineSpacing > 0)
                _naturalLineSpacing *= fontScale;
            if (_naturalTextHeight > 0)
                _naturalTextHeight *= fontScale;
            _lineMetricsFontSize = fontSize;
            metricsChanged = true;
        }
        else if (_lineMetricsFontSize <= 0)
        {
            _lineMetricsFontSize = fontSize;
        }

        if (!TryGetVisualLineCount(out bool hasMultipleLines))
        {
            // До первой раскладки WPF видны только явные переводы строк.
            hasMultipleLines = HasExplicitLineBreak();
            if (hasMultipleLines != _hasMultipleVisualLines)
            {
                _hasMultipleVisualLines = hasMultipleLines;
                metricsChanged = true;
            }
            return metricsChanged;
        }

        if (hasMultipleLines != _hasMultipleVisualLines)
        {
            _hasMultipleVisualLines = hasMultipleLines;
            metricsChanged = true;
        }

        if (_hasMultipleVisualLines && _naturalLineSpacing <= 0)
        {
            double measuredSpacing = MeasureVisualLineSpacing();
            if (measuredSpacing > 0 && double.IsFinite(measuredSpacing))
            {
                // TextPointer даёт интервал до RenderTransform; при уже включённой компенсации он переводится в исходный.
                double effectiveLineHeight = LineText.LineHeight;
                double currentScaleY = Math.Max(0.1, _scaleTransform.ScaleY);
                _naturalLineSpacing = double.IsFinite(effectiveLineHeight)
                    ? measuredSpacing * currentScaleY
                    : measuredSpacing;
                metricsChanged = true;
            }
        }

        if (_hasMultipleVisualLines)
        {
            // Компенсация уменьшает высоту TextBlock, поэтому исходная высота резервируется: строка списка не прыгает.
            double measuredHeight = LineText.ActualHeight;
            double currentScaleY = Math.Max(0.1, _scaleTransform.ScaleY);
            bool hasCompensatedLineHeight = double.IsFinite(LineText.LineHeight);
            double naturalHeight = hasCompensatedLineHeight
                ? measuredHeight * currentScaleY
                : measuredHeight;

            // Высота берётся без компенсации, иначе уже исправленное значение попадёт в расчёт повторно.
            if (naturalHeight > 0 && double.IsFinite(naturalHeight))
                _naturalTextHeight = naturalHeight;

            if (_naturalTextHeight > 0)
            {
                TextHost.MinHeight = _naturalTextHeight;
                LineText.VerticalAlignment = VerticalAlignment.Top;
            }
        }

        if (!_hasMultipleVisualLines && double.IsFinite(LineText.LineHeight))
        {
            // После изменения ширины строка могла перестать переноситься: возвращаются обычные метрики.
            LineText.BeginAnimation(TextBlock.LineHeightProperty, null);
            LineText.ClearValue(TextBlock.LineHeightProperty);
            LineText.LineStackingStrategy = LineStackingStrategy.MaxHeight;
            TextHost.MinHeight = 0;
            LineText.VerticalAlignment = VerticalAlignment.Center;
            _naturalTextHeight = 0;
            metricsChanged = true;
        }

        return metricsChanged;
    }

    private bool TryGetVisualLineCount(out bool hasMultipleLines)
    {
        hasMultipleLines = false;
        if (!LineText.IsLoaded || LineText.ActualWidth <= 0 || LineText.ActualHeight <= 0)
            return false;

        TextPointer contentStart = LineText.ContentStart;
        if (!contentStart.HasValidLayout)
            return false;

        TextPointer? secondLine = contentStart.GetLineStartPosition(1, out int linesSkipped);
        hasMultipleLines = secondLine is not null && linesSkipped > 0;
        return true;
    }

    private double MeasureVisualLineSpacing()
    {
        TextPointer firstLine = LineText.ContentStart;
        TextPointer? secondLine = firstLine.GetLineStartPosition(1, out int linesSkipped);
        if (secondLine is null || linesSkipped <= 0)
            return 0;

        Rect firstRect = firstLine.GetCharacterRect(LogicalDirection.Forward);
        Rect secondRect = secondLine.GetCharacterRect(LogicalDirection.Forward);
        if (firstRect.IsEmpty || secondRect.IsEmpty)
            return 0;

        return secondRect.Top - firstRect.Top;
    }

    private bool HasExplicitLineBreak()
    {
        string text = LineText.Text ?? string.Empty;
        return text.IndexOf('\n') >= 0 || text.IndexOf('\r') >= 0;
    }

    private void ApplyLineHeightForCurrentScale() => ApplyVerticalScaleValue(_scaleTransform.ScaleY);

    private void ApplyVerticalScaleValue(double scale)
    {
        scale = Math.Max(0.1, double.IsFinite(scale) ? scale : 1.0);
        _scaleTransform.ScaleY = scale;

        if (_hasMultipleVisualLines && _naturalLineSpacing > 0 && double.IsFinite(_naturalLineSpacing))
        {
            LineText.LineStackingStrategy = LineStackingStrategy.BlockLineHeight;

            // Считается от текущего ScaleY на каждом кадре, поэтому LineHeight * ScaleY не меняется даже при обрыве перехода.
            double compensatedLineHeight = _naturalLineSpacing / scale;
            if (!double.IsFinite(LineText.LineHeight)
                || Math.Abs(LineText.LineHeight - compensatedLineHeight) > 0.0001)
            {
                LineText.LineHeight = compensatedLineHeight;
            }
        }
    }

    // Масштаб идёт вокруг первой базовой линии, чтобы активная строка не подпрыгивала.
    private void UpdateTransformOrigin(TextAlignment? alignment = null)
    {
        double x = alignment switch
        {
            TextAlignment.Center => 0.5,
            TextAlignment.Right => 1.0,
            TextAlignment.Left => 0.0,
            _ => LineText.RenderTransformOrigin.X,
        };

        // Точка масштаба считается в координатах самого LineText: у TextHost они другие и дают скачок на 1 DIP.
        double height = LineText.ActualHeight;
        double baseline = LineText.BaselineOffset;
        double y = height > 0 && double.IsFinite(height) && double.IsFinite(baseline)
            ? Math.Clamp(baseline / height, 0.0, 1.0)
            : 1.0;

        var origin = new Point(x, y);
        if (LineText.RenderTransformOrigin != origin)
            LineText.RenderTransformOrigin = origin;
    }

    private void UpdateTextEffect(
        TimeSpan duration,
        IEasingFunction easing,
        TimeSpan delay,
        bool animate,
        int generation)
    {
        // Свечение висит на TextHost, поэтому его радиус не меняется вместе с масштабом букв.
        if (_targetGlow)
        {
            if (TextHost.Effect is DropShadowEffect currentGlow
                && Math.Abs(currentGlow.BlurRadius - _targetGlowRadius) < 0.01
                && Math.Abs(currentGlow.Opacity - _targetGlowOpacity) < 0.001)
            {
                return;
            }

            var glow = new DropShadowEffect
            {
                Color = Colors.White,
                ShadowDepth = 0,
                Direction = 0,
                BlurRadius = _targetGlowRadius,
                Opacity = _targetGlowOpacity,
                RenderingBias = RenderingBias.Performance,
            };
            glow.Freeze();
            TextHost.Effect = glow;
            return;
        }

        // Свечение заменяется на размытие сразу: встречная анимация меняет границы текста и он дрожит.
        if (TextHost.Effect is DropShadowEffect)
        {
            ApplyBlurImmediately(_targetBlurRadius);
            return;
        }

        // Между двумя радиусами размытия у неактивных строк переход остаётся плавным.
        ApplyBlurTarget(_targetBlurRadius, duration, easing, delay,
            animate && duration > TimeSpan.Zero, generation);
    }

    private void ApplyBlurTarget(
        double radius,
        TimeSpan duration,
        IEasingFunction easing,
        TimeSpan delay,
        bool animate,
        int generation)
    {
        if (radius <= 0.001)
        {
            if (TextHost.Effect is BlurEffect existingBlur)
            {
                if (!animate)
                {
                    TextHost.Effect = null;
                    return;
                }

                AnimateDouble(
                    existingBlur,
                    BlurEffect.RadiusProperty,
                    0,
                    duration,
                    easing,
                    delay,
                    true,
                    () => generation == _effectGeneration,
                    () =>
                    {
                        if (generation == _effectGeneration && !_targetGlow && ReferenceEquals(TextHost.Effect, existingBlur))
                            TextHost.Effect = null;
                    });
            }
            else if (TextHost.Effect is not DropShadowEffect)
            {
                TextHost.Effect = null;
            }
            return;
        }

        if (TextHost.Effect is not BlurEffect blur)
        {
            TextHost.Effect = null;
            blur = new BlurEffect
            {
                Radius = animate ? 0 : radius,
                KernelType = KernelType.Gaussian,
                RenderingBias = RenderingBias.Performance,
            };
            TextHost.Effect = blur;
            if (!animate)
                return;
        }

        AnimateDouble(
            blur,
            BlurEffect.RadiusProperty,
            radius,
            duration,
            easing,
            delay,
            animate,
            () => generation == _effectGeneration);
    }

    private void ApplyBlurImmediately(double radius)
    {
        if (radius <= 0.001)
        {
            TextHost.Effect = null;
            return;
        }

        TextHost.Effect = new BlurEffect
        {
            Radius = radius,
            KernelType = KernelType.Gaussian,
            RenderingBias = RenderingBias.Performance,
        };
    }

    private void AnimateScale(
        double scale,
        TimeSpan duration,
        IEasingFunction easing,
        TimeSpan delay,
        bool animate)
    {
        // X анимируется напрямую, а Y вместе с LineHeight идёт от общего значения в AnimateVerticalScale.
        int xGeneration = ++_scaleXGeneration;
        AnimateDouble(_scaleTransform, ScaleTransform.ScaleXProperty, scale, duration, easing, delay, animate,
            () => xGeneration == _scaleXGeneration);

        if (!LineText.IsLoaded)
        {
            // Переносы нельзя измерить до раскладки: масштаб по Y откладывается до Loaded.
            _pendingVerticalScale = true;
            _pendingScaleYTarget = scale;
            _pendingScaleYDuration = duration;
            _pendingScaleYEasing = easing;
            _pendingScaleYDelay = delay;
            _pendingScaleYAnimate = animate;
            return;
        }

        AnimateVerticalScale(scale, duration, easing, delay, animate);
    }

    private void AnimateVerticalScale(
        double scale,
        TimeSpan duration,
        IEasingFunction easing,
        TimeSpan delay,
        bool animate)
    {
        int yGeneration = ++_scaleYGeneration;

        // Обработчик свойства меняет ScaleY и LineHeight вместе, без расхождения на доли пикселя.
        AnimateDouble(this, AnimatedScaleYProperty, scale, duration, easing, delay, animate,
            () => yGeneration == _scaleYGeneration);
    }

    private void AnimateBar(double opacity, TimeSpan duration, IEasingFunction easing, TimeSpan delay, bool animate)
    {
        int generation = ++_barGeneration;
        AnimateDouble(ActiveBar, UIElement.OpacityProperty, opacity, duration, easing, delay, animate,
            () => generation == _barGeneration);
    }

    private void AnimateColor(
        SolidColorBrush brush,
        Color target,
        TimeSpan duration,
        IEasingFunction easing,
        TimeSpan delay,
        bool animate,
        int generation,
        Func<int> currentGeneration)
    {
        Color from = brush.Color;
        brush.BeginAnimation(SolidColorBrush.ColorProperty, null);
        brush.Color = from;

        if (!animate || duration <= TimeSpan.Zero || from == target)
        {
            brush.Color = target;
            return;
        }

        var animation = new ColorAnimation(from, target, new Duration(duration))
        {
            EasingFunction = easing,
            BeginTime = delay,
            FillBehavior = FillBehavior.HoldEnd,
        };
        animation.Completed += (_, _) =>
        {
            if (generation != currentGeneration())
                return;
            brush.BeginAnimation(SolidColorBrush.ColorProperty, null);
            brush.Color = target;
        };
        brush.BeginAnimation(SolidColorBrush.ColorProperty, animation, HandoffBehavior.SnapshotAndReplace);
    }

    private void AnimateDouble(
        DependencyObject target,
        DependencyProperty property,
        double value,
        TimeSpan duration,
        IEasingFunction easing,
        TimeSpan delay,
        bool animate,
        Func<bool> isCurrent,
        Action? completed = null)
    {
        // Текущее значение фиксируется до замены анимации, чтобы прерванный переход не прыгал.
        double from = (double)target.GetValue(property);
        BeginAnimation(target, property, null);
        target.SetValue(property, from);

        if (!animate || duration <= TimeSpan.Zero || Math.Abs(from - value) < 0.0005)
        {
            target.SetValue(property, value);
            completed?.Invoke();
            return;
        }

        var animation = new DoubleAnimation(from, value, new Duration(duration))
        {
            EasingFunction = easing,
            BeginTime = delay,
            FillBehavior = FillBehavior.HoldEnd,
        };
        animation.Completed += (_, _) =>
        {
            if (!isCurrent())
                return;
            BeginAnimation(target, property, null);
            target.SetValue(property, value);
            completed?.Invoke();
        };
        BeginAnimation(target, property, animation);
    }

    private static TimeSpan Portion(TimeSpan duration, double fraction) =>
        TimeSpan.FromMilliseconds(Math.Max(1, duration.TotalMilliseconds * Math.Clamp(fraction, 0.01, 0.99)));

    private static TimeSpan Remaining(TimeSpan duration, TimeSpan used) =>
        TimeSpan.FromMilliseconds(Math.Max(1, duration.TotalMilliseconds - used.TotalMilliseconds));

    private static void BeginAnimation(
        DependencyObject target,
        DependencyProperty property,
        AnimationTimeline? animation)
    {
        if (target is Animatable animatable)
            animatable.BeginAnimation(property, animation, HandoffBehavior.SnapshotAndReplace);
        else if (target is UIElement element)
            element.BeginAnimation(property, animation, HandoffBehavior.SnapshotAndReplace);
        else
            throw new InvalidOperationException($"Unsupported animation target: {target.GetType().FullName}");
    }
}
