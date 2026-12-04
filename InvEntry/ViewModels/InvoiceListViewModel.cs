using DevExpress.Mvvm;
using InvEntry.Extension;
using InvEntry.Models;
using InvEntry.Models.UI;
using InvEntry.Reports;
using InvEntry.Services;
using InvEntry.Utils.Options;
using Microsoft.Extensions.DependencyInjection;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace InvEntry.ViewModels;

public class InvoiceListViewModel
    : BaseListViewModel<InvoiceHeader>
{
    private readonly IInvoiceService _invoiceService;

    private readonly IDialogService
        _reportDialogService;

    private readonly IReportFactoryService _reportFactoryService;


    public InvoiceListViewModel(
        IInvoiceService invoiceService,

        [FromKeyedServices("ReportDialogService")]
        IDialogService reportDialogService,

        IReportFactoryService reportFactoryService)

        : base(
            InvoiceListDefinition.Create())
    {
        _invoiceService =
            invoiceService;

        _reportDialogService =
            reportDialogService;

        _reportFactoryService =
            reportFactoryService;
    }


    protected override async Task<IEnumerable<InvoiceHeader>>
        LoadItemsAsync(
            ListSearchOption search)
    {
        var option =
            new DateSearchOption
            {
                From = search.From,
                To = search.To,

                Filter1 =
                    string.IsNullOrWhiteSpace(
                        search.FilterValue)
                        ? null
                        : search.FilterValue.Trim()
            };


        var result =
            await _invoiceService.GetAll(
                option);


        return result ??
               Enumerable.Empty<InvoiceHeader>();
    }


    protected override void PrintItem(
        InvoiceHeader item)
    {
        if (string.IsNullOrWhiteSpace(
                item.InvNbr))
        {
            return;
        }


        // Reprints ask which copy is needed; both are marked DUPLICATE.
        var choice = Views.Invoice.CopyChoiceWindow.Choose(
            System.Windows.Application.Current.MainWindow);

        if (choice is null)
            return;

        var copies = choice switch
        {
            Views.Invoice.CopyChoice.Customer => new[] { InvoiceCopy.Customer },
            Views.Invoice.CopyChoice.Shop => new[] { InvoiceCopy.Shop },
            _ => new[] { InvoiceCopy.Customer, InvoiceCopy.Shop }
        };

        foreach (var copy in copies)
        {
            _reportDialogService.PrintPreview(
                _reportFactoryService.CreateInvoiceReport(item.InvNbr, copy, isReprint: true));
        }
    }
}