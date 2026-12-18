namespace QuantityTracker.Infrastructure;

/// <summary>
/// Writable per-user locations. Nothing mutable is ever stored next to the executable (Program Files).
/// Default root: %LOCALAPPDATA%\QuantityTracker. Override with --data-dir or QUANTITYTRACKER_DATA_DIR
/// (e.g. a folder under %ProgramData% for a shared shop-floor PC).
/// </summary>
public sealed class AppPaths
{
    public required string Root { get; init; }
    public required string DataDir { get; init; }
    public required string LogDir { get; init; }
    public required string BackupDir { get; init; }
    public required string ExportDir { get; init; }
    public required string DatabasePath { get; init; }
    public string PendingRestorePath => DatabasePath + ".pending-restore";

    public static AppPaths Create(string? rootOverride, bool simulation)
    {
        var root = rootOverride
                   ?? Environment.GetEnvironmentVariable("QUANTITYTRACKER_DATA_DIR")
                   ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "QuantityTracker");
        var p = new AppPaths
        {
            Root = root,
            DataDir = Path.Combine(root, "Data"),
            LogDir = Path.Combine(root, "Logs"),
            BackupDir = Path.Combine(root, "Backups"),
            ExportDir = Path.Combine(root, "Exports"),
            DatabasePath = Path.Combine(root, "Data", simulation ? "quantitytracker.simulation.db" : "quantitytracker.db"),
        };
        foreach (var d in new[] { p.DataDir, p.LogDir, p.BackupDir, p.ExportDir }) Directory.CreateDirectory(d);
        return p;
    }
}
