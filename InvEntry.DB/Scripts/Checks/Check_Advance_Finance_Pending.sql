/* =========================================================
   Check_Advance_Finance_Pending.sql

   READ ONLY. Changes nothing in mijms or FinanceTracker: it only
   SELECTs (the only writes are to a table variable inside this run).

   Shows what is still pending after the advance fixes:
     - setup not applied (scripts 009 and 018)
     - invoices paid only by Advance Adj / RD Adj stuck in sync
     - advance / RD receipts and refunds missing from FinanceTracker
     - older order advances with no balance for billing
     - other sync problems and balances that do not add up

   HOW TO RUN: open in SSMS on the production server, or:
     sqlcmd -S <server> -d mijms -E -C -i Check_Advance_Finance_Pending.sql

   HOW TO READ: the first grid is the summary, with what to do for each
   line. The grids after it list the records behind each check number.

   AMOUNT in C1 to C3 is net: money in, less refunds paid out.
   Advance vouchers dated before @AdvanceFromDate are not checked in C1 to
   C3. Set that date earlier if older ones should be in FinanceTracker.
   ========================================================= */

USE [mijms];

SET NOCOUNT ON;
SET TRANSACTION ISOLATION LEVEL READ COMMITTED;

/* ---------- Dates you may change ---------- */

-- Invoices and sync events from this date. NULL = the day the first sync event was
-- created (not its document date: a late collection can carry a much older date).
DECLARE @SyncFromDate date = NULL;

-- Advance vouchers expected in FinanceTracker from this date. NULL = same as above.
DECLARE @AdvanceFromDate date = NULL;

-- Older advances checked for a billing balance (same date as script 007).
DECLARE @LegacyFromDate date = '2025-04-01';

/* ------------------------------------------ */

SELECT @SyncFromDate = COALESCE(@SyncFromDate,
        (SELECT CAST(MIN(CREATED_ON) AS date) FROM dbo.FINANCE_SYNC_OUTBOX), '2026-10-01');
SET @AdvanceFromDate = COALESCE(@AdvanceFromDate, @SyncFromDate);

DECLARE @Summary TABLE (
    CHECK_NO     varchar(5)      NOT NULL,
    CHECK_NAME   varchar(90)     NOT NULL,
    RESULT       varchar(12)     NOT NULL,
    RECORDS      int             NOT NULL,
    AMOUNT       decimal(18, 2)  NULL,
    WHAT_TO_DO   varchar(400)    NOT NULL
);

DECLARE @Count int, @Amount decimal(18, 2);

/* =========================================================
   A. SETUP
   ========================================================= */

SET @Count = CASE WHEN EXISTS (SELECT 1 FROM dbo.VOUCHER_TYPES WHERE DOCUMENT_TYPE = 'Advance Refund') THEN 0 ELSE 1 END;
INSERT @Summary VALUES ('A1', 'Advance Refund voucher type (script 009)',
    CASE WHEN @Count = 0 THEN 'OK' ELSE 'NOT APPLIED' END, @Count, NULL,
    CASE WHEN @Count = 0 THEN '-' ELSE 'Run InvEntry 009_Add_Advance_Refund_Voucher_Type.sql. Until then Advance Refund cannot save.' END);

SET @Count = CASE WHEN OBJECT_ID('FinanceTracker.dbo.usp_SyncInvEntryAdvance', 'P') IS NOT NULL THEN 0 ELSE 1 END;
INSERT @Summary VALUES ('A2', 'FinanceTracker advance posting procedure (script 018)',
    CASE WHEN @Count = 0 THEN 'OK' ELSE 'NOT APPLIED' END, @Count, NULL,
    CASE WHEN @Count = 0 THEN '-' ELSE 'Run FinanceTracker 018_advance_rd_money_movements.sql BEFORE deploying the new API.' END);

SELECT @Count = COUNT(*)
FROM FinanceTracker.dbo.ORGANIZATION O
CROSS JOIN (VALUES ('ADVANCE_ADJ', 'IN'), ('RD_ADJ', 'IN'), ('ADVANCE RECEIPT', 'IN'),
                   ('RD RECEIPT', 'IN'), ('ADVANCE_REFUND', 'OUT')) AS X (CODE, DIRECTION)
