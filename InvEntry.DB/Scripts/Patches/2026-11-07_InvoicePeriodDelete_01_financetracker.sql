/*
Changes data: yes. Deletes invoice-side FinanceTracker rows for a period. Dry run by default (@Confirm = 0).
Re-runnable: no. Run once per period, after review.
*/
/* ============================================================================
   STEP 1 of 2  -  FinanceTracker database: remove posted invoice-side records
   for a period (FIN_DOCUMENT / FIN_TRANSACTION and their children, and the
   invoice sync log).

   Run this BEFORE the InvEntry script (02_inventry_mijms_delete_period.sql).

   - Set @Confirm = 0 to dry-run: all counts are shown and everything is rolled back.
   - Set @Confirm = 1 to delete and commit.
   - Take a full backup of FinanceTracker before setting @Confirm = 1.
   - Manual entries (IS_MANUAL_ENTRY = 1) are never touched.
   ============================================================================ */

USE [FinanceTracker];
GO
SET NOCOUNT ON;
SET XACT_ABORT ON;
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
GO

DECLARE
    @FromDate   date = '2026-07-01',   -- <<< period start (inclusive)
    @ToDate     date = '2026-07-31',   -- <<< period end (inclusive)
    @OrgGkey    int  = 1,
    @LocationGkey int = 1,
    @Confirm    bit  = 0;              -- 0 = dry run (rollback), 1 = delete + commit

IF OBJECT_ID('tempdb..#InvNo')  IS NOT NULL DROP TABLE #InvNo;
IF OBJECT_ID('tempdb..#Docs')   IS NOT NULL DROP TABLE #Docs;
IF OBJECT_ID('tempdb..#Tx')     IS NOT NULL DROP TABLE #Tx;
IF OBJECT_ID('tempdb..#LogGk')  IS NOT NULL DROP TABLE #LogGk;

/* Invoices of the period, identified by their FinanceTracker invoice document. */
SELECT DISTINCT D.DOCUMENT_NO AS InvoiceNumber
INTO #InvNo
FROM dbo.FIN_DOCUMENT D
WHERE D.ORG_GKEY = @OrgGkey
  AND D.LOCATION_GKEY = @LocationGkey
  AND D.SOURCE_SYSTEM = 'INVENTRY'
  AND D.DOCUMENT_TYPE = 'INVOICE'
  AND D.DOCUMENT_DATE BETWEEN @FromDate AND @ToDate;

/* Every document belonging to those invoices: the invoice document itself and
   any credit-collection documents posted later against it. */
