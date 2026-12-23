using DsControl.Desktop.Services;

namespace DsControl.Desktop.Tests.Support;

internal sealed class RecordingFileSaveService : IFileSaveService
{
    private readonly List<(string SuggestedFileName, byte[] Bytes)> _writes = [];

    public IReadOnlyList<(string SuggestedFileName, byte[] Bytes)> Writes => _writes;

    public Task<bool> SaveAsync(
        string suggestedFileName,
        byte[] bytes,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _writes.Add((suggestedFileName, bytes.ToArray()));
        return Task.FromResult(true);
    }
}