WHERE O.IS_ACTIVE = 1
  AND NOT EXISTS (SELECT 1 FROM FinanceTracker.dbo.TRANSACTION_CATEGORY C
                  WHERE C.ORG_GKEY = O.GKEY AND C.CATEGORY_CODE = X.CODE
                    AND C.DIRECTION = X.DIRECTION AND C.IS_ACTIVE = 1);
INSERT @Summary VALUES ('A3', 'FinanceTracker advance / RD categories',
    CASE WHEN @Count = 0 THEN 'OK' ELSE 'NOT APPLIED' END, @Count, NULL,
    CASE WHEN @Count = 0 THEN '-' ELSE 'Run FinanceTracker 017 and 018. See grid A3 for what is missing.' END);

/* =========================================================
   B. FINANCETRACKER SYNC
   ========================================================= */

SELECT @Count = COUNT(*)
FROM dbo.FINANCE_SYNC_OUTBOX O
WHERE O.SOURCE_TYPE = 'INVOICE'
  AND O.STATUS = 'BUSINESS_ERROR'
  AND O.LAST_ERROR LIKE 'No receipt, refund, credit%'
  AND EXISTS (SELECT 1 FROM dbo.VOUCHER V
              WHERE V.REF_DOC_GKEY = O.SOURCE_GKEY AND V.REF_DOC_NBR = O.DOCUMENT_NO
                AND UPPER(LTRIM(RTRIM(V.VOUCHER_TYPE))) IN ('ADVANCE ADJ', 'RD ADJ'));
INSERT @Summary VALUES ('B1', 'Invoices paid only by advance / RD, stuck in sync',
    CASE WHEN @Count = 0 THEN 'OK' ELSE 'PENDING' END, @Count, NULL,
    CASE WHEN @Count = 0 THEN '-' ELSE 'Deploy the new API, then run InvEntry 010_Requeue_Advance_Only_Invoices.sql. They then post automatically.' END);

SELECT @Count = COUNT(*)
FROM dbo.FINANCE_SYNC_OUTBOX O
WHERE O.STATUS <> 'SENT'
  AND NOT (O.SOURCE_TYPE = 'INVOICE' AND O.STATUS = 'BUSINESS_ERROR'
           AND O.LAST_ERROR LIKE 'No receipt, refund, credit%'
           AND EXISTS (SELECT 1 FROM dbo.VOUCHER V
                       WHERE V.REF_DOC_GKEY = O.SOURCE_GKEY AND V.REF_DOC_NBR = O.DOCUMENT_NO
                         AND UPPER(LTRIM(RTRIM(V.VOUCHER_TYPE))) IN ('ADVANCE ADJ', 'RD ADJ')));
INSERT @Summary VALUES ('B2', 'Other sync entries not sent',
    CASE WHEN @Count = 0 THEN 'OK' ELSE 'REVIEW' END, @Count, NULL,
    CASE WHEN @Count = 0 THEN '-' ELSE 'Open InvEntry > Finance Sync Status. Follow its next step for each entry, or click Send. Grid B2 shows the error.' END);

SELECT @Count = COUNT(*), @Amount = SUM(H.AMOUNT_PAYABLE)
FROM dbo.INVOICE_HEADER H
WHERE H.STATUS IN ('FINAL', 'FINALISED')
  AND H.INV_DATE >= @SyncFromDate
  AND NOT EXISTS (SELECT 1 FROM dbo.FINANCE_SYNC_OUTBOX O
                  WHERE O.SOURCE_EVENT_ID = CONCAT('INVOICE-', H.GKEY, '-FINAL'))
  AND NOT EXISTS (SELECT 1 FROM FinanceTracker.dbo.FIN_DOCUMENT D
                  WHERE D.SOURCE_SYSTEM = 'INVENTRY'
                    AND D.SOURCE_EVENT_ID COLLATE DATABASE_DEFAULT = CONCAT('INVOICE-', H.GKEY, '-FINAL'));
