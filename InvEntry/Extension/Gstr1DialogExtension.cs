using DevExpress.Mvvm;
using InvEntry.Contracts.Gst;
using InvEntry.ViewModels;
using InvEntry.Views;
using System;
using System.Threading.Tasks;
using System.Windows;

namespace InvEntry.Extension;

public static class Gstr1DialogExtension
{
    /// <summary>
    /// Opens the line correction popup for a validation issue.
    /// Returns true when the correction was saved.
    /// </summary>
    public static async Task<bool> CorrectGstr1LineAsync(
        this IDialogService dialogService,
        Gstr1ValidationIssueResponse issue,
        string supplierGstin,
        string returnPeriod)
    {
        ArgumentNullException.ThrowIfNull(dialogService);
        ArgumentNullException.ThrowIfNull(issue);

        var dialogVM =
            DISource.Resolve<Gstr1LineCorrectionViewModel>()
            ?? throw new InvalidOperationException(
                "Gstr1LineCorrectionViewModel could not be resolved from DI.");

        await dialogVM.InitializeAsync(issue, supplierGstin, returnPeriod);

        dialogService.ShowDialog(
            null,
            $"Correct GSTR-1 Line — {issue.DocumentNbr} / Line {issue.LineNbr}",
            nameof(Gstr1LineCorrectionView),
            dialogVM);

        return dialogVM.WasSaved;
    }

    /// <summary>
    /// Opens the read-only HSN / item details popup for one GSTR-1 document.
    /// </summary>
    public static async Task ShowGstr1DocumentLinesAsync(
        this IDialogService dialogService,
        Gstr1DocumentResponse document,
        string supplierGstin,
        string returnPeriod)
    {
        ArgumentNullException.ThrowIfNull(dialogService);
        ArgumentNullException.ThrowIfNull(document);

        var dialogVM =
            DISource.Resolve<Gstr1DocumentLinesViewModel>()
            ?? throw new InvalidOperationException(
                "Gstr1DocumentLinesViewModel could not be resolved from DI.");

        await dialogVM.InitializeAsync(document, supplierGstin, returnPeriod);

        var closeCommand = new UICommand
        {
            Caption = "Close",
            Id = MessageBoxResult.Cancel,
            IsCancel = true,
            IsDefault = true
        };

        dialogService.ShowDialog(
            new[] { closeCommand },
            $"Invoice {document.DocumentNbr} — HSN / Item Details",
            nameof(Gstr1DocumentLinesView),
            dialogVM);
    }
}
