using CommunityToolkit.Mvvm.ComponentModel;
using InvEntry.Contracts.Gst;
using InvEntry.Services;
using System;
using System.Collections.ObjectModel;
using System.Threading.Tasks;

namespace InvEntry.ViewModels;

/// <summary>
/// Popup content: HSN / item lines of one GSTR-1 document (read-only).
/// Opened from the documents grid by double-click or the "HSN / Items" button.
/// </summary>
public partial class Gstr1DocumentLinesViewModel : ObservableObject
{
    private readonly IGstr1ReportService _gstr1ReportService;

    public Gstr1DocumentLinesViewModel(IGstr1ReportService gstr1ReportService)
    {
        _gstr1ReportService = gstr1ReportService;
    }

    [ObservableProperty]
    private Gstr1DocumentResponse? _document;

    [ObservableProperty]
    private ObservableCollection<Gstr1DocumentLineResponse> _lines = new();

    [ObservableProperty]
    private bool _isLoading;

    [ObservableProperty]
    private string? _errorMessage;

    public async Task InitializeAsync(
        Gstr1DocumentResponse document,
        string supplierGstin,
        string returnPeriod)
    {
        ArgumentNullException.ThrowIfNull(document);

        Document = document;
        Lines.Clear();
        ErrorMessage = null;

        try
        {
            IsLoading = true;

            var lines = await _gstr1ReportService.GetDocumentLinesAsync(
                document.Gkey,
                supplierGstin,
                returnPeriod);

            Lines = new ObservableCollection<Gstr1DocumentLineResponse>(lines ?? []);
        }
        catch (Exception ex)
        {
            ErrorMessage = $"Unable to load lines: {ex.Message}";
        }
        finally
        {
            IsLoading = false;
        }
    }
}