INSERT @Summary VALUES ('B3', 'Finalised invoices with no sync entry at all',
    CASE WHEN @Count = 0 THEN 'OK' ELSE 'REVIEW' END, @Count, @Amount,
    CASE WHEN @Count = 0 THEN '-' ELSE 'Tell the developer: these need recovery through the finance reconciliation service. Do not re-enter them by hand.' END);

SELECT @Count = COUNT(*), @Amount = SUM(O.AMOUNT)
FROM (
    SELECT D.GKEY, T.AMOUNT
    FROM FinanceTracker.dbo.FIN_DOCUMENT D
    JOIN FinanceTracker.dbo.FIN_TRANSACTION T ON T.DOCUMENT_GKEY = D.GKEY
    WHERE D.SOURCE_SYSTEM = 'INVENTRY' AND T.IS_SUSPENSE = 1 AND T.STATUS = 'POSTED'
) O;
INSERT @Summary VALUES ('B4', 'InvEntry entries on hold in FinanceTracker Suspense',
    CASE WHEN @Count = 0 THEN 'OK' ELSE 'REVIEW' END, @Count, @Amount,
    CASE WHEN @Count = 0 THEN '-' ELSE 'In FinanceTracker, reopen the closed days from that date, post from the Suspense screen, then close the days again.' END);

/* =========================================================
   C. ADVANCE / RD MONEY MISSING FROM FINANCETRACKER
   ========================================================= */

DECLARE @Advance TABLE (
    VOUCHER_GKEY int PRIMARY KEY,
    VOUCHER_NBR  varchar(50) NULL,
    MOVED_ON     date NULL,
    VOUCHER_TYPE varchar(50) NULL,
    MODE         varchar(50) NULL,
    AMOUNT       decimal(18, 2) NULL,
    CUST_GKEY    int NULL,
    REF_DOC_NBR  varchar(50) NULL,
    SYNC_STATUS  varchar(30) NULL,
    IN_FINANCE   bit NOT NULL,
    MANUAL_MATCH int NOT NULL
);

INSERT @Advance
SELECT
    V.GKEY, V.VOUCHER_NBR, CAST(COALESCE(V.TRANS_DATE, V.VOUCHER_DATE) AS date),
    LTRIM(RTRIM(V.VOUCHER_TYPE)), V.MODE, V.TRANS_AMOUNT, V.CUSTOMER_GKEY, V.REF_DOC_NBR,
    O.STATUS,
    CASE WHEN D.GKEY IS NULL THEN 0 ELSE 1 END,
    -- A hand entry for the same amount, on the same day or in the 30 days before,
    -- may be this same money: it is often entered before the voucher is keyed in.
    (SELECT COUNT(*)
     FROM FinanceTracker.dbo.FIN_TRANSACTION T
     JOIN FinanceTracker.dbo.TRANSACTION_CATEGORY C ON C.GKEY = T.CATEGORY_GKEY
     WHERE T.IS_MANUAL_ENTRY = 1 AND T.STATUS = 'POSTED'
       AND T.AMOUNT = V.TRANS_AMOUNT
       AND T.TRANSACTION_DATE BETWEEN
               DATEADD(DAY, -30, CAST(COALESCE(V.TRANS_DATE, V.VOUCHER_DATE) AS date))
           AND CAST(COALESCE(V.TRANS_DATE, V.VOUCHER_DATE) AS date)
       AND C.DIRECTION = CASE WHEN LTRIM(RTRIM(V.TRANS_TYPE)) = 'Payment' THEN 'OUT' ELSE 'IN' END)
FROM dbo.VOUCHER V
LEFT JOIN dbo.FINANCE_SYNC_OUTBOX O
       ON O.SOURCE_EVENT_ID = CONCAT('VOUCHER-', V.GKEY, '-ADVANCE')
LEFT JOIN FinanceTracker.dbo.FIN_DOCUMENT D
       ON D.SOURCE_SYSTEM = 'INVENTRY'
      AND D.SOURCE_EVENT_ID COLLATE DATABASE_DEFAULT = CONCAT('VOUCHER-', V.GKEY, '-ADVANCE')
