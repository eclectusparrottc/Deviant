using System.Windows;
using System.Windows.Controls;
using Deviant.Assets;
using Deviant.Browser;
using Deviant.Core;

namespace Deviant.Desktop;

public partial class CharactersView
{
    public void SetExportDetails(string details)
    {
        if (!string.IsNullOrWhiteSpace(details)) Advanced.AppendText("\nExport notices:\n" + details);
    }
    private readonly HashSet<Task> exportTasks = [];
    private Func<AssetDescriptor, CharacterModelBindingResult, CharacterMeshLodBinding,
        CancellationToken, Task>? exportProvider;
    private CancellationTokenSource? exportCancellation;
    private long exportGeneration;
    private int exportDrainDepth;
    private WorkflowDiagnosticOperation? exportLog;
    private System.Windows.Threading.DispatcherTimer? exportTimer;
    private System.Diagnostics.Stopwatch? exportClock;
    private string exportStage = "";
    private double exportPercent;
    private string? exportSavedPath;
    private bool exportMessagePinned;

    public const string ChoosingFileStage = "Choose where to save";
    public bool IsExporting => exportCancellation is not null;

    /// <summary>Reports a stage of the running export. Safe to call from a worker thread.</summary>
    public void ReportExportStage(double percent, string stage)
    {
        if (!Dispatcher.CheckAccess()) { _ = Dispatcher.BeginInvoke(() => ReportExportStage(percent, stage)); return; }
        if (exportCancellation is null) return;
        exportPercent = Math.Clamp(percent, 0, 100); exportStage = stage;
        exportLog?.Progress(stage, (long)exportPercent, 100, "percent");
        ShowExportProgress();
    }

    /// <summary>Records that the file exists, so a later selection change cannot report the export as cancelled.</summary>
    public void ReportExportSaved(string path) => exportSavedPath = path;

    private void ShowExportProgress()
    {
        if (exportCancellation is null || ExportStatus is null) return;
        ExportProgress.Visibility = Visibility.Visible; ExportProgress.Value = exportPercent;
        var elapsed = exportClock?.Elapsed ?? TimeSpan.Zero;
        ExportStatus.Text = $"{exportPercent:0}% · {exportStage} · {(int)elapsed.TotalMinutes}:{elapsed.Seconds:00}";
    }

    private void FinishExport(string message, Exception? error = null, bool completed = false)
    {
        exportTimer?.Stop(); exportTimer = null; exportClock?.Stop();
        if (ExportProgress is not null) ExportProgress.Visibility = Visibility.Collapsed;
        if (ExportStatus is not null) ExportStatus.Text = message;
        exportMessagePinned = true;
        var log = exportLog; exportLog = null;
        if (log is null) return;
        if (error is not null) log.Fail(error, error is ArchiveException archive ? archive.Code : null);
        else { log.Progress(completed ? "Saved" : message); if (completed) log.Complete(); }
        log.Dispose();
    }

    /// <summary>Exports only the currently selected, uniquely resolved model detail level.</summary>
    public Func<AssetDescriptor, CharacterModelBindingResult, CharacterMeshLodBinding,
        CancellationToken, Task>? ExportProvider
    {
        get => exportProvider;
        set
        {
            if (ReferenceEquals(exportProvider, value)) return;
            CancelExport("the workspace changed");
            exportProvider = value;
            RefreshExportAvailability();
        }
    }

    public void RefreshExportAvailability()
    {
        if (ExportFbxButton is null) return;
        var eligible = exportProvider is not null && SelectedDescriptor is { } descriptor &&
            modelBinding is { Diagnostic: null } binding && binding.SelectedIdentity == descriptor.Identity &&
            binding.Revision == descriptor.Revision && binding.Revision == sourceRevision &&
            binding.CatalogContainerResolution.Status == ReferenceStatus.Unique &&
            SelectedModelLod is { Selection: not null, Diagnostic: null,
                MeshDataIdentity: not null, MeshDataResolution.Status: ReferenceStatus.Unique };
        ExportFbxButton.Visibility = eligible ? Visibility.Visible : Visibility.Collapsed;
        ExportFbxButton.IsEnabled = eligible && exportCancellation is null && Volatile.Read(ref exportDrainDepth) == 0;
        if (CancelExportButton is not null)
        {
            CancelExportButton.Visibility = exportCancellation is null ? Visibility.Collapsed : Visibility.Visible;
            CancelExportButton.IsEnabled = exportCancellation is { IsCancellationRequested: false };
        }
        if (ResultsPaging is null) return; // Controls below are still being created.
        // A stray click must not replace the model that is being written.
        var idle = exportCancellation is null;
        Entries.IsEnabled = CharacterVariants.IsEnabled = ModelContexts.IsEnabled = BrowserMode.IsEnabled =
            BrowserSort.IsEnabled = Search.IsEnabled = IndexMoreButton.IsEnabled = ResultsPaging.IsEnabled = idle;
        ModelChoicesPanel.IsEnabled = idle;
    }

