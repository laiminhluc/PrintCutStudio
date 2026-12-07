using System.Windows;
using PrintCutStudio.Core.Services;

namespace PrintCutStudio.App.Views;

public partial class LockPasswordSettingsWindow : Window
{
    private readonly SecuritySettingsRepository _repository;
    private SecuritySettings _settings;

    public SecuritySettings UpdatedSettings => _settings;

    public LockPasswordSettingsWindow(SecuritySettingsRepository repository)
    {
        InitializeComponent();
        _repository = repository ?? throw new ArgumentNullException(nameof(repository));
        _settings = _repository.Load();

        AutoLockAfterPdfCheckBox.IsChecked = _settings.AutoLockAfterPdfExport;
        RefreshPasswordUiState();

        Loaded += (_, _) =>
        {
            if (_settings.HasPassword)
                CurrentPasswordInput.Focus();
            else
                NewPasswordInput.Focus();
        };
    }

    private void RefreshPasswordUiState()
    {
        bool hasPwd = _settings.HasPassword;
        PasswordStatusText.Text = hasPwd ? "Đang bật mật khẩu" : "Chưa đặt mật khẩu";
        CurrentPasswordPanel.Visibility = hasPwd ? Visibility.Visible : Visibility.Collapsed;
        RemovePasswordButton.Visibility = hasPwd ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnSaveClick(object sender, RoutedEventArgs e)
    {
        HideError();
        string newPwd = NewPasswordInput.Password ?? string.Empty;
        string confirmPwd = ConfirmPasswordInput.Password ?? string.Empty;
        bool wantsPasswordChange = !string.IsNullOrEmpty(newPwd) || !string.IsNullOrEmpty(confirmPwd);

        if (wantsPasswordChange)
        {
            if (_settings.HasPassword)
            {
                string currentPwd = CurrentPasswordInput.Password ?? string.Empty;
                if (!SecuritySettingsRepository.VerifyPassword(
                        currentPwd,
                        _settings.PasswordHashBase64,
                        _settings.PasswordSaltBase64,
                        _settings.PasswordIterations))
                {
                    ShowError("Mật khẩu hiện tại không đúng. Không thể đổi mật khẩu.");
                    CurrentPasswordInput.Focus();
                    return;
                }
            }

            if (!SecuritySettingsRepository.ValidatePasswordFormat(newPwd, out string formatError))
            {
                ShowError(formatError);
                NewPasswordInput.Focus();
                return;
            }

            if (!string.Equals(newPwd, confirmPwd, StringComparison.Ordinal))
            {
                ShowError("Mật khẩu nhập lại không khớp.");
                ConfirmPasswordInput.Focus();
                return;
            }

            var (hash, salt, iterations) = SecuritySettingsRepository.HashPassword(newPwd);
            _settings.PasswordHashBase64 = hash;
            _settings.PasswordSaltBase64 = salt;
            _settings.PasswordIterations = iterations;
        }

        _settings.AutoLockAfterPdfExport = AutoLockAfterPdfCheckBox.IsChecked == true;
        _repository.Save(_settings);

        DialogResult = true;
        Close();
    }

    private void OnRemovePasswordClick(object sender, RoutedEventArgs e)
    {
        HideError();
        if (!_settings.HasPassword)
            return;

        string currentPwd = CurrentPasswordInput.Password ?? string.Empty;
        if (!SecuritySettingsRepository.VerifyPassword(
                currentPwd,
                _settings.PasswordHashBase64,
                _settings.PasswordSaltBase64,
                _settings.PasswordIterations))
        {
            ShowError("Vui lòng nhập đúng Mật khẩu hiện tại trước khi tắt mật khẩu.");
            CurrentPasswordInput.Focus();
            return;
        }

        _settings.PasswordHashBase64 = null;
        _settings.PasswordSaltBase64 = null;
        _settings.AutoLockAfterPdfExport = AutoLockAfterPdfCheckBox.IsChecked == true;
        _repository.Save(_settings);

        DialogResult = true;
        Close();
    }

    private void ShowError(string message)
    {
        ErrorText.Text = message;
        ErrorText.Visibility = Visibility.Visible;
    }

    private void HideError()
    {
        ErrorText.Text = string.Empty;
        ErrorText.Visibility = Visibility.Collapsed;
    }
}