WHERE COALESCE(V.TRANS_DATE, V.VOUCHER_DATE) >= @AdvanceFromDate
  AND ((LTRIM(RTRIM(V.TRANS_TYPE)) = 'Receipt'
        AND UPPER(LTRIM(RTRIM(V.VOUCHER_TYPE))) IN ('ADVANCE RECEIPT', 'RECURRING DEPOSIT'))
    OR (LTRIM(RTRIM(V.TRANS_TYPE)) = 'Payment'
        AND UPPER(LTRIM(RTRIM(V.VOUCHER_TYPE))) = 'ADVANCE REFUND'));

SELECT @Count = COUNT(*), @Amount = SUM(CASE WHEN VOUCHER_TYPE = 'Advance Refund' THEN -AMOUNT ELSE AMOUNT END) FROM @Advance
WHERE IN_FINANCE = 0 AND SYNC_STATUS IS NULL AND MANUAL_MATCH = 0;
INSERT @Summary VALUES ('C1', 'Advance / RD vouchers not in FinanceTracker, no hand entry found',
    CASE WHEN @Count = 0 THEN 'OK' ELSE 'PENDING' END, @Count, @Amount,
    CASE WHEN @Count = 0 THEN '-' ELSE 'Deploy, then run InvEntry 011_Queue_Earlier_Advance_Vouchers.sql with Apply=0, check the preview, then Apply=1. Check the day is not closed first.' END);

SELECT @Count = COUNT(*), @Amount = SUM(CASE WHEN VOUCHER_TYPE = 'Advance Refund' THEN -AMOUNT ELSE AMOUNT END) FROM @Advance
WHERE IN_FINANCE = 0 AND SYNC_STATUS IS NULL AND MANUAL_MATCH > 0;
INSERT @Summary VALUES ('C2', 'Advance / RD vouchers with a possible hand entry (same amount, up to 30 days earlier)',
    CASE WHEN @Count = 0 THEN 'OK' ELSE 'REVIEW' END, @Count, @Amount,
    CASE WHEN @Count = 0 THEN '-' ELSE 'Compare with grid C5. If it is the same money, list the voucher in ExcludeVouchers when running script 011, or it counts twice.' END);

SELECT @Count = COUNT(*), @Amount = SUM(CASE WHEN VOUCHER_TYPE = 'Advance Refund' THEN -AMOUNT ELSE AMOUNT END) FROM @Advance
WHERE IN_FINANCE = 0 AND SYNC_STATUS IS NOT NULL AND SYNC_STATUS <> 'SENT';
INSERT @Summary VALUES ('C3', 'Advance / RD vouchers queued but not yet sent',
    CASE WHEN @Count = 0 THEN 'OK' ELSE 'REVIEW' END, @Count, @Amount,
    CASE WHEN @Count = 0 THEN '-' ELSE 'Normally sent within a minute. If they stay, open InvEntry > Finance Sync Status and follow its next step.' END);

SELECT @Count = COUNT(*), @Amount = SUM(V.TRANS_AMOUNT)
FROM dbo.VOUCHER V
WHERE UPPER(LTRIM(RTRIM(V.VOUCHER_TYPE))) = 'ADVANCE'
  AND LTRIM(RTRIM(V.TRANS_TYPE)) = 'Receipt'
  AND V.VOUCHER_DATE >= @AdvanceFromDate;
INSERT @Summary VALUES ('C4', 'Old-type "Advance" vouchers in this period (cannot auto-post)',
    CASE WHEN @Count = 0 THEN 'OK' ELSE 'REVIEW' END, @Count, @Amount,
    CASE WHEN @Count = 0 THEN '-' ELSE 'Automatic sync does not handle this old type. Check they are in FinanceTracker; enter any missing one by hand.' END);

/* =========================================================
   D. ORDER AND OTHER ADVANCES WITH NO BILLING BALANCE
   ========================================================= */

DECLARE @Legacy TABLE (
    CUST_GKEY         int PRIMARY KEY,
    RECEIVED          decimal(18, 2) NOT NULL,
    USED_AR_RECEIPTS  decimal(18, 2) NOT NULL,
    USED_VOUCHERS     decimal(18, 2) NOT NULL,
    VOUCHER_NBRS      varchar(1000) NULL,
    IMPORTED          bit NOT NULL
);

