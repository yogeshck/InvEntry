using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Input;
using InvEntry.Services;
using System;
using System.Threading.Tasks;

namespace InvEntry.ViewModels;

/// <summary>Daily Activity > Database Backup. Runs a full backup on the server.</summary>
public partial class DatabaseBackupViewModel : ObservableObject
{
    private readonly IDatabaseBackupService _databaseBackupService;

    public DatabaseBackupViewModel(IDatabaseBackupService databaseBackupService)
    {
        _databaseBackupService = databaseBackupService;
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowStatus))]
    private bool _backingUp;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasMessage))]
    private string? _message;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasError))]
    private string? _error;

    // Used by the view to show or hide each status box.
    public bool ShowStatus => BackingUp;

    public bool HasMessage => Message is not null;

    public bool HasError => Error is not null;

    [RelayCommand]
    private async Task BackupAsync()
    {
        if (BackingUp)
            return;

        BackingUp = true;
        Message = null;
        Error = null;
        try
        {
            var result = await _databaseBackupService.CreateBackupAsync();
            Message = $"Backup created: {result.FilePath}";
        }
        catch (Exception ex)
        {
            Error = $"Backup failed: {ex.Message}";
        }
        finally
        {
            BackingUp = false;
        }
    }
}
