using System.Windows;
using System.Windows.Controls;
using DsControl.Desktop.ViewModels;

namespace DsControl.Desktop.Views;

public partial class DeviceConfigurationView : UserControl
{
    public DeviceConfigurationView() => InitializeComponent();

    private async void Save_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is not DeviceConfigurationViewModel viewModel)
        {
            DevicePasswordInput.Clear();
            return;
        }

        var password = DevicePasswordInput.Password;
        try
        {
            var succeeded = await viewModel.SaveAsync(password);
            if (succeeded)
            {
                DevicePasswordInput.Clear();
            }
        }
        finally
        {
            password = string.Empty;
        }
    }
}
