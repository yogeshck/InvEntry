using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using InvEntry.Models;
using InvEntry.Services;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace InvEntry.ViewModels;

/// <summary>
/// Creates or edits one MTBL_REFERENCES row. Works on the fields only, so the list
/// changes only after the server accepts the save.
/// </summary>
public partial class ReferenceEditViewModel : ObservableObject
{
    private readonly IMtblReferencesService _mtblReferencesService;
    private readonly MtblReference? _original;

    public ReferenceEditViewModel(IMtblReferencesService mtblReferencesService,
                                  IEnumerable<MtblReference> existing,
                                  string? refName,
                                  MtblReference? original)
    {
        _mtblReferencesService = mtblReferencesService;
        _original = original;

        if (original is null)
        {
            RefName = refName;
            IsActive = true;
        }
        else
        {
            RefName = original.RefName;
            RefCode = original.RefCode;
            RefValue = original.RefValue;
            RefDesc = original.RefDesc;
            Module = original.Module;
            SortSeqText = original.SortSeq?.ToString();
            IsActive = original.IsActive;
        }
    }

    /// <summary>Raised after a successful save, so the window can close.</summary>
    public event EventHandler? SaveCompleted;

    public bool IsNew => _original is null;

    public string Title => IsNew ? "New Reference Row" : "Edit Reference Row";

    [ObservableProperty]
    private string? _refName;

    [ObservableProperty]
    private string? _refCode;

    [ObservableProperty]
    private string? _refValue;

    [ObservableProperty]
    private string? _refDesc;

    [ObservableProperty]
    private string? _module;

    [ObservableProperty]
    private string? _sortSeqText;

    [ObservableProperty]
    private bool _isActive;

    [ObservableProperty]
    private string? _error;

    [ObservableProperty]
    private bool _saving;

    [RelayCommand]
    private async Task SaveAsync()
    {
        Error = Validate();
        if (Error is not null)
            return;

        var model = new MtblReference
        {
            GKey = _original?.GKey ?? 0,
            RefName = RefName!.Trim(),
            RefCode = RefCode!.Trim(),
            RefValue = RefValue!.Trim(),
            RefDesc = Blank(RefDesc),
            Module = Blank(Module),
            SortSeq = ParseSortSeq(),
            IsActive = IsActive
        };

        Saving = true;
        try
        {
            if (IsNew)
                await _mtblReferencesService.CreatReference(model);
            else
                await _mtblReferencesService.UpdateReference(model);

            SaveCompleted?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            Error = $"Unable to save the reference row: {ex.Message}";
        }
        finally
        {
            Saving = false;
        }
    }

    private string? Validate()
    {
        if (string.IsNullOrWhiteSpace(RefName))
            return "Reference name is required.";
        if (string.IsNullOrWhiteSpace(RefCode))
            return "Reference code is required.";
        if (string.IsNullOrWhiteSpace(RefValue))
            return "Reference value is required.";
        if (!string.IsNullOrWhiteSpace(SortSeqText) && ParseSortSeq() is null)
            return "Sort sequence must be a whole number between 0 and 32767.";
        return null;
    }

    private short? ParseSortSeq()
    {
        if (string.IsNullOrWhiteSpace(SortSeqText))
            return null;
        return short.TryParse(SortSeqText.Trim(), out var value) ? value : null;
    }

    private static string? Blank(string? text) =>
        string.IsNullOrWhiteSpace(text) ? null : text.Trim();
}
