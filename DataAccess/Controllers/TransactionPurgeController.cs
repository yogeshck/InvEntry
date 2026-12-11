using System.Data;
using System.Data.Common;
using DataAccess.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace DataAccess.Controllers
{
    /// <summary>
    /// Deletes transaction records dated before a cutoff date, one table per call, via dbo.usp_PurgeTransactionsBefore.
    ///   POST api/TransactionPurge/preview -> the ordered step list with counts; nothing is deleted
    ///   POST api/TransactionPurge/step    -> deletes one table's rows and commits; requires ConfirmText = "DELETE"
    /// The client calls the steps in the order returned by preview.
    /// </summary>
    [Route("api/[controller]")]
    [ApiController]
    public class TransactionPurgeController : ControllerBase
    {
        private const string ConfirmWord = "DELETE";

        /// <summary>Delete order: children before parents. Must match the procedure's table list.</summary>
        public static readonly string[] Steps =
        {
            "SCHEME_INSTALLMENT_ALLOCATION", "SCHEME_INSTALLMENT", "ADVANCE_LEDGER", "ADVANCE_CLOSURE",
            "GST_GSTR1_DOCUMENT_LINE", "GST_GSTR1_DOCUMENT",
            "INVOICE_LINE", "INVOICE_HEADER",
            "ESTIMATE_LINE", "ESTIMATE_HEADER",
            "GRN_LINE", "GRN_LINE_SUMMARY", "GRN_HEADER",
            "CUSTOMER_ORDER_LINES", "CUSTOMER_ORDER",
            "STOCK_ADJUSTMENT_LINE", "STOCK_ADJUSTMENT_HEADER",
            "STOCK_TRANSFER_LINE", "STOCK_TRANSFER_HEADER",
            "PRODUCT_TRANSACTION",
            "INVOICE_AR_RECEIPTS", "OLD_METAL_TRANSACTION", "LEDGERS_TRANSACTIONS", "VOUCHER",
            "FINANCE_SYNC_OUTBOX",
        };

        private readonly MijmsContext _context;

        public TransactionPurgeController(MijmsContext context)
        {
            _context = context;
        }

        // POST api/TransactionPurge/preview
        [HttpPost("preview")]
        public async Task<ActionResult<PurgePreviewResult>> Preview([FromBody] PurgeRequest request)
        {
            if (request.CutoffDate is null)
                return BadRequest("Cutoff date is required.");

            var cutoff = request.CutoffDate.Value.Date;
            var rows = new List<PurgeTableCount>();
            foreach (var step in Steps)
            {
                // Dry run: the step is counted and rolled back. Each step is checked on its own,
                // so a step that depends on an earlier step's deletes can fail here; the live run
                // does those in order, so a failure here is reported as a note, not a stop.
                try
                {
                    rows.Add(await RunStepAsync(cutoff, step, dryRun: true));
                }
                catch (DbException ex)
                {
                    rows.Add(new PurgeTableCount
                    {
                        TableName = step,
                        RowCount = 0,
                        Note = "Not counted in preview: " + ex.Message
                    });
                }
            }
            return Ok(new PurgePreviewResult { CutoffDate = cutoff, Tables = rows });
        }

        // POST api/TransactionPurge/step
        [HttpPost("step")]
        public async Task<ActionResult<PurgeTableCount>> Step([FromBody] PurgeRequest request)
        {
            if (request.CutoffDate is null)
                return BadRequest("Cutoff date is required.");

            if (!string.Equals(request.ConfirmText?.Trim(), ConfirmWord, StringComparison.Ordinal))
                return BadRequest($"Type {ConfirmWord} to confirm the purge.");

            if (string.IsNullOrWhiteSpace(request.TableName) || !Steps.Contains(request.TableName))
                return BadRequest("Unknown table for purge.");

            try
            {
                var row = await RunStepAsync(request.CutoffDate.Value.Date, request.TableName, dryRun: false);
                return Ok(row);
            }
            catch (DbException ex) when (ex.Message.Contains("Purge blocked", StringComparison.Ordinal)
                                      || ex.Message.Contains("unsent FinanceTracker sync", StringComparison.Ordinal))
            {
                return Conflict(ex.Message);
            }
        }

        private async Task<PurgeTableCount> RunStepAsync(DateTime cutoffDate, string tableName, bool dryRun)
        {
            var connection = _context.Database.GetDbConnection();
            var wasClosed = connection.State != ConnectionState.Open;
            if (wasClosed)
                await connection.OpenAsync();

            try
            {
                await using var command = connection.CreateCommand();
                command.CommandText = "EXEC dbo.usp_PurgeTransactionsBefore @CutoffDate, @TableName, @DryRun";
                command.CommandTimeout = 1800;

                command.Parameters.Add(new SqlParameter("@CutoffDate", SqlDbType.Date) { Value = cutoffDate });
                command.Parameters.Add(new SqlParameter("@TableName", SqlDbType.NVarChar, 128) { Value = tableName });
                command.Parameters.Add(new SqlParameter("@DryRun", SqlDbType.Bit) { Value = dryRun });

                await using var reader = await command.ExecuteReaderAsync();
                if (!await reader.ReadAsync())
                    throw new InvalidOperationException($"No result returned for {tableName}.");

                return new PurgeTableCount
                {
                    TableName = reader.GetString(0),
                    RowCount = reader.GetInt32(1)
                };
            }
            finally
            {
                if (wasClosed)
                    await connection.CloseAsync();
            }
        }
    }

    public class PurgeRequest
    {
        public DateTime? CutoffDate { get; set; }

        /// <summary>Required for the step endpoint: the table to purge now.</summary>
        public string? TableName { get; set; }

        /// <summary>Must be "DELETE" for the step endpoint. Ignored by preview.</summary>
        public string? ConfirmText { get; set; }
    }

    public class PurgeTableCount
    {
        public string TableName { get; set; } = string.Empty;
        public int RowCount { get; set; }

        /// <summary>Set when the table could not be counted in preview.</summary>
        public string? Note { get; set; }
    }

    public class PurgePreviewResult
    {
        public DateTime CutoffDate { get; set; }
        public List<PurgeTableCount> Tables { get; set; } = new();
    }
}