INSERT @Legacy
SELECT
    R.CUST_GKEY, R.RECEIVED,
    -- Script 007 counts each invoice once, from either source. Grid D2 shows where they differ.
    ISNULL((SELECT SUM(A.ADJUSTED_AMOUNT)
            FROM dbo.INVOICE_AR_RECEIPTS A
            JOIN dbo.INVOICE_HEADER H ON H.GKEY = A.INVOICE_GKEY
            WHERE H.CUST_GKEY = R.CUST_GKEY
              AND A.TRANSACTION_TYPE = 'Advance Adj' AND A.ADJUSTED_AMOUNT > 0
              AND H.STATUS IN ('FINAL', 'FINALISED') AND H.INV_DATE >= @LegacyFromDate
              AND NOT EXISTS (SELECT 1 FROM dbo.ADVANCE_LEDGER L
                              WHERE L.INVOICE_GKEY = H.GKEY AND L.ENTRY_TYPE = 'ADJUSTMENT')), 0),
    ISNULL((SELECT SUM(V.TRANS_AMOUNT)
            FROM dbo.VOUCHER V
            JOIN dbo.INVOICE_HEADER H ON H.GKEY = V.REF_DOC_GKEY AND H.INV_NBR = V.REF_DOC_NBR
            WHERE H.CUST_GKEY = R.CUST_GKEY
              AND UPPER(LTRIM(RTRIM(V.VOUCHER_TYPE))) = 'ADVANCE ADJ'
              AND H.STATUS IN ('FINAL', 'FINALISED') AND H.INV_DATE >= @LegacyFromDate
              AND NOT EXISTS (SELECT 1 FROM dbo.ADVANCE_LEDGER L
                              WHERE L.INVOICE_GKEY = H.GKEY AND L.ENTRY_TYPE = 'ADJUSTMENT')), 0),
    R.VOUCHER_NBRS,
    CASE WHEN EXISTS (SELECT 1 FROM dbo.ADVANCE_LEDGER L
                      WHERE L.SOURCE_REF = CONCAT('OPENING-LEGACY-ADV-', R.CUST_GKEY)) THEN 1 ELSE 0 END
FROM (
    SELECT V.CUSTOMER_GKEY AS CUST_GKEY, SUM(V.TRANS_AMOUNT) AS RECEIVED,
           LEFT(STRING_AGG(CONVERT(varchar(max), V.VOUCHER_NBR), ', '), 1000) AS VOUCHER_NBRS
    FROM dbo.VOUCHER V
    WHERE V.VOUCHER_TYPE IN ('Advance', 'Advance Receipt')
      AND V.TRANS_TYPE = 'Receipt'
      AND V.CUSTOMER_GKEY IS NOT NULL
      AND V.TRANS_AMOUNT > 0
      AND V.VOUCHER_DATE >= @LegacyFromDate
      AND NOT EXISTS (SELECT 1 FROM dbo.ADVANCE_LEDGER L WHERE L.VOUCHER_GKEY = V.GKEY)
    GROUP BY V.CUSTOMER_GKEY
) R;

SELECT @Count = COUNT(*),
       @Amount = SUM(RECEIVED - CASE WHEN USED_VOUCHERS > USED_AR_RECEIPTS THEN USED_VOUCHERS ELSE USED_AR_RECEIPTS END)
FROM @Legacy
WHERE IMPORTED = 0
  AND RECEIVED > CASE WHEN USED_VOUCHERS > USED_AR_RECEIPTS THEN USED_VOUCHERS ELSE USED_AR_RECEIPTS END;
INSERT @Summary VALUES ('D1', 'Customers with older advance left and no billing balance',
    CASE WHEN @Count = 0 THEN 'OK' ELSE 'PENDING' END, @Count, @Amount,
    CASE WHEN @Count = 0 THEN '-' ELSE 'Confirm each amount in grid D1 with your records. Run script 007 with @Apply = 0, check it, then @Apply = 1. Use @ExcludeMobiles for any to leave out.' END);