    /// <summary>Stops the current request and says why. The message stays until the next export.</summary>
    public void CancelExport(string reason = "the selected model changed")
    {
        ++exportGeneration;
        var cancellation = exportCancellation;
        exportCancellation = null;
        cancellation?.Cancel();
        if (cancellation is not null) FinishExport(exportSavedPath is { } saved ? "Export complete.\n" + saved :
            $"Export stopped because {reason}. No file was saved.", completed: exportSavedPath is not null);
        else if (!exportMessagePinned && ExportStatus is not null) ExportStatus.Text = "";
        RefreshExportAvailability();
    }

    public async Task DrainExportAsync()
    {
        Interlocked.Increment(ref exportDrainDepth);
        try
        {
            CancelExport("you left this page or closed the program");
            while (exportTasks.Count > 0)
            {
                var pending = exportTasks.ToArray();
                await Task.WhenAll(pending);
                foreach (var task in pending) exportTasks.Remove(task);
            }
        }
        finally { Interlocked.Decrement(ref exportDrainDepth); RefreshExportAvailability(); }
    }

    private void ExportFbxClicked(object sender, RoutedEventArgs e) => StartExport();

    private void CancelExportClicked(object sender, RoutedEventArgs e)
    {
        if (exportCancellation is not { IsCancellationRequested: false } request) return;
        request.Cancel();
        if (ExportStatus is not null) ExportStatus.Text = "Cancelling…";
        RefreshExportAvailability();
    }

    private void StartExport()
    {
        if (Volatile.Read(ref exportDrainDepth) != 0 || exportCancellation is not null) return;
        if (!CanExportSelection(out var descriptor, out var binding, out var lod) || exportProvider is not { } provider)
        {
            RefreshExportAvailability();
            return;
        }

        CancelExport("another export started");
        var version = ++exportGeneration;
        var request = new CancellationTokenSource();
        exportCancellation = request;
        exportSavedPath = null; exportMessagePinned = false;
        exportLog = WorkflowDiagnostics.Begin("Characters.Export", descriptor.Identity.Key);
        exportClock = System.Diagnostics.Stopwatch.StartNew();
        exportTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        exportTimer.Tick += (_, _) => ShowExportProgress();
        exportTimer.Start();
        ReportExportStage(0, "Starting");
        RefreshExportAvailability();
        var task = ExportSelectionAsync(version, descriptor, binding, lod, provider, request);
        exportTasks.Add(task);
        _ = ObserveExportTaskAsync(task);
    }

    private async Task ObserveExportTaskAsync(Task task)
    {
        try { await task; }
        finally { exportTasks.Remove(task); }
    }

    private async Task ExportSelectionAsync(long version, AssetDescriptor descriptor,
        CharacterModelBindingResult binding, CharacterMeshLodBinding lod,
        Func<AssetDescriptor, CharacterModelBindingResult, CharacterMeshLodBinding, CancellationToken, Task> provider,
        CancellationTokenSource request)
    {
        try
        {
            await provider(descriptor, binding, lod, request.Token);
            if (!ReferenceEquals(exportCancellation, request)) return;
            FinishExport("Export complete." + (exportSavedPath is { } saved ? "\n" + saved : ""), completed: true);
        }
        catch (OperationCanceledException)
        {
            // CancelExport already reported the reason when it released this request.
            if (!ReferenceEquals(exportCancellation, request)) return;
            FinishExport(exportSavedPath is { } saved ? "Export complete.\n" + saved :
                request.IsCancellationRequested ? "Export cancelled. No file was saved." :
                exportStage == ChoosingFileStage ? "No location was chosen. No file was saved." :
                "Export stopped because the model list or preview was refreshed. No file was saved. Preview the model and try again.",
                completed: exportSavedPath is not null);
        }
        catch (Exception error)
        {
            if (!ReferenceEquals(exportCancellation, request))
            { WorkflowDiagnostics.Failure("Characters.Export", error, descriptor.Identity.Key); return; }
            FinishExport((error is ArchiveException { Code: "AssetMemoryLimit" }
                ? "This export exceeds the memory limit." : "Export failed at: " + exportStage) + "\n" + error.Message, error);
            if (Advanced is not null) Advanced.AppendText("\nExport details: " + error);
        }
        finally
        {
            var stillCurrent = ReferenceEquals(exportCancellation, request);
            if (stillCurrent) exportCancellation = null;
            request.Dispose();
            if (stillCurrent) RefreshExportAvailability();
        }
    }

    private bool CanExportSelection(out AssetDescriptor descriptor, out CharacterModelBindingResult binding,
        out CharacterMeshLodBinding lod)
    {
        descriptor = null!; binding = null!; lod = null!;
        if (SelectedDescriptor is not { } selected || modelBinding is not { Diagnostic: null } selectedBinding ||
            SelectedModelLod is not { Selection: not null, Diagnostic: null,
                MeshDataIdentity: not null, MeshDataResolution.Status: ReferenceStatus.Unique } selectedLod ||
            selectedBinding.SelectedIdentity != selected.Identity || selectedBinding.Revision != selected.Revision ||
            selectedBinding.Revision != sourceRevision || selectedBinding.CatalogContainerResolution.Status != ReferenceStatus.Unique)
            return false;
        descriptor = selected;
        binding = selectedBinding;
        lod = selectedLod;
        return true;
    }
}
