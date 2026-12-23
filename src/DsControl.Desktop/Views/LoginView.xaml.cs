using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using DsControl.Desktop.ViewModels;

namespace DsControl.Desktop.Views;

public partial class LoginView : UserControl
{
    public LoginView()
    {
        InitializeComponent();
        DataContextChanged += (_, _) => SyncPasswordState();
    }

    private void PasswordInput_PasswordChanged(object sender, RoutedEventArgs e) =>
        SyncPasswordState();

    private void SyncPasswordState()
    {
        if (DataContext is LoginViewModel viewModel)
        {
            viewModel.SetSecureInputPresent(PasswordInput.Password.Length > 0);
        }
    }

    private async void Submit_Click(object sender, RoutedEventArgs e) =>
        await SubmitAsync();

    private async void PasswordInput_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            await SubmitAsync();
        }
    }

    private async Task SubmitAsync()
    {
        if (DataContext is not LoginViewModel viewModel)
        {
            PasswordInput.Clear();
            return;
        }

        SyncPasswordState();
        var password = PasswordInput.Password;
        try
        {
            var succeeded = await viewModel.SubmitAsync(password);
            if (succeeded)
            {
                PasswordInput.Clear();
            }
        }
        finally
        {
            password = string.Empty;
        }
    }
}