SELECT @Count = COUNT(*) FROM @Legacy
WHERE IMPORTED = 0 AND USED_VOUCHERS <> USED_AR_RECEIPTS;
INSERT @Summary VALUES ('D2', 'Customers where invoice receipts and vouchers disagree on the amount used',
    CASE WHEN @Count = 0 THEN 'OK' ELSE 'REVIEW' END, @Count, NULL,
    CASE WHEN @Count = 0 THEN '-' ELSE 'Check the amount used in grid D. Run 007 with @Apply = 0 and confirm its USED figure. Put a customer in @ExcludeMobiles if it is wrong.' END);

SELECT @Count = COUNT(*), @Amount = SUM(RECEIVED) FROM @Legacy WHERE IMPORTED = 1;
INSERT @Summary VALUES ('D3', 'Imported customers with an advance voucher not linked to the ledger',
    CASE WHEN @Count = 0 THEN 'OK' ELSE 'REVIEW' END, @Count, @Amount,
    CASE WHEN @Count = 0 THEN '-' ELSE 'Normal for vouchers included in the import. Any receipt dated after the import is NOT in the balance and 007 skips it: ask the developer.' END);

/* =========================================================
   E. BALANCES AND RECORDS
   ========================================================= */

SELECT @Count = COUNT(*)
FROM dbo.CUSTOMER_ADVANCE_ACCOUNT A
WHERE A.BALANCE_AMOUNT <> ISNULL((SELECT SUM(L.AMOUNT) FROM dbo.ADVANCE_LEDGER L
                                  WHERE L.ADVANCE_ACCOUNT_GKEY = A.GKEY), 0);
INSERT @Summary VALUES ('E1', 'Advance accounts whose balance differs from their ledger',
    CASE WHEN @Count = 0 THEN 'OK' ELSE 'REVIEW' END, @Count, NULL,
    CASE WHEN @Count = 0 THEN '-' ELSE 'Do not correct by hand. Ask the developer to review grid E1 before anyone refunds or adjusts these accounts.' END);

SELECT @Count = COUNT(*), @Amount = SUM(V.TRANS_AMOUNT)
FROM dbo.VOUCHER V
JOIN dbo.CUSTOMER_ORDER CO ON CO.GKEY = V.REF_DOC_GKEY AND CO.ORDER_NBR = V.REF_DOC_NBR
WHERE V.VOUCHER_DATE IS NULL OR V.TRANS_DATE IS NULL;
INSERT @Summary VALUES ('E2', 'Order receipts with their date erased (old re-save bug)',
    CASE WHEN @Count = 0 THEN 'OK' ELSE 'REVIEW' END, @Count, @Amount,
    CASE WHEN @Count = 0 THEN '-' ELSE 'Find the real date from the printed receipt. These are missed by date-based checks and scripts until corrected: ask the developer.' END);

/* =========================================================
   RESULTS
   ========================================================= */

SELECT
    @SyncFromDate AS SYNC_FROM_DATE, @AdvanceFromDate AS ADVANCE_FROM_DATE, @LegacyFromDate AS LEGACY_FROM_DATE,
    (SELECT COUNT(*) FROM @Summary WHERE RESULT = 'NOT APPLIED') AS NOT_APPLIED,
    (SELECT COUNT(*) FROM @Summary WHERE RESULT = 'PENDING') AS PENDING,
    (SELECT COUNT(*) FROM @Summary WHERE RESULT = 'REVIEW') AS REVIEW;

SELECT * FROM @Summary ORDER BY CHECK_NO;

SELECT 'A3' AS [CHECK], O.GKEY AS ORG_GKEY, X.CODE AS MISSING_CATEGORY, X.DIRECTION
FROM FinanceTracker.dbo.ORGANIZATION O
CROSS JOIN (VALUES ('ADVANCE_ADJ', 'IN'), ('RD_ADJ', 'IN'), ('ADVANCE RECEIPT', 'IN'),
                   ('RD RECEIPT', 'IN'), ('ADVANCE_REFUND', 'OUT')) AS X (CODE, DIRECTION)
