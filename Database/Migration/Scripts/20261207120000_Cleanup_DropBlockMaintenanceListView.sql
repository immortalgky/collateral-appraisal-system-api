-- ============================================================
-- Drop collateral.vw_BlockMaintenanceList
-- Schema: collateral
--
-- Block Unit Maintenance moved from collateral.ProjectUnits to the appraisal book
-- (appraisal.ProjectUnits + appraisal.ProjectUnitOverrides), so the Collateral endpoints that read this
-- view are gone. Deleting the .sql file from Database/Scripts/Views does NOT drop anything: DbUp tracks
-- repeatable scripts by name and checksum, so a script that disappears is simply never run again and the
-- view lingers. Same reasoning as 20260827090000_Cleanup_RetireRegulatoryV1V2.sql.
--
-- Idempotent; DbUp journals it once per database anyway.
-- ============================================================
DROP VIEW IF EXISTS collateral.vw_BlockMaintenanceList;
PRINT 'Dropped collateral.vw_BlockMaintenanceList (if any).';
GO
