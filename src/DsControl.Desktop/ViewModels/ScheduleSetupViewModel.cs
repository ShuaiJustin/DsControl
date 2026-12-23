using CommunityToolkit.Mvvm.Input;

namespace DsControl.Desktop.ViewModels;

public sealed class ScheduleSetupViewModel
{
    public ScheduleSetupViewModel(Action configureDevice)
    {
        ArgumentNullException.ThrowIfNull(configureDevice);
        ConfigureDeviceCommand = new RelayCommand(configureDevice);
    }

    public IRelayCommand ConfigureDeviceCommand { get; }
}
