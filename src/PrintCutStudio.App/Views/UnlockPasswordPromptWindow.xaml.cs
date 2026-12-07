using System.Windows;

namespace PrintCutStudio.App.Views;

public partial class UnlockPasswordPromptWindow : Window
{
    private readonly Func<string, bool> _verifier;

    public UnlockPasswordPromptWindow(string heading, string subtitle, Func<string, bool> verifier)
    {
        InitializeComponent();
        HeadingText.Text = heading;
        SubtitleText.Text = subtitle;
        _verifier = verifier ?? throw new ArgumentNullException(nameof(verifier));

        Loaded += (_, _) => PasswordInput.Focus();
    }

    private void OnConfirmClick(object sender, RoutedEventArgs e)
    {
        string entered = PasswordInput.Password ?? string.Empty;
        if (string.IsNullOrEmpty(entered))
        {
            ShowError("Vui lòng nhập mật khẩu.");
            return;
        }

        if (!_verifier(entered))
        {
            ShowError("Mật khẩu không chính xác. Vui lòng thử lại.");
            PasswordInput.SelectAll();
            PasswordInput.Focus();
            return;
        }

        DialogResult = true;
        Close();
    }

    private void ShowError(string message)
    {
        ErrorText.Text = message;
        ErrorText.Visibility = Visibility.Visible;
    }
}
