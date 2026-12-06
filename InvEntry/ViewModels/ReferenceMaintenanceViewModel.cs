using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using InvEntry.Models;
using InvEntry.Services;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;

namespace InvEntry.ViewModels;

/// <summary>One ref_name in the left list, with how many rows it has.</summary>
public sealed class ReferenceGroup
{
    public ReferenceGroup(string refName, int count)
    {
        RefName = refName;
        Count = count;
    }

    public string RefName { get; }

    public int Count { get; }

    public string Display => $"{RefName}  ({Count})";
}

/// <summary>
/// MTBL_REFERENCES maintenance. Left: reference names. Right: the rows of the selected name.
/// Create and edit are done in <see cref="ReferenceEditViewModel"/>.
/// </summary>
public partial class ReferenceMaintenanceViewModel : ObservableObject
{
    private readonly IMtblReferencesService _mtblReferencesService;
    private List<MtblReference> _all = [];

    public ReferenceMaintenanceViewModel(IMtblReferencesService mtblReferencesService)
    {
        _mtblReferencesService = mtblReferencesService;
    }

    [ObservableProperty]
    private ObservableCollection<ReferenceGroup> _groups = [];

    [ObservableProperty]
    private ReferenceGroup? _selectedGroup;

    [ObservableProperty]
    private ObservableCollection<MtblReference> _items = [];

    [ObservableProperty]
    private MtblReference? _selectedItem;

    [ObservableProperty]
    private bool _loading;

    [ObservableProperty]
    private string? _error;

    partial void OnSelectedGroupChanged(ReferenceGroup? value) => ApplyFilter();

    [RelayCommand]
    public async Task RefreshAsync()
    {
        Loading = true;
        Error = null;
        var previousName = SelectedGroup?.RefName;
        var previousGkey = SelectedItem?.GKey;
        try
        {
            // System rows (is_system = 1) are program-logic data: they stay hidden from users.
            _all = (await _mtblReferencesService.GetAllReferences())
                .Where(x => !x.IsSystem)
                .ToList();

            Groups = new ObservableCollection<ReferenceGroup>(
                _all.GroupBy(x => x.RefName ?? string.Empty)
                    .OrderBy(g => g.Key)
                    .Select(g => new ReferenceGroup(g.Key, g.Count())));

            // Keep the same name selected after a refresh or an edit.
            SelectedGroup = Groups.FirstOrDefault(g => g.RefName == previousName) ?? Groups.FirstOrDefault();
            ApplyFilter();

            if (previousGkey is not null)
                SelectedItem = Items.FirstOrDefault(x => x.GKey == previousGkey);
        }
        catch (Exception ex)
        {
            Error = $"Unable to load reference data: {ex.Message}";
        }
        finally
        {
            Loading = false;
        }
    }

    private void ApplyFilter()
    {
        var name = SelectedGroup?.RefName;
        var rows = name is null
            ? Enumerable.Empty<MtblReference>()
            : _all.Where(x => (x.RefName ?? string.Empty) == name)
                  .OrderBy(x => x.SortSeq ?? 0)
                  .ThenBy(x => x.RefCode);

        Items = new ObservableCollection<MtblReference>(rows);
        SelectedItem = null;
    }

    /// <summary>Editor for a new row, under the selected reference name.</summary>
    public ReferenceEditViewModel CreateNewEditor() =>
        new(_mtblReferencesService, _all, SelectedGroup?.RefName, original: null);

    /// <summary>Editor for the selected row, or null when no row is selected.</summary>
    public ReferenceEditViewModel? CreateEditEditor() =>
        SelectedItem is null
            ? null
            : new ReferenceEditViewModel(_mtblReferencesService, _all, SelectedItem.RefName, SelectedItem);
}