WHERE O.IS_ACTIVE = 1
  AND NOT EXISTS (SELECT 1 FROM FinanceTracker.dbo.TRANSACTION_CATEGORY C
                  WHERE C.ORG_GKEY = O.GKEY AND C.CATEGORY_CODE = X.CODE
                    AND C.DIRECTION = X.DIRECTION AND C.IS_ACTIVE = 1);

SELECT
    CASE WHEN O.SOURCE_TYPE = 'INVOICE' AND O.LAST_ERROR LIKE 'No receipt, refund, credit%'
              AND EXISTS (SELECT 1 FROM dbo.VOUCHER V
                          WHERE V.REF_DOC_GKEY = O.SOURCE_GKEY AND V.REF_DOC_NBR = O.DOCUMENT_NO
                            AND UPPER(LTRIM(RTRIM(V.VOUCHER_TYPE))) IN ('ADVANCE ADJ', 'RD ADJ'))
         THEN 'B1' ELSE 'B2' END AS [CHECK],
    O.SOURCE_TYPE, O.DOCUMENT_NO, CAST(O.DOCUMENT_DATE AS date) AS DOCUMENT_DATE, O.STATUS,
    O.RETRY_COUNT, O.LAST_ATTEMPT_ON, LEFT(O.LAST_ERROR, 200) AS LAST_ERROR
FROM dbo.FINANCE_SYNC_OUTBOX O
WHERE O.STATUS <> 'SENT'
ORDER BY [CHECK], O.DOCUMENT_DATE;

SELECT 'B3' AS [CHECK], H.INV_NBR, CAST(H.INV_DATE AS date) AS INV_DATE, H.AMOUNT_PAYABLE, H.ADVANCE_ADJ, H.RD_AMOUNT_ADJ, H.RECD_AMOUNT
FROM dbo.INVOICE_HEADER H
WHERE H.STATUS IN ('FINAL', 'FINALISED')
  AND H.INV_DATE >= @SyncFromDate
  AND NOT EXISTS (SELECT 1 FROM dbo.FINANCE_SYNC_OUTBOX O
                  WHERE O.SOURCE_EVENT_ID = CONCAT('INVOICE-', H.GKEY, '-FINAL'))
  AND NOT EXISTS (SELECT 1 FROM FinanceTracker.dbo.FIN_DOCUMENT D
                  WHERE D.SOURCE_SYSTEM = 'INVENTRY'
                    AND D.SOURCE_EVENT_ID COLLATE DATABASE_DEFAULT = CONCAT('INVOICE-', H.GKEY, '-FINAL'))
ORDER BY H.INV_DATE;

SELECT 'B4' AS [CHECK], D.DOCUMENT_TYPE, D.DOCUMENT_NO, T.TRANSACTION_DATE, T.AMOUNT, T.SUSPENSE_REASON
FROM FinanceTracker.dbo.FIN_DOCUMENT D
JOIN FinanceTracker.dbo.FIN_TRANSACTION T ON T.DOCUMENT_GKEY = D.GKEY
WHERE D.SOURCE_SYSTEM = 'INVENTRY' AND T.IS_SUSPENSE = 1 AND T.STATUS = 'POSTED'
ORDER BY T.TRANSACTION_DATE;

SELECT
    CASE WHEN SYNC_STATUS IS NOT NULL THEN 'C3' WHEN MANUAL_MATCH > 0 THEN 'C2' ELSE 'C1' END AS [CHECK],
    A.VOUCHER_NBR, A.MOVED_ON, A.VOUCHER_TYPE, A.MODE, A.AMOUNT, C.CUSTOMER_NAME, C.MOBILE_NBR,
    A.REF_DOC_NBR AS ORDER_OR_REF, A.SYNC_STATUS, A.MANUAL_MATCH AS POSSIBLE_HAND_ENTRIES
FROM @Advance A
LEFT JOIN dbo.ORG_CUSTOMER C ON C.GKEY = A.CUST_GKEY
WHERE A.IN_FINANCE = 0
ORDER BY [CHECK], A.MOVED_ON, A.VOUCHER_NBR;