SELECT D.GKEY
INTO #Docs
FROM dbo.FIN_DOCUMENT D
WHERE D.ORG_GKEY = @OrgGkey
  AND D.SOURCE_SYSTEM = 'INVENTRY'
  AND D.SOURCE_DOCUMENT_NO IN (SELECT InvoiceNumber FROM #InvNo);

/* Every financial transaction posted from those documents. */
SELECT T.GKEY
INTO #Tx
FROM dbo.FIN_TRANSACTION T
WHERE T.DOCUMENT_GKEY IN (SELECT GKEY FROM #Docs);

/* Invoice sync log rows for the same invoices. */
SELECT L.GKEY
INTO #LogGk
FROM dbo.FIN_SYNC_INVOICE_LOG L
WHERE L.ORG_GKEY = @OrgGkey
  AND L.LOCATION_GKEY = @LocationGkey
  AND L.INVOICE_NUMBER IN (SELECT InvoiceNumber FROM #InvNo);

BEGIN TRY
    BEGIN TRANSACTION;

    /* ---------- Guards: stop if the delete would damage closed days or other records ---------- */

    -- A closed cash day on or after the earliest affected transaction would have its
    -- figures changed. Refuse; reopen/handle the day through the normal process first.
    IF EXISTS (
        SELECT 1
        FROM dbo.FIN_CASH_BALANCE B
        WHERE B.ORG_GKEY = @OrgGkey
          AND B.LOCATION_GKEY = @LocationGkey
          AND B.BALANCE_DATE >= (SELECT MIN(T2.TRANSACTION_DATE)
                                 FROM dbo.FIN_TRANSACTION T2
                                 WHERE T2.GKEY IN (SELECT GKEY FROM #Tx))
          AND (B.IS_FINALISED = 1 OR B.STATUS = 'CLOSED')
    )
        THROW 53001, 'Affected transactions fall on or before a closed cash day. Aborted.', 1;

    -- Transfers reference transactions by foreign key.
    IF EXISTS (
        SELECT 1 FROM dbo.FIN_TRANSFER X
        WHERE X.DISPATCH_TRANSACTION_GKEY IN (SELECT GKEY FROM #Tx)
           OR X.RECEIPT_TRANSACTION_GKEY  IN (SELECT GKEY FROM #Tx)
    )
        THROW 53002, 'Transfers reference these transactions. Remove the transfers first. Aborted.', 1;

    /* ---------- Archive the rows that are about to go (kept in the same database) ---------- */

    DECLARE @Stamp varchar(15) = FORMAT(SYSDATETIME(), 'yyyyMMdd_HHmmss');
    DECLARE @sql nvarchar(max);

    SET @sql = N'SELECT * INTO dbo.ARCH_FIN_DOCUMENT_' + @Stamp + N'
                 FROM dbo.FIN_DOCUMENT WHERE GKEY IN (SELECT GKEY FROM #Docs);
                 SELECT * INTO dbo.ARCH_FIN_TRANSACTION_' + @Stamp + N'
                 FROM dbo.FIN_TRANSACTION WHERE GKEY IN (SELECT GKEY FROM #Tx);
                 SELECT * INTO dbo.ARCH_FIN_TRANSACTION_AUDIT_' + @Stamp + N'
                 FROM dbo.FIN_TRANSACTION_AUDIT WHERE TRANSACTION_GKEY IN (SELECT GKEY FROM #Tx);
                 SELECT * INTO dbo.ARCH_FIN_SYNC_INVOICE_LOG_' + @Stamp + N'
                 FROM dbo.FIN_SYNC_INVOICE_LOG WHERE GKEY IN (SELECT GKEY FROM #LogGk);';
    -- Temp tables are not visible to dynamic SQL inside the same batch only if created in
    -- another scope; here they are created in this session, so EXEC sees them.
    EXEC sys.sp_executesql @sql;

    /* ---------- Counts (shown in both dry-run and real run) ---------- */

    SELECT
        (SELECT COUNT(*) FROM #InvNo)  AS InvoicesInPeriod,
        (SELECT COUNT(*) FROM #Docs)   AS FinanceDocuments,
        (SELECT COUNT(*) FROM #Tx)     AS FinanceTransactions,
        (SELECT COUNT(*) FROM dbo.FIN_TRANSACTION_AUDIT A WHERE A.TRANSACTION_GKEY IN (SELECT GKEY FROM #Tx)) AS AuditRows,
        (SELECT COUNT(*) FROM dbo.FIN_VOUCHER_PRINT_LOG P WHERE P.TRANSACTION_GKEY IN (SELECT GKEY FROM #Tx)) AS PrintLogRows,
        (SELECT COUNT(*) FROM #LogGk)  AS SyncLogRows;

    /* ---------- Delete, children first ---------- */

    DELETE P
    FROM dbo.FIN_VOUCHER_PRINT_LOG P
    WHERE P.TRANSACTION_GKEY IN (SELECT GKEY FROM #Tx);

    DELETE A
    FROM dbo.FIN_TRANSACTION_AUDIT A
    WHERE A.TRANSACTION_GKEY IN (SELECT GKEY FROM #Tx);

    DELETE T
    FROM dbo.FIN_TRANSACTION T
    WHERE T.GKEY IN (SELECT GKEY FROM #Tx);

    DELETE LL
    FROM dbo.FIN_SYNC_INVOICE_LOG_LINE LL
    WHERE LL.LOG_GKEY IN (SELECT GKEY FROM #LogGk);

    DELETE L
    FROM dbo.FIN_SYNC_INVOICE_LOG L
    WHERE L.GKEY IN (SELECT GKEY FROM #LogGk);

    DELETE D
    FROM dbo.FIN_DOCUMENT D
    WHERE D.GKEY IN (SELECT GKEY FROM #Docs);

    IF @Confirm = 1
    BEGIN
        COMMIT TRANSACTION;
        SELECT 'COMMITTED' AS Result;
    END
    ELSE
    BEGIN
        ROLLBACK TRANSACTION;
        SELECT 'DRY RUN - rolled back. Set @Confirm = 1 to delete.' AS Result;
    END
END TRY
BEGIN CATCH
    IF @@TRANCOUNT > 0 ROLLBACK TRANSACTION;
    THROW;
END CATCH;
GO
