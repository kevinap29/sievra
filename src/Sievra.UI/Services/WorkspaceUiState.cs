namespace Sievra.UI.Services;

public sealed class WorkspaceUiState
{
    public string? PendingExplorerPath { get; private set; }
    public Guid? SelectedIgnorePairId { get; set; }
    public string CurrentDriveSummary { get; private set; } = "Scanning drives...";

    public event Action<string>? ExplorerPathRequested;
    public event Action<string?>? OpenAddSyncFolderRequested;
    public event Action? OpenAddDestinationRequested;
    public event Action? OpenAboutRequested;
    public event Action? DataMutated;
    public event Action? DriveSummaryChanged;

    public void RequestExplorerPath(string path)
    {
        PendingExplorerPath = path;
        ExplorerPathRequested?.Invoke(path);
    }

    public string? ConsumePendingExplorerPath()
    {
        var path = PendingExplorerPath;
        PendingExplorerPath = null;
        return path;
    }

    public void RequestOpenAddSyncFolder(string? prefillLocalPath = null)
        => OpenAddSyncFolderRequested?.Invoke(prefillLocalPath);

    public void RequestOpenAddDestination()
        => OpenAddDestinationRequested?.Invoke();

    public void RequestOpenAbout()
        => OpenAboutRequested?.Invoke();

    public void NotifyDataMutated()
        => DataMutated?.Invoke();

    public void SetDriveSummary(string summary)
    {
        if (string.Equals(CurrentDriveSummary, summary, StringComparison.Ordinal))
        {
            return;
        }

        CurrentDriveSummary = summary;
        DriveSummaryChanged?.Invoke();
    }
}
