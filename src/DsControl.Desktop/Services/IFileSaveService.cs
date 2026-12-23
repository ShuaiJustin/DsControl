using System.IO;
using Microsoft.Win32;

namespace DsControl.Desktop.Services;

public interface IFileSaveService
{
    Task<bool> SaveAsync(
        string suggestedFileName,
        byte[] bytes,
        CancellationToken cancellationToken);
}

public sealed class WpfFileSaveService : IFileSaveService
{
    public async Task<bool> SaveAsync(
        string suggestedFileName,
        byte[] bytes,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(suggestedFileName);
        ArgumentNullException.ThrowIfNull(bytes);
        cancellationToken.ThrowIfCancellationRequested();

        var dialog = new SaveFileDialog
        {
            FileName = suggestedFileName,
            DefaultExt = ".csv",
            AddExtension = true,
            Filter = "CSV 文件 (*.csv)|*.csv|所有文件 (*.*)|*.*",
            OverwritePrompt = true,
        };
        if (dialog.ShowDialog() != true)
        {
            return false;
        }

        await File.WriteAllBytesAsync(dialog.FileName, bytes, cancellationToken);
        return true;
    }
}
