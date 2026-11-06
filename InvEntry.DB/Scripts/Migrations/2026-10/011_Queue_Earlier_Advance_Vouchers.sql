/*
    Queues advance / RD vouchers saved before InvEntry sent them to FinanceTracker.
    New vouchers are queued automatically; this is only for the earlier ones.

    CHECK FIRST: advance money already entered by hand in FinanceTracker must NOT be
    queued, or it is counted twice. List those vouchers in ExcludeVouchers. Grids C2 and
    C5 of Check_Advance_Finance_Pending.sql help find them. A date in a closed day posts
    to FinanceTracker Suspense.

    Requires FinanceTracker migration 018. Safe to rerun: a voucher is queued only once.

    Variables:
      FromDate         first voucher date to include, e.g. 2026-11-06
      ExcludeVouchers  voucher numbers to skip, separated by ; with no spaces, or NONE
      Apply            0 = preview only, 1 = queue
      OrgGkey, LocationGkey   as in the InvEntry API's FinanceTracker settings

    Preview first:
      sqlcmd -S <server> -d mijms -E -C -b -i 011_Queue_Earlier_Advance_Vouchers.sql
             -v FromDate="2026-11-06" ExcludeVouchers="Adv-00005;Adv-00004" OrgGkey=1 LocationGkey=1 Apply=0

    Then run the same command with Apply=1.
*/
USE [mijms];
GO

SET NOCOUNT ON;
SET XACT_ABORT ON;

DECLARE
    @FromDate date = '$(FromDate)',
    @ExcludeVouchers varchar(max) = '$(ExcludeVouchers)',
    @OrgGkey int = $(OrgGkey),
    @LocationGkey int = $(LocationGkey),
    @Apply bit = $(Apply);

DECLARE @Excluded TABLE (VOUCHER_NBR varchar(50) PRIMARY KEY);

INSERT @Excluded
SELECT DISTINCT LTRIM(RTRIM(value))
FROM STRING_SPLIT(REPLACE(@ExcludeVouchers, ';', ','), ',')
WHERE LTRIM(RTRIM(value)) NOT IN ('', 'NONE');

-- A mistyped number would silently queue the voucher it was meant to skip.
DECLARE @Unknown varchar(max) =
    (SELECT STRING_AGG(E.VOUCHER_NBR, ', ')
     FROM @Excluded E
     WHERE NOT EXISTS (SELECT 1 FROM dbo.VOUCHER V
                       WHERE LTRIM(RTRIM(V.VOUCHER_NBR)) = E.VOUCHER_NBR));

IF @Unknown IS NOT NULL
BEGIN
    DECLARE @UnknownMessage varchar(1000) = LEFT(CONCAT('Nothing queued. Vouchers not found: ', @Unknown), 1000);
    ;THROW 51030, @UnknownMessage, 1;
END;

DECLARE @Candidate TABLE (
    GKEY int PRIMARY KEY,
    DocumentNo varchar(60) NOT NULL,
    MovedOn date NOT NULL,
    TRANS_AMOUNT decimal(18, 2) NULL,
    VoucherType varchar(50) NULL,
    TRANS_DESC varchar(500) NULL,
    Direction varchar(3) NOT NULL,
    PaymentGroup varchar(10) NULL,
    IsExcluded bit NOT NULL
);

INSERT @Candidate
SELECT
    V.GKEY,
    COALESCE(NULLIF(LTRIM(RTRIM(V.VOUCHER_NBR)), ''), CONCAT('V-', V.GKEY)),
    CAST(COALESCE(V.TRANS_DATE, V.VOUCHER_DATE) AS date),
    V.TRANS_AMOUNT,
    LTRIM(RTRIM(V.VOUCHER_TYPE)),
    V.TRANS_DESC,
    CASE WHEN LTRIM(RTRIM(V.TRANS_TYPE)) = 'Payment' THEN 'OUT' ELSE 'IN' END,
    CASE
        WHEN UPPER(LTRIM(RTRIM(V.MODE))) = 'CASH' THEN 'CASH'
        WHEN UPPER(LTRIM(RTRIM(V.MODE))) IN
            ('UPI','BANK SCANNER','BANK','BANK TRANSFER','CARD','CREDIT CARD','DEBIT CARD','CHEQUE',
             'GPAY','PHONEPE','RTGS','NEFT','IMPS','WIRE TRANSFER','MSWIPE') THEN 'NON_CASH'
    END,
    CASE WHEN EXISTS (SELECT 1 FROM @Excluded E WHERE E.VOUCHER_NBR = LTRIM(RTRIM(V.VOUCHER_NBR))) THEN 1 ELSE 0 END