SELECT 'C4' AS [CHECK], V.VOUCHER_NBR, CAST(V.VOUCHER_DATE AS date) AS VOUCHER_DATE, V.MODE, V.TRANS_AMOUNT, V.REF_DOC_NBR
FROM dbo.VOUCHER V
WHERE UPPER(LTRIM(RTRIM(V.VOUCHER_TYPE))) = 'ADVANCE'
  AND LTRIM(RTRIM(V.TRANS_TYPE)) = 'Receipt'
  AND V.VOUCHER_DATE >= @AdvanceFromDate
ORDER BY V.VOUCHER_DATE;

-- For comparing with C2: every hand entry of advance / RD money in FinanceTracker.
SELECT 'C5' AS [CHECK], T.TRANSACTION_DATE, T.TRANSACTION_NO, C.CATEGORY_CODE, M.MODE_CODE, T.AMOUNT, T.DESCRIPTION
FROM FinanceTracker.dbo.FIN_TRANSACTION T
JOIN FinanceTracker.dbo.TRANSACTION_CATEGORY C ON C.GKEY = T.CATEGORY_GKEY
JOIN FinanceTracker.dbo.PAYMENT_MODE M ON M.GKEY = T.PAYMENT_MODE_GKEY
WHERE T.IS_MANUAL_ENTRY = 1 AND T.STATUS = 'POSTED'
  AND C.CATEGORY_CODE IN ('ADVANCE RECEIPT', 'RD RECEIPT', 'ADVANCE_REFUND', 'REFUND')
ORDER BY T.TRANSACTION_DATE;

SELECT
    CASE WHEN L.IMPORTED = 1 THEN 'D3'
         WHEN L.USED_VOUCHERS <> L.USED_AR_RECEIPTS AND L.RECEIVED > L.USED_VOUCHERS THEN 'D1 + D2'
         WHEN L.USED_VOUCHERS <> L.USED_AR_RECEIPTS THEN 'D2'
         WHEN L.RECEIVED > L.USED_AR_RECEIPTS THEN 'D1'
         ELSE 'Nothing left' END AS [CHECK],
    C.CUSTOMER_NAME, C.MOBILE_NBR, L.RECEIVED,
    L.USED_AR_RECEIPTS AS USED_PER_RECEIPT_LINES,
    L.USED_VOUCHERS AS USED_PER_VOUCHERS,
    L.RECEIVED - CASE WHEN L.USED_VOUCHERS > L.USED_AR_RECEIPTS THEN L.USED_VOUCHERS ELSE L.USED_AR_RECEIPTS END AS LEFT_AFTER_HIGHER_USED,
    L.VOUCHER_NBRS
FROM @Legacy L
LEFT JOIN dbo.ORG_CUSTOMER C ON C.GKEY = L.CUST_GKEY
ORDER BY [CHECK], C.CUSTOMER_NAME;

SELECT 'E1' AS [CHECK], A.ACCOUNT_NBR, A.ACCOUNT_TYPE, C.CUSTOMER_NAME, A.BALANCE_AMOUNT,
       ISNULL(X.LEDGER_TOTAL, 0) AS LEDGER_TOTAL
FROM dbo.CUSTOMER_ADVANCE_ACCOUNT A
OUTER APPLY (SELECT SUM(L.AMOUNT) AS LEDGER_TOTAL FROM dbo.ADVANCE_LEDGER L
             WHERE L.ADVANCE_ACCOUNT_GKEY = A.GKEY) X
LEFT JOIN dbo.ORG_CUSTOMER C ON C.GKEY = A.CUST_GKEY
WHERE A.BALANCE_AMOUNT <> ISNULL(X.LEDGER_TOTAL, 0);

SELECT 'E2' AS [CHECK], V.VOUCHER_NBR, V.VOUCHER_DATE, V.TRANS_DATE, V.MODE, V.TRANS_AMOUNT, V.REF_DOC_NBR
FROM dbo.VOUCHER V
JOIN dbo.CUSTOMER_ORDER CO ON CO.GKEY = V.REF_DOC_GKEY AND CO.ORDER_NBR = V.REF_DOC_NBR
WHERE V.VOUCHER_DATE IS NULL OR V.TRANS_DATE IS NULL;
