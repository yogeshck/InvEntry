/*
    Sends again the invoices settled only by Advance Adj / RD Adj. They were stored as
    BUSINESS_ERROR ("No receipt, refund, credit or old-metal voucher...") because InvEntry
    left those vouchers out of the event. The API rebuilds each event when it is sent.

    Run after deploying the InvEntry API with this fix, and after FinanceTracker has the
    ADVANCE_ADJ / RD_ADJ categories (017). Safe to rerun.

      sqlcmd -S <server> -d mijms -E -b -i 010_Requeue_Advance_Only_Invoices.sql
*/
USE [mijms];
GO

SET NOCOUNT ON;
SET XACT_ABORT ON;

DECLARE @Requeued TABLE (DOCUMENT_NO varchar(50) NULL, DOCUMENT_DATE datetime2 NULL);

UPDATE O
SET STATUS = 'PENDING',
    LAST_ERROR = NULL,
    CLAIM_TOKEN = NULL,
    CLAIM_EXPIRES_ON = NULL
OUTPUT inserted.DOCUMENT_NO, inserted.DOCUMENT_DATE INTO @Requeued
FROM dbo.FINANCE_SYNC_OUTBOX O
WHERE O.SOURCE_TYPE = 'INVOICE'
  AND O.STATUS = 'BUSINESS_ERROR'
  AND O.LAST_ERROR LIKE 'No receipt, refund, credit%'
  AND EXISTS (
      SELECT 1
      FROM dbo.VOUCHER V
      WHERE V.REF_DOC_GKEY = O.SOURCE_GKEY
        AND V.REF_DOC_NBR = O.DOCUMENT_NO
        AND UPPER(LTRIM(RTRIM(V.VOUCHER_TYPE))) IN ('ADVANCE ADJ', 'RD ADJ'));

SELECT DOCUMENT_NO, DOCUMENT_DATE FROM @Requeued ORDER BY DOCUMENT_DATE, DOCUMENT_NO;
GO
