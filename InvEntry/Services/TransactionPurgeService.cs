using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace InvEntry.Services
{
    public interface ITransactionPurgeService
    {
        Task<TransactionPurgeResult> PreviewAsync(DateTime cutoffDate);
        Task<TransactionPurgeTableCount> PurgeTableAsync(DateTime cutoffDate, string tableName, string confirmText);
    }

    public class TransactionPurgeService : ITransactionPurgeService
    {
        private readonly IMijmsApiService _mijmsApiService;

        public TransactionPurgeService(IMijmsApiService mijmsApiService)
        {
            _mijmsApiService = mijmsApiService;
        }

        public Task<TransactionPurgeResult> PreviewAsync(DateTime cutoffDate) =>
            _mijmsApiService.Post<TransactionPurgeRequest, TransactionPurgeResult>(
                "api/TransactionPurge/preview",
                new TransactionPurgeRequest { CutoffDate = cutoffDate.Date });

        public Task<TransactionPurgeTableCount> PurgeTableAsync(DateTime cutoffDate, string tableName, string confirmText) =>
            _mijmsApiService.Post<TransactionPurgeRequest, TransactionPurgeTableCount>(
                "api/TransactionPurge/step",
                new TransactionPurgeRequest
                {
                    CutoffDate = cutoffDate.Date,
                    TableName = tableName,
                    ConfirmText = confirmText
                });
    }

    public class TransactionPurgeRequest
    {
        public DateTime CutoffDate { get; set; }
        public string? TableName { get; set; }
        public string? ConfirmText { get; set; }
    }

    public class TransactionPurgeResult
    {
        public DateTime CutoffDate { get; set; }
        public List<TransactionPurgeTableCount> Tables { get; set; } = new();
        public int TotalRows => Tables.Sum(t => t.RowCount);
    }

    public class TransactionPurgeTableCount
    {
        public string TableName { get; set; } = string.Empty;
        public int RowCount { get; set; }
        public string? Note { get; set; }
    }
}
