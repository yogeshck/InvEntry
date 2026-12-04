/*
Changes data: yes. Deletes invoice headers, invoice lines, AR receipts, vouchers and outbox events in mijms for a period. Dry run by default (@Confirm = 0).
Re-runnable: no. Run after 01, once per period.
*/
/* ============================================================================
   STEP 2 of 2  -  mijms database (InvEntry): delete invoices of a period and
   their vouchers, plus the pending FinanceTracker sync outbox events.

   Run AFTER 01_finance_tracker_delete_period.sql.

   - @Confirm = 0 : dry run. Counts are shown, everything is rolled back.
   - @Confirm = 1 : delete and commit.
   - Full backup of mijms first.

   Deliberately NOT automated (the script refuses and reports instead):
   - Invoices that have customer advance / scheme ledger entries
     (ADVANCE_LEDGER, ADVANCE_CLOSURE). Those change customer balances; decide
     them by hand.

   Any child table that references INVOICE_HEADER or VOUCHER and is not listed
   below makes the final DELETE fail. XACT_ABORT rolls everything back, so the
   database is left unchanged. Run 00_discover_invoice_foreign_keys.sql to see
   the full list and add a DELETE for each one before the VOUCHER delete.
   ============================================================================ */

USE [mijms];
GO
SET NOCOUNT ON;
SET XACT_ABORT ON;
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
GO

DECLARE
    @FromDate date = '2026-07-01',     -- <<< period start (inclusive, INV_DATE)
    @ToDate   date = '2026-07-31',     -- <<< period end (inclusive)
    @Confirm  bit  = 0;                -- 0 = dry run (rollback), 1 = delete + commit

IF OBJECT_ID('tempdb..#Inv')  IS NOT NULL DROP TABLE #Inv;
IF OBJECT_ID('tempdb..#Vch')  IS NOT NULL DROP TABLE #Vch;

SELECT I.GKEY
INTO #Inv
FROM dbo.INVOICE_HEADER I
WHERE CAST(I.INV_DATE AS date) BETWEEN @FromDate AND @ToDate;

SELECT V.GKEY
INTO #Vch
FROM dbo.VOUCHER V
WHERE V.REF_DOC_GKEY IN (SELECT GKEY FROM #Inv);

BEGIN TRY
    BEGIN TRANSACTION;

    /* ---------- Guard: advance / scheme records would lose their link ---------- */
    IF EXISTS (SELECT 1 FROM dbo.ADVANCE_LEDGER L
               WHERE L.INVOICE_GKEY IN (SELECT GKEY FROM #Inv)
                  OR L.VOUCHER_GKEY IN (SELECT GKEY FROM #Vch))
        THROW 54001, 'Advance ledger entries reference these invoices/vouchers. Handle manually. Aborted.', 1;

    IF EXISTS (SELECT 1 FROM dbo.ADVANCE_CLOSURE C
               WHERE C.REFUND_VOUCHER_GKEY IN (SELECT GKEY FROM #Vch))
        THROW 54002, 'Advance closures reference these vouchers. Handle manually. Aborted.', 1;

    /* ---------- Counts ---------- */
    SELECT
        (SELECT COUNT(*) FROM #Inv) AS InvoicesToDelete,
        (SELECT COUNT(*) FROM #Vch) AS VouchersToDelete,
        (SELECT COUNT(*) FROM dbo.INVOICE_LINE L WHERE L.INVOICE_HDR_GKEY IN (SELECT GKEY FROM #Inv)) AS InvoiceLinesToDelete,
        (SELECT COUNT(*) FROM dbo.INVOICE_AR_RECEIPTS R WHERE R.invoice_gkey IN (SELECT GKEY FROM #Inv)) AS ArReceiptsToDelete,
        (SELECT COUNT(*) FROM dbo.FINANCE_SYNC_OUTBOX O
          WHERE EXISTS (SELECT 1 FROM #Inv I
                        WHERE O.SOURCE_EVENT_ID LIKE 'INVOICE-' + CAST(I.GKEY AS varchar(20)) + '-%')
             OR EXISTS (SELECT 1 FROM #Vch V
                        WHERE O.SOURCE_EVENT_ID LIKE 'VOUCHER-' + CAST(V.GKEY AS varchar(20)) + '-%')
        ) AS OutboxEventsToDelete;

    /* ---------- Delete, children first ---------- */

    -- Pending / failed sync events for these invoices and vouchers (so the poster
    -- does not try to post invoices that no longer exist).
    DELETE O
    FROM dbo.FINANCE_SYNC_OUTBOX O
    WHERE EXISTS (SELECT 1 FROM #Inv I
                  WHERE O.SOURCE_EVENT_ID LIKE 'INVOICE-' + CAST(I.GKEY AS varchar(20)) + '-%')
       OR EXISTS (SELECT 1 FROM #Vch V
                  WHERE O.SOURCE_EVENT_ID LIKE 'VOUCHER-' + CAST(V.GKEY AS varchar(20)) + '-%');

    -- Tables with no foreign key to INVOICE_HEADER (confirmed in InvEntry.DB project).
    DELETE R
    FROM dbo.INVOICE_AR_RECEIPTS R
    WHERE R.invoice_gkey IN (SELECT GKEY FROM #Inv);

    DELETE L
    FROM dbo.INVOICE_LINE L
    WHERE L.INVOICE_HDR_GKEY IN (SELECT GKEY FROM #Inv);

    -- Vouchers first (VOUCHER.REF_DOC_GKEY points at the invoice).
    DELETE V
    FROM dbo.VOUCHER V
    WHERE V.GKEY IN (SELECT GKEY FROM #Vch);

    -- Invoice header last. Invoice line/detail tables that reference
    -- INVOICE_HEADER must be deleted before this statement (see discovery script).
    DELETE I
    FROM dbo.INVOICE_HEADER I
    WHERE I.GKEY IN (SELECT GKEY FROM #Inv);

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