FROM dbo.VOUCHER V
WHERE COALESCE(V.TRANS_DATE, V.VOUCHER_DATE) >= @FromDate
  AND ((LTRIM(RTRIM(V.TRANS_TYPE)) = 'Receipt'
        AND UPPER(LTRIM(RTRIM(V.VOUCHER_TYPE))) IN ('ADVANCE RECEIPT', 'RECURRING DEPOSIT'))
    OR (LTRIM(RTRIM(V.TRANS_TYPE)) = 'Payment'
        AND UPPER(LTRIM(RTRIM(V.VOUCHER_TYPE))) = 'ADVANCE REFUND'))
  AND NOT EXISTS (
      SELECT 1 FROM dbo.FINANCE_SYNC_OUTBOX O
      WHERE O.SOURCE_EVENT_ID = CONCAT('VOUCHER-', V.GKEY, '-ADVANCE'));

SELECT
    CASE WHEN C.IsExcluded = 1 THEN 'SKIPPED' WHEN @Apply = 1 THEN 'QUEUED' ELSE 'WOULD QUEUE' END AS OUTCOME,
    C.DocumentNo AS VOUCHER_NBR, C.MovedOn AS VOUCHER_DATE, C.VoucherType AS VOUCHER_TYPE,
    C.Direction AS DIRECTION, C.TRANS_AMOUNT AS AMOUNT,
    CASE WHEN C.PaymentGroup IS NULL THEN 'Mode cannot post: will need correction' ELSE '' END AS NOTE
FROM @Candidate C
ORDER BY OUTCOME, C.MovedOn, C.DocumentNo;

IF @Apply = 0
BEGIN
    PRINT 'Preview only. Run with Apply=1 to queue.';
    RETURN;
END;

INSERT dbo.FINANCE_SYNC_OUTBOX
    (EVENT_TYPE, SOURCE_TYPE, SOURCE_GKEY, SOURCE_EVENT_ID, DOCUMENT_NO, DOCUMENT_DATE,
     PAYLOAD, STATUS, RETRY_COUNT, CREATED_ON)
SELECT
    'FINANCIAL_DOCUMENT', 'ADVANCE', A.GKEY, CONCAT('VOUCHER-', A.GKEY, '-ADVANCE'),
    A.DocumentNo, A.MovedOn,
    (SELECT
        @OrgGkey AS orgGkey,
        @LocationGkey AS locationGkey,
        'INVENTRY' AS sourceSystem,
        CONCAT('VOUCHER-', A.GKEY, '-ADVANCE') AS sourceEventId,
        'ADVANCE' AS documentType,
        A.DocumentNo AS documentNo,
        CONVERT(char(10), A.MovedOn, 23) AS documentDate,
        A.TRANS_AMOUNT AS documentAmount,
        'VOUCHER' AS sourceDocumentType,
        A.DocumentNo AS sourceDocumentNo,
        CONCAT('InvEntry ', A.VoucherType, ' ', A.DocumentNo) AS description,
        JSON_QUERY(COALESCE(
            (SELECT
                A.Direction AS direction,
                A.PaymentGroup AS paymentGroup,
                A.TRANS_AMOUNT AS amount,
                A.TRANS_DESC AS description,
                CONVERT(varchar(20), A.GKEY) AS sourceReference
             WHERE A.PaymentGroup IS NOT NULL
             FOR JSON PATH), '[]')) AS movements
     FOR JSON PATH, WITHOUT_ARRAY_WRAPPER),
    'PENDING', 0, SYSDATETIME()
FROM @Candidate A
WHERE A.IsExcluded = 0;
GO
