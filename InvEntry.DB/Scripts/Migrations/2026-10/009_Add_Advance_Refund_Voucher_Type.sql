/*
    Adds the VOUCHER_TYPES row that numbers advance refund vouchers
    (api/AdvanceAccount/refund). Until it exists, the refund screen reports
    "Voucher type 'Advance Refund' is not configured."

    Numbering settings follow 'Advance Receipt'. The voucher category follows
    'Refund' when that row exists. Safe to rerun.
*/
USE [mijms];
GO

SET NOCOUNT ON;
SET XACT_ABORT ON;

BEGIN TRANSACTION;

IF NOT EXISTS (SELECT 1 FROM dbo.VOUCHER_TYPES WHERE DOCUMENT_TYPE = 'Advance Refund')
BEGIN
    -- GKEY is not an identity column.
    INSERT dbo.VOUCHER_TYPES (
        GKEY, DOCUMENT_TYPE, ABBREVIATION, MTBL_VOUCHER_TYPE_GKEY, LAST_USED_NUMBER,
        IS_TAXABLE, DOC_NBR_METHOD, DOC_NBR_LENGTH, DOC_NBR_PREFILL, DOC_NBR_PREFIX,
        IS_ACTIVE, USED_FOR)
    SELECT
        (SELECT ISNULL(MAX(GKEY), 0) + 1 FROM dbo.VOUCHER_TYPES WITH (UPDLOCK, HOLDLOCK)),
        'Advance Refund', 'Pay Adv',
        COALESCE(R.MTBL_VOUCHER_TYPE_GKEY, A.MTBL_VOUCHER_TYPE_GKEY), 0,
        0, ISNULL(A.DOC_NBR_METHOD, 'AUTO'), ISNULL(A.DOC_NBR_LENGTH, 5), ISNULL(A.DOC_NBR_PREFILL, '0'),
        CASE WHEN EXISTS (SELECT 1 FROM dbo.VOUCHER_TYPES WHERE DOC_NBR_PREFIX = 'ARF-') THEN 'ADVRF-' ELSE 'ARF-' END,
        1, 'Accounting'
    FROM (SELECT 1 AS X) D
    LEFT JOIN dbo.VOUCHER_TYPES A ON A.DOCUMENT_TYPE = 'Advance Receipt'
    LEFT JOIN dbo.VOUCHER_TYPES R ON R.DOCUMENT_TYPE = 'Refund';
END;

COMMIT TRANSACTION;
GO

SELECT DOCUMENT_TYPE, ABBREVIATION, DOC_NBR_PREFIX, DOC_NBR_LENGTH, LAST_USED_NUMBER, IS_ACTIVE
FROM dbo.VOUCHER_TYPES
WHERE DOCUMENT_TYPE = 'Advance Refund';
GO
