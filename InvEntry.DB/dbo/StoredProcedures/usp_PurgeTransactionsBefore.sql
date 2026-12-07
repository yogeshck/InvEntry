-- =============================================
-- Description: Deletes the rows of ONE transaction table dated before @CutoffDate.
--   The caller runs the steps in the order given by the API (children before parents),
--   one call per table. Each call is its own transaction and is committed on success.
--
--   @DryRun = 1 : runs the delete, counts it, then ROLLBACK. Nothing is changed.
--   @DryRun = 0 : runs the delete and COMMITs. On error the step is rolled back and the error is raised.
--
-- Rules:
--   * Master, configuration and balance tables are NOT touched (ORG_*, PRODUCT, PRODUCT_CATEGORY,
--     PRODUCT_GROUP, PRODUCT_STOCK, PRODUCT_STOCK_TMP, CUSTOMER_ADVANCE_ACCOUNT, LEDGERS_HEADER,
--     MTBL_*, METALS, DAILY_RATE, SCHEME_PLAN, SCHEME_BENEFIT_RULE, SCHEME_ENROLLMENT,
--     FINANCE_CLOSING_FENCE, StockVerifyScan, VOUCHER_TYPES).
--   * Derived report/summary caches are NOT touched (DAILY_STOCK_SUMMARY, REP_DAILY_STOCK_SUMMARY,
--     DAILY_REP_STOCK_MOVEMENT, DAILY_REP_STOCK_SUMRY_MOVEMENT, PRODUCT_TRANSACTION_SUMMARY,
--     PRODUCT_STOCK_SUMMARY).
--   * Foreign keys are enforced. A step that would leave a surviving row pointing at a deleted row
--     fails and is rolled back; earlier steps stay committed.
--   * An invoice or customer order is kept if a surviving row still references it
--     (ADVANCE_LEDGER.INVOICE_GKEY, CUSTOMER_ADVANCE_ACCOUNT.CUSTOMER_ORDER_GKEY).
--   * Every call is blocked if FINANCE_SYNC_OUTBOX has a row not yet SENT with DOCUMENT_DATE before the cutoff.
--
-- Result: one row: TableName, RowsToDelete.
-- =============================================
CREATE PROCEDURE [dbo].[usp_PurgeTransactionsBefore]
    @CutoffDate date,
    @TableName  sysname,
    @DryRun     bit = 1
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    IF @CutoffDate IS NULL
        THROW 50001, 'Cutoff date is required.', 1;

    IF @TableName NOT IN (
        'SCHEME_INSTALLMENT_ALLOCATION', 'SCHEME_INSTALLMENT', 'ADVANCE_LEDGER', 'ADVANCE_CLOSURE',
        'GST_GSTR1_DOCUMENT_LINE', 'GST_GSTR1_DOCUMENT',
        'INVOICE_LINE', 'INVOICE_HEADER',
        'ESTIMATE_LINE', 'ESTIMATE_HEADER',
        'GRN_LINE', 'GRN_LINE_SUMMARY', 'GRN_HEADER',
        'CUSTOMER_ORDER_LINES', 'CUSTOMER_ORDER',
        'STOCK_ADJUSTMENT_LINE', 'STOCK_ADJUSTMENT_HEADER',
        'STOCK_TRANSFER_LINE', 'STOCK_TRANSFER_HEADER',
        'PRODUCT_TRANSACTION',
        'INVOICE_AR_RECEIPTS', 'OLD_METAL_TRANSACTION', 'LEDGERS_TRANSACTIONS', 'VOUCHER',
        'FINANCE_SYNC_OUTBOX')
        THROW 50003, 'Unknown purge step.', 1;

    IF EXISTS (SELECT 1 FROM dbo.FINANCE_SYNC_OUTBOX
               WHERE STATUS <> 'SENT' AND DOCUMENT_DATE < @CutoffDate)
        THROW 50002, 'Purge blocked: unsent FinanceTracker sync rows exist before the cutoff date.', 1;

    DECLARE @Rows int = 0;

    BEGIN TRANSACTION;
    BEGIN TRY
        IF @TableName = 'SCHEME_INSTALLMENT_ALLOCATION'
        BEGIN
            DELETE FROM dbo.SCHEME_INSTALLMENT_ALLOCATION
            WHERE ADVANCE_LEDGER_GKEY IN (SELECT GKEY FROM dbo.ADVANCE_LEDGER WHERE ENTRY_DATE < @CutoffDate);
            SET @Rows = @@ROWCOUNT;
        END
        ELSE IF @TableName = 'SCHEME_INSTALLMENT'
        BEGIN
            DELETE FROM dbo.SCHEME_INSTALLMENT WHERE DUE_DATE < @CutoffDate;
            SET @Rows = @@ROWCOUNT;
        END
        ELSE IF @TableName = 'ADVANCE_LEDGER'
        BEGIN
            DELETE FROM dbo.ADVANCE_LEDGER WHERE ENTRY_DATE < @CutoffDate;
            SET @Rows = @@ROWCOUNT;
        END
        ELSE IF @TableName = 'ADVANCE_CLOSURE'
        BEGIN
            DELETE FROM dbo.ADVANCE_CLOSURE WHERE CLOSURE_DATE < @CutoffDate;
            SET @Rows = @@ROWCOUNT;
        END
        ELSE IF @TableName = 'GST_GSTR1_DOCUMENT_LINE'
        BEGIN
            DELETE FROM dbo.GST_GSTR1_DOCUMENT_LINE
            WHERE GST_DOCUMENT_GKEY IN (SELECT GKEY FROM dbo.GST_GSTR1_DOCUMENT WHERE DOCUMENT_DATE < @CutoffDate);
            SET @Rows = @@ROWCOUNT;
        END
        ELSE IF @TableName = 'GST_GSTR1_DOCUMENT'
        BEGIN
            DELETE FROM dbo.GST_GSTR1_DOCUMENT WHERE DOCUMENT_DATE < @CutoffDate;
            SET @Rows = @@ROWCOUNT;
        END
        ELSE IF @TableName = 'INVOICE_LINE'
        BEGIN
            DELETE FROM dbo.INVOICE_LINE
            WHERE INVOICE_HDR_GKEY IN (
                SELECT h.GKEY FROM dbo.INVOICE_HEADER h
                WHERE h.INV_DATE < @CutoffDate
                  AND NOT EXISTS (SELECT 1 FROM dbo.ADVANCE_LEDGER a
                                  WHERE a.INVOICE_GKEY = h.GKEY AND a.ENTRY_DATE >= @CutoffDate));
            SET @Rows = @@ROWCOUNT;
        END
        ELSE IF @TableName = 'INVOICE_HEADER'
        BEGIN
            DELETE FROM dbo.INVOICE_HEADER
            WHERE INV_DATE < @CutoffDate
              AND NOT EXISTS (SELECT 1 FROM dbo.ADVANCE_LEDGER a
                              WHERE a.INVOICE_GKEY = dbo.INVOICE_HEADER.GKEY AND a.ENTRY_DATE >= @CutoffDate);
            SET @Rows = @@ROWCOUNT;
        END
        ELSE IF @TableName = 'ESTIMATE_LINE'
        BEGIN
            DELETE FROM dbo.ESTIMATE_LINE
            WHERE ESTIMATE_HDR_GKEY IN (SELECT GKEY FROM dbo.ESTIMATE_HEADER WHERE EST_DATE < @CutoffDate);
            SET @Rows = @@ROWCOUNT;
        END
        ELSE IF @TableName = 'ESTIMATE_HEADER'
        BEGIN
            DELETE FROM dbo.ESTIMATE_HEADER WHERE EST_DATE < @CutoffDate;
            SET @Rows = @@ROWCOUNT;
        END
        ELSE IF @TableName = 'GRN_LINE'
        BEGIN
            DELETE FROM dbo.GRN_LINE
            WHERE GRN_HDR_GKEY IN (SELECT GKEY FROM dbo.GRN_HEADER WHERE GRN_DATE < @CutoffDate);
            SET @Rows = @@ROWCOUNT;
        END
        ELSE IF @TableName = 'GRN_LINE_SUMMARY'
        BEGIN
            DELETE FROM dbo.GRN_LINE_SUMMARY
            WHERE grn_hdr_gkey IN (SELECT GKEY FROM dbo.GRN_HEADER WHERE GRN_DATE < @CutoffDate);
            SET @Rows = @@ROWCOUNT;
        END
        ELSE IF @TableName = 'GRN_HEADER'
        BEGIN
            DELETE FROM dbo.GRN_HEADER WHERE GRN_DATE < @CutoffDate;
            SET @Rows = @@ROWCOUNT;
        END
        ELSE IF @TableName = 'CUSTOMER_ORDER_LINES'
        BEGIN
            DELETE FROM dbo.CUSTOMER_ORDER_LINES
            WHERE ORDER_GKEY IN (
                SELECT h.GKEY FROM dbo.CUSTOMER_ORDER h
                WHERE h.ORDER_DATE < @CutoffDate
                  AND NOT EXISTS (SELECT 1 FROM dbo.CUSTOMER_ADVANCE_ACCOUNT a WHERE a.CUSTOMER_ORDER_GKEY = h.GKEY));
            SET @Rows = @@ROWCOUNT;
        END
        ELSE IF @TableName = 'CUSTOMER_ORDER'
        BEGIN
            DELETE FROM dbo.CUSTOMER_ORDER
            WHERE ORDER_DATE < @CutoffDate
              AND NOT EXISTS (SELECT 1 FROM dbo.CUSTOMER_ADVANCE_ACCOUNT a
                              WHERE a.CUSTOMER_ORDER_GKEY = dbo.CUSTOMER_ORDER.GKEY);
            SET @Rows = @@ROWCOUNT;
        END
        ELSE IF @TableName = 'STOCK_ADJUSTMENT_LINE'
        BEGIN
            DELETE FROM dbo.STOCK_ADJUSTMENT_LINE
            WHERE ADJUSTMENT_HDR_GKEY IN (SELECT GKEY FROM dbo.STOCK_ADJUSTMENT_HEADER WHERE ADJUSTMENT_DATE < @CutoffDate);
            SET @Rows = @@ROWCOUNT;
        END
        ELSE IF @TableName = 'STOCK_ADJUSTMENT_HEADER'
        BEGIN
            DELETE FROM dbo.STOCK_ADJUSTMENT_HEADER WHERE ADJUSTMENT_DATE < @CutoffDate;
            SET @Rows = @@ROWCOUNT;
        END
        ELSE IF @TableName = 'STOCK_TRANSFER_LINE'
        BEGIN
            DELETE FROM dbo.STOCK_TRANSFER_LINE
            WHERE TRANSFER_HDR_GKEY IN (SELECT GKEY FROM dbo.STOCK_TRANSFER_HEADER WHERE TRANSFER_DATE < @CutoffDate);
            SET @Rows = @@ROWCOUNT;
        END
        ELSE IF @TableName = 'STOCK_TRANSFER_HEADER'
        BEGIN
            DELETE FROM dbo.STOCK_TRANSFER_HEADER WHERE TRANSFER_DATE < @CutoffDate;
            SET @Rows = @@ROWCOUNT;
        END
        ELSE IF @TableName = 'PRODUCT_TRANSACTION'
        BEGIN
            DELETE FROM dbo.PRODUCT_TRANSACTION WHERE TRANSACTION_DATE < @CutoffDate;
            SET @Rows = @@ROWCOUNT;
        END
        ELSE IF @TableName = 'INVOICE_AR_RECEIPTS'
        BEGIN
            DELETE FROM dbo.INVOICE_AR_RECEIPTS WHERE internal_voucher_date < @CutoffDate;
            SET @Rows = @@ROWCOUNT;
        END
        ELSE IF @TableName = 'OLD_METAL_TRANSACTION'
        BEGIN
            DELETE FROM dbo.OLD_METAL_TRANSACTION WHERE trans_date < @CutoffDate;
            SET @Rows = @@ROWCOUNT;
        END
        ELSE IF @TableName = 'LEDGERS_TRANSACTIONS'
        BEGIN
            DELETE FROM dbo.LEDGERS_TRANSACTIONS WHERE TRANSACTION_DATE < @CutoffDate;
            SET @Rows = @@ROWCOUNT;
        END
        ELSE IF @TableName = 'VOUCHER'
        BEGIN
            DELETE FROM dbo.VOUCHER WHERE voucher_date < @CutoffDate;
            SET @Rows = @@ROWCOUNT;
        END
        ELSE IF @TableName = 'FINANCE_SYNC_OUTBOX'
        BEGIN
            DELETE FROM dbo.FINANCE_SYNC_OUTBOX
            WHERE STATUS = 'SENT' AND DOCUMENT_DATE < @CutoffDate;
            SET @Rows = @@ROWCOUNT;
        END

        IF @DryRun = 1
            ROLLBACK TRANSACTION;
        ELSE
            COMMIT TRANSACTION;
    END TRY
    BEGIN CATCH
        IF @@TRANCOUNT > 0
            ROLLBACK TRANSACTION;
        THROW;
    END CATCH

    SELECT @TableName AS TableName, @Rows AS RowsToDelete;
END
