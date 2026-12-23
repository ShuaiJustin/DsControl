namespace DsControl.Infrastructure.Persistence;

public sealed record ServicePaths
{
    private ServicePaths(string databasePath)
    {
        DatabasePath = databasePath;
        DatabaseDirectory = Path.GetDirectoryName(databasePath)!;
    }

    public string DatabasePath { get; }

    public string RestoreMarkerPath => DatabasePath + ".restore-pending";

    public string DatabaseDirectory { get; }

    public static string DefaultDatabasePath =>
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "DsControl",
            "data",
            "dscontrol.db");

    public static ServicePaths CreateDefault() => Create(DefaultDatabasePath);

    public static ServicePaths Create(string databasePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
        var normalizedPath = Path.GetFullPath(databasePath);
        var parentDirectory = Path.GetDirectoryName(normalizedPath);
        if (string.IsNullOrEmpty(parentDirectory) || string.IsNullOrEmpty(Path.GetFileName(normalizedPath)))
        {
            throw new ArgumentException("Database path must include a parent directory and file name.", nameof(databasePath));
        }

        Directory.CreateDirectory(parentDirectory);
        return new ServicePaths(normalizedPath);
    }
}
