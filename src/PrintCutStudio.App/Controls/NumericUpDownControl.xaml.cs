using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace PrintCutStudio.App.Controls;

public partial class NumericUpDownControl : UserControl
{
    private bool _isUpdatingText;

    public static readonly DependencyProperty ValueProperty =
        DependencyProperty.Register(
            nameof(Value),
            typeof(double),
            typeof(NumericUpDownControl),
            new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.BindsTwoWayByDefault, OnValuePropertyChanged));

    public static readonly DependencyProperty MinimumProperty =
        DependencyProperty.Register(nameof(Minimum), typeof(double), typeof(NumericUpDownControl), new PropertyMetadata(double.MinValue));

    public static readonly DependencyProperty MaximumProperty =
        DependencyProperty.Register(nameof(Maximum), typeof(double), typeof(NumericUpDownControl), new PropertyMetadata(double.MaxValue));

    public static readonly DependencyProperty StepProperty =
        DependencyProperty.Register(nameof(Step), typeof(double), typeof(NumericUpDownControl), new PropertyMetadata(1.0));

    public static readonly DependencyProperty DecimalsProperty =
        DependencyProperty.Register(nameof(Decimals), typeof(int), typeof(NumericUpDownControl), new PropertyMetadata(1, OnFormatPropertyChanged));

    public static readonly DependencyProperty SuffixProperty =
        DependencyProperty.Register(nameof(Suffix), typeof(string), typeof(NumericUpDownControl), new PropertyMetadata(string.Empty, OnSuffixPropertyChanged));

    public double Value
    {
        get => (double)GetValue(ValueProperty);
        set => SetValue(ValueProperty, value);
    }

    public double Minimum
    {
        get => (double)GetValue(MinimumProperty);
        set => SetValue(MinimumProperty, value);
    }

    public double Maximum
    {
        get => (double)GetValue(MaximumProperty);
        set => SetValue(MaximumProperty, value);
    }

    public double Step
    {
        get => (double)GetValue(StepProperty);
        set => SetValue(StepProperty, value);
    }

    public int Decimals
    {
        get => (int)GetValue(DecimalsProperty);
        set => SetValue(DecimalsProperty, value);
    }

    public string Suffix
    {
        get => (string)GetValue(SuffixProperty);
        set => SetValue(SuffixProperty, value);
    }

    public NumericUpDownControl()
    {
        InitializeComponent();
        SyncTextFromValue();
        SyncSuffix();
    }

    private static void OnValuePropertyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is NumericUpDownControl ctrl)
            ctrl.SyncTextFromValue();
    }

    private static void OnFormatPropertyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is NumericUpDownControl ctrl)
            ctrl.SyncTextFromValue();
    }

    private static void OnSuffixPropertyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is NumericUpDownControl ctrl)
            ctrl.SyncSuffix();
    }

    private void SyncSuffix()
    {
        SuffixTextBlock.Text = Suffix ?? string.Empty;
        SuffixTextBlock.Visibility = string.IsNullOrEmpty(Suffix) ? Visibility.Collapsed : Visibility.Visible;
    }

    private void SyncTextFromValue()
    {
        if (_isUpdatingText)
            return;

        _isUpdatingText = true;
        try
        {
            int dec = Math.Clamp(Decimals, 0, 4);
            double rounded = Math.Round(Value, dec, MidpointRounding.AwayFromZero);
            if (Math.Abs(rounded) < 1e-9) rounded = 0.0; // avoid "-0.0"
            ValueTextBox.Text = rounded.ToString($"F{dec}", CultureInfo.InvariantCulture);
        }
        finally
        {
            _isUpdatingText = false;
        }
    }

    private void CommitText(bool selectAllAfter)
    {
        string raw = (ValueTextBox.Text ?? string.Empty).Trim().Replace(',', '.');
        if (double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed))
        {
            ApplyNewValue(parsed);
        }
        else
        {
            SyncTextFromValue();
        }

        if (selectAllAfter)
            ValueTextBox.SelectAll();
    }

    private void ApplyNewValue(double candidate)
    {
        int dec = Math.Clamp(Decimals, 0, 4);
        double clamped = Math.Clamp(candidate, Minimum, Maximum);
        double rounded = Math.Round(clamped, dec, MidpointRounding.AwayFromZero);
        if (Math.Abs(rounded) < 1e-9) rounded = 0.0;

        SetCurrentValue(ValueProperty, rounded);
        SyncTextFromValue();
    }

    private void OnIncrementClicked(object sender, RoutedEventArgs e)
    {
        CommitText(selectAllAfter: false);
        ApplyNewValue(Value + Step);
    }

    private void OnDecrementClicked(object sender, RoutedEventArgs e)
    {
        CommitText(selectAllAfter: false);
        ApplyNewValue(Value - Step);
    }

    private void OnValueTextBoxPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key is Key.Enter or Key.Return)
        {
            CommitText(selectAllAfter: true);
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            SyncTextFromValue();
            ValueTextBox.SelectAll();
            e.Handled = true;
        }
        else if (e.Key == Key.Up)
        {
            CommitText(selectAllAfter: false);
            ApplyNewValue(Value + Step);
            ValueTextBox.SelectAll();
            e.Handled = true;
        }
        else if (e.Key == Key.Down)
        {
            CommitText(selectAllAfter: false);
            ApplyNewValue(Value - Step);
            ValueTextBox.SelectAll();
            e.Handled = true;
        }
    }

    private void OnValueTextBoxGotFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        ValueTextBox.SelectAll();
    }

    private void OnValueTextBoxPreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (!ValueTextBox.IsKeyboardFocusWithin)
        {
            ValueTextBox.Focus();
            ValueTextBox.SelectAll();
            e.Handled = true;
        }
    }

    private void OnValueTextBoxLostFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        CommitText(selectAllAfter: false);
    }
}
