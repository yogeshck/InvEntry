/*
Changes data: no (read-only).
Re-runnable: yes.
*/
/* ============================================================================
   DISCOVERY (read-only) - run on mijms and on FinanceTracker before deleting.
   Lists every foreign key that points at the tables a delete touches, so no
   child table is missed. Nothing is changed.
   ============================================================================ */

-- ---- mijms (InvEntry) ----
USE [mijms];
GO
SELECT
    OBJECT_SCHEMA_NAME(fk.referenced_object_id) + '.' + OBJECT_NAME(fk.referenced_object_id) AS ReferencedTable,
    OBJECT_SCHEMA_NAME(fk.parent_object_id)     + '.' + OBJECT_NAME(fk.parent_object_id)     AS ChildTable,
    fk.name                                     AS ForeignKeyName,
    COL_NAME(fkc.parent_object_id, fkc.parent_column_id)     AS ChildColumn,
    COL_NAME(fkc.referenced_object_id, fkc.referenced_column_id) AS ReferencedColumn,
    fk.delete_referential_action_desc           AS OnDelete
FROM sys.foreign_keys fk
JOIN sys.foreign_key_columns fkc ON fkc.constraint_object_id = fk.object_id
WHERE fk.referenced_object_id IN (
        OBJECT_ID(N'dbo.INVOICE_HEADER'),
        OBJECT_ID(N'dbo.VOUCHER'))
ORDER BY ReferencedTable, ChildTable, ForeignKeyName;
GO

-- Same list, reduced to child table names (use this to build the delete order).
SELECT
    OBJECT_NAME(fk.parent_object_id) AS ChildTable,
    fk.name                          AS ForeignKeyName,
    OBJECT_NAME(fk.referenced_object_id) AS ReferencedTable
FROM sys.foreign_keys fk
WHERE fk.referenced_object_id IN (OBJECT_ID(N'dbo.INVOICE_HEADER'), OBJECT_ID(N'dbo.VOUCHER'));
GO

-- ---- FinanceTracker ----
USE [FinanceTracker];
GO
SELECT
    OBJECT_NAME(fk.referenced_object_id) AS ReferencedTable,
    OBJECT_NAME(fk.parent_object_id)     AS ChildTable,
    fk.name                              AS ForeignKeyName,
    fk.delete_referential_action_desc    AS OnDelete
FROM sys.foreign_keys fk
WHERE fk.referenced_object_id IN (
        OBJECT_ID(N'dbo.FIN_DOCUMENT'),
        OBJECT_ID(N'dbo.FIN_TRANSACTION'),
        OBJECT_ID(N'dbo.FIN_SYNC_INVOICE_LOG'))
ORDER BY ReferencedTable, ChildTable;
GO
