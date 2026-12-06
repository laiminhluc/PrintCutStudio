using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;

namespace PrintCutStudio.App.Controls;

/// <summary>
/// Application-wide input ergonomics:
/// 1. Double-click any Slider with <see cref="DoubleClickResetValueProperty"/> to immediately reset to its default value.
/// 2. Press Enter in ANY single-line TextBox across the entire application to commit the new value immediately
///    (normalizing decimal comma -> dot for numeric bindings) and auto-select all text for rapid iteration.
/// </summary>
public static class InputBehaviors
{
    private static bool _globalEnterInstalled;

    public static readonly DependencyProperty DoubleClickResetValueProperty =
        DependencyProperty.RegisterAttached(
            "DoubleClickResetValue",
            typeof(double?),
            typeof(InputBehaviors),
            new PropertyMetadata(null, OnDoubleClickResetValueChanged));

    public static double? GetDoubleClickResetValue(DependencyObject obj)
        => (double?)obj.GetValue(DoubleClickResetValueProperty);

    public static void SetDoubleClickResetValue(DependencyObject obj, double? value)
        => obj.SetValue(DoubleClickResetValueProperty, value);

    private static void OnDoubleClickResetValueChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not Slider slider)
            return;

        slider.PreviewMouseLeftButtonDown -= OnSliderPreviewMouseLeftButtonDown;
        if (e.NewValue != null)
        {
            slider.PreviewMouseLeftButtonDown += OnSliderPreviewMouseLeftButtonDown;
        }
    }

    private static void OnSliderPreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount != 2 || sender is not Slider slider)
            return;

        double? resetValue = GetDoubleClickResetValue(slider);
        if (!resetValue.HasValue)
            return;

        double clamped = Math.Clamp(resetValue.Value, slider.Minimum, slider.Maximum);
        slider.SetCurrentValue(RangeBase.ValueProperty, clamped);
        BindingOperations.GetBindingExpression(slider, RangeBase.ValueProperty)?.UpdateSource();
        e.Handled = true;
    }

    /// <summary>
    /// Installs a global PreviewKeyDown class handler for all TextBoxes in the WPF application so pressing Enter
    /// immediately commits the bound value and highlights the text (CorelDRAW / Illustrator workflow).
    /// </summary>
    public static void InstallGlobalEnterCommit()
    {
        if (_globalEnterInstalled)
            return;

        _globalEnterInstalled = true;
        EventManager.RegisterClassHandler(
            typeof(TextBox),
            UIElement.PreviewKeyDownEvent,
            new KeyEventHandler(OnGlobalTextBoxPreviewKeyDown),
            handledEventsToo: false);
    }

    private static void OnGlobalTextBoxPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Handled || e.Key is not (Key.Enter or Key.Return))
            return;

        if (sender is not TextBox tb || tb.AcceptsReturn || tb.IsReadOnly)
            return;

        // NumericUpDownControl handles Enter directly with min/max clamping & formatting
        if (string.Equals(tb.Tag as string, "NumericUpDownInner", StringComparison.Ordinal))
            return;

        var expr = BindingOperations.GetBindingExpression(tb, TextBox.TextProperty);
        if (expr == null)
            return;

        // If bound to a floating-point property, allow Vietnamese comma decimal input (e.g. "1,5" -> "1.5")
        if (IsNumericBinding(expr) && tb.Text.Contains(','))
        {
            tb.Text = tb.Text.Replace(',', '.');
        }

        expr.UpdateSource();
        tb.SelectAll();
        e.Handled = true;
    }

    private static bool IsNumericBinding(BindingExpression expr)
    {
        try
        {
            object? item = expr.ResolvedSource;
            string? propName = expr.ResolvedSourcePropertyName;
            if (item == null || string.IsNullOrEmpty(propName))
                return false;

            var prop = item.GetType().GetProperty(propName);
            if (prop == null)
                return false;

            var t = Nullable.GetUnderlyingType(prop.PropertyType) ?? prop.PropertyType;
            return t == typeof(double) || t == typeof(float) || t == typeof(decimal);
        }
        catch
        {
            return false;
        }
    }
}
