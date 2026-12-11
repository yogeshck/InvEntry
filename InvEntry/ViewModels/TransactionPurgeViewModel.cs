using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using InvEntry.Services;
using System;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Media;

namespace InvEntry.ViewModels;

/// <summary>One table in the purge list, with its live status.</summary>
public partial class TransactionPurgeStepItem : ObservableObject
{
    public TransactionPurgeStepItem(string tableName, int rowsToDelete, string? note)
    {
        TableName = tableName;
        RowsToDelete = rowsToDelete;
        Note = note;
    }

    public string TableName { get; }
    public int RowsToDelete { get; }

    /// <summary>Set when preview could not count this table; the live run checks it in order.</summary>
    public string? Note { get; }

    [ObservableProperty]
    private int _rowsDeleted;

    [ObservableProperty]
    private string _statusText = "Waiting";

    [ObservableProperty]
    private Brush _statusBrush = Brushes.Gray;

    public void SetProcessing()
    {
        StatusText = "Processing...";
        StatusBrush = Brushes.DarkOrange;
    }

    public void SetDone(int deleted)
    {
        RowsDeleted = deleted;
        StatusText = "✔ Done";
        StatusBrush = Brushes.ForestGreen;
    }

    public void SetFailed()
    {
        StatusText = "✖ Failed";
        StatusBrush = Brushes.Firebrick;
    }
}

/// <summary>
/// Deletes transaction records dated before a cutoff date, one table at a time.
/// Flow: Preview (counts) -> backup -> for each table in order: delete and commit, then tick.
/// </summary>
public partial class TransactionPurgeViewModel : ObservableObject
{
    private const string ConfirmWord = "DELETE";

    private readonly ITransactionPurgeService _purgeService;
    private readonly IDatabaseBackupService _databaseBackupService;

    public TransactionPurgeViewModel(ITransactionPurgeService purgeService,
                                     IDatabaseBackupService databaseBackupService)
    {
        _purgeService = purgeService;
        _databaseBackupService = databaseBackupService;
    }

    [ObservableProperty]
    private DateTime _cutoffDate = new(DateTime.Today.Year, 4, 1);

    [ObservableProperty]
    private ObservableCollection<TransactionPurgeStepItem> _steps = [];

    [ObservableProperty]
    private string _confirmText = string.Empty;

    [ObservableProperty]
    private bool _previewed;

    [ObservableProperty]
    private bool _busy;

    [ObservableProperty]
    private string? _message;

    [ObservableProperty]
    private string? _error;

    public bool CanPurge => Previewed && !Busy && string.Equals(ConfirmText.Trim(), ConfirmWord, StringComparison.Ordinal);

    partial void OnConfirmTextChanged(string value) => OnPropertyChanged(nameof(CanPurge));
    partial void OnPreviewedChanged(bool value) => OnPropertyChanged(nameof(CanPurge));
    partial void OnBusyChanged(bool value) => OnPropertyChanged(nameof(CanPurge));

    [RelayCommand]
    private async Task PreviewAsync()
    {
        if (Busy) return;
        Busy = true;
        Error = null;
        Message = null;
        Previewed = false;
        try
        {
            var result = await _purgeService.PreviewAsync(CutoffDate);
            Steps = new ObservableCollection<TransactionPurgeStepItem>(
                result.Tables.Select(t => new TransactionPurgeStepItem(t.TableName, t.RowCount, t.Note)));
            Previewed = true;
            var notes = Steps.Count(s => s.Note is not null);
            Message = $"{result.TotalRows} rows would be deleted (before {CutoffDate:dd-MMM-yyyy})."
                    + (notes > 0 ? $" {notes} table(s) could not be counted in preview; they are checked in order when deleting." : string.Empty);
        }
        catch (Exception ex)
        {
            Error = $"Preview failed: {ex.Message}";
        }
        finally
        {
            Busy = false;
        }
    }

    [RelayCommand]
    private async Task PurgeAsync()
    {
        if (!CanPurge) return;
        Busy = true;
        Error = null;
        Message = null;
        try
        {
            // Backup first: stop if the backup fails.
            var backup = await _databaseBackupService.CreateBackupAsync();
            Message = $"Backup created: {backup.FilePath}. Deleting...";

            var confirm = ConfirmText.Trim();
            var deletedTotal = 0;
            foreach (var step in Steps)
            {
                step.SetProcessing();
                try
                {
                    var result = await _purgeService.PurgeTableAsync(CutoffDate, step.TableName, confirm);
                    step.SetDone(result.RowCount);
                    deletedTotal += result.RowCount;
                }
                catch (Exception ex)
                {
                    step.SetFailed();
                    Error = $"Stopped at {step.TableName}: {ex.Message}. Earlier tables stay deleted; fix the cause and run again.";
                    return;
                }
            }

            Message = $"Deleted {deletedTotal} rows before {CutoffDate:dd-MMM-yyyy}. Backup: {backup.FilePath}";
            Previewed = false;
            ConfirmText = string.Empty;
        }
        catch (Exception ex)
        {
            Error = $"Backup failed, nothing deleted: {ex.Message}";
        }
        finally
        {
            Busy = false;
        }
    }

    partial void OnCutoffDateChanged(DateTime value)
    {
        // A new date needs a new preview before any purge.
        Previewed = false;
        ConfirmText = string.Empty;
        Steps = [];
        Message = null;
        Error = null;
    }
}
