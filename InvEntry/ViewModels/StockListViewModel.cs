using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using InvEntry.Models;
using InvEntry.Services;
using System;
using System.Collections.ObjectModel;
using System.Threading.Tasks;

namespace InvEntry.ViewModels
{
    public partial class StockListViewModel : ObservableObject
    {
        public const string ModeYesterday = "Yesterday";
        public const string ModeCurrent = "Current";

        private readonly IDailyStockSummaryService _dailyStockSummaryService;

        [ObservableProperty]
        private DateTime _selectedDate = DateTime.Today;

        [ObservableProperty]
        private string _selectedMode = ModeCurrent;

        [ObservableProperty]
        private ObservableCollection<StockListRow> _rows = new();

        [ObservableProperty]
        private bool _isBlocked;

        [ObservableProperty]
        private string _statusMessage = string.Empty;

        [ObservableProperty]
        private decimal _totalClosingNet;

        [ObservableProperty]
        private int _totalClosingQty;

        // Print is only allowed when the list is complete (no missing or mismatched data).
        public bool CanPrint => !IsBlocked && Rows.Count > 0;

        public ObservableCollection<string> ModeList { get; } = new()
        {
            ModeCurrent,
            ModeYesterday
        };

        public StockListViewModel(IDailyStockSummaryService dailyStockSummaryService)
        {
            _dailyStockSummaryService = dailyStockSummaryService;
        }

        partial void OnSelectedDateChanged(DateTime value) => _ = LoadAsync();

        partial void OnSelectedModeChanged(string value) => _ = LoadAsync();

        [RelayCommand]
        public async Task LoadAsync()
        {
            try
            {
                var response = await _dailyStockSummaryService.GetStockList(
                    new StockListRequest
                    {
                        Date = SelectedDate.Date,
                        Mode = SelectedMode
                    });

                Rows = new ObservableCollection<StockListRow>(response.Rows);
                IsBlocked = response.IsBlocked;
                TotalClosingNet = response.TotalClosingNet;
                TotalClosingQty = response.TotalClosingQty;
                StatusMessage = response.IsBlocked
                    ? response.Message ?? "Stock list is not available for this date."
                    : string.Empty;
                OnPropertyChanged(nameof(CanPrint));
            }
            catch (Exception ex)
            {
                Rows = new ObservableCollection<StockListRow>();
                IsBlocked = true;
                StatusMessage = $"Error loading stock list: {ex.Message}";
                OnPropertyChanged(nameof(CanPrint));
            }
        }
    }
}
