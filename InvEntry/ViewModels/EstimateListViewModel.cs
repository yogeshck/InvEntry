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

public class EstimateListViewModel
    : BaseListViewModel<EstimateHeader>
{
    private readonly IEstimateService _estimateService;

    private readonly IDialogService
        _reportDialogService;

    private readonly IReportFactoryService _reportFactoryService;


    public EstimateListViewModel(
        IEstimateService estimateService,

        [FromKeyedServices("ReportDialogService")]
        IDialogService reportDialogService,

        IReportFactoryService reportFactoryService)

        : base(
            EstimateListDefinition.Create())
    {
        _estimateService =
            estimateService;

        _reportDialogService =
            reportDialogService;

        _reportFactoryService =
            reportFactoryService;
    }


    protected override async Task<IEnumerable<EstimateHeader>>
        LoadItemsAsync(
            ListSearchOption search)
    {
        var option =
            new DateSearchOption
            {
                From = search.From,
                To = search.To
            };


        var result =
            await _estimateService.GetAll(
                option);


        return result ??
               Enumerable.Empty<EstimateHeader>();
    }


    protected override void PrintItem(
        EstimateHeader item)
    {
        if (string.IsNullOrWhiteSpace(
                item.EstNbr))
        {
            return;
        }


        // Reprints ask which copy is needed; both are marked DUPLICATE.
        var copies = InvEntry.Views.Invoice.CopyChoiceWindow.ChooseCopies(
            System.Windows.Application.Current.MainWindow, "Reprint Estimate Copy");

        if (copies is null)
            return;

        foreach (var copy in copies)
        {
            _reportDialogService.PrintPreview(
                _reportFactoryService.CreateEstimateReport(item.EstNbr, item.GKey, null, copy, isReprint: true));
        }
    }
}