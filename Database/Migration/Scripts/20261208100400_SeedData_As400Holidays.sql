-- ============================================================
-- CA: Load workflow.Holidays from AS400 extract CALDRN.txt
-- 62 rows. Replaces ALL existing rows. Values are trimmed; codes are kept as in the file (unpadded).
-- No FKs reference this table.
-- Idempotent: delete + insert in one transaction. DbUp journals the file once per database.
-- Only Mon-Fri dates in 2025-2030 are loaded; Sat/Sun are handled in code (BusinessTimeCalculator).
-- ============================================================
SET NOCOUNT ON;
SET XACT_ABORT ON;
SET QUOTED_IDENTIFIER ON; -- needed by the filtered unique index on auth.Officers (sqlcmd defaults to OFF)

BEGIN TRAN;

DELETE FROM workflow.Holidays;

INSERT INTO workflow.Holidays (Id, [Date], Description, [Year], CreatedAt, CreatedBy) VALUES
(NEWID(), '2025-01-01', N'วันหยุดธนาคาร', 2025, SYSDATETIME(), N'SYSTEM'),
(NEWID(), '2025-02-12', N'วันหยุดธนาคาร', 2025, SYSDATETIME(), N'SYSTEM'),
(NEWID(), '2025-02-19', N'วันหยุดธนาคาร', 2025, SYSDATETIME(), N'SYSTEM'),
(NEWID(), '2025-04-07', N'วันหยุดธนาคาร', 2025, SYSDATETIME(), N'SYSTEM'),
(NEWID(), '2025-04-14', N'วันหยุดธนาคาร', 2025, SYSDATETIME(), N'SYSTEM'),
(NEWID(), '2025-04-15', N'วันหยุดธนาคาร', 2025, SYSDATETIME(), N'SYSTEM'),
(NEWID(), '2025-05-01', N'วันหยุดธนาคาร', 2025, SYSDATETIME(), N'SYSTEM'),
(NEWID(), '2025-05-05', N'วันหยุดธนาคาร', 2025, SYSDATETIME(), N'SYSTEM'),
(NEWID(), '2025-05-12', N'วันหยุดธนาคาร', 2025, SYSDATETIME(), N'SYSTEM'),
(NEWID(), '2025-07-10', N'วันหยุดธนาคาร', 2025, SYSDATETIME(), N'SYSTEM'),
(NEWID(), '2025-07-28', N'วันหยุดธนาคาร', 2025, SYSDATETIME(), N'SYSTEM'),
(NEWID(), '2025-10-13', N'วันหยุดธนาคาร', 2025, SYSDATETIME(), N'SYSTEM'),
(NEWID(), '2025-10-23', N'วันหยุดธนาคาร', 2025, SYSDATETIME(), N'SYSTEM'),
(NEWID(), '2025-12-05', N'วันหยุดธนาคาร', 2025, SYSDATETIME(), N'SYSTEM'),
(NEWID(), '2025-12-10', N'วันหยุดธนาคาร', 2025, SYSDATETIME(), N'SYSTEM'),
(NEWID(), '2025-12-31', N'วันหยุดธนาคาร', 2025, SYSDATETIME(), N'SYSTEM'),
(NEWID(), '2026-01-01', N'วันหยุดธนาคาร', 2026, SYSDATETIME(), N'SYSTEM'),
(NEWID(), '2026-03-03', N'วันหยุดธนาคาร', 2026, SYSDATETIME(), N'SYSTEM'),
(NEWID(), '2026-04-06', N'วันหยุดธนาคาร', 2026, SYSDATETIME(), N'SYSTEM'),
(NEWID(), '2026-04-13', N'วันหยุดธนาคาร', 2026, SYSDATETIME(), N'SYSTEM'),
(NEWID(), '2026-04-14', N'วันหยุดธนาคาร', 2026, SYSDATETIME(), N'SYSTEM'),
(NEWID(), '2026-04-15', N'วันหยุดธนาคาร', 2026, SYSDATETIME(), N'SYSTEM'),
(NEWID(), '2026-05-01', N'วันหยุดธนาคาร', 2026, SYSDATETIME(), N'SYSTEM'),
(NEWID(), '2026-05-04', N'วันหยุดธนาคาร', 2026, SYSDATETIME(), N'SYSTEM'),
(NEWID(), '2026-06-03', N'วันหยุดธนาคาร', 2026, SYSDATETIME(), N'SYSTEM'),
(NEWID(), '2026-07-28', N'วันหยุดธนาคาร', 2026, SYSDATETIME(), N'SYSTEM'),
(NEWID(), '2026-08-12', N'วันหยุดธนาคาร', 2026, SYSDATETIME(), N'SYSTEM'),
(NEWID(), '2026-10-13', N'วันหยุดธนาคาร', 2026, SYSDATETIME(), N'SYSTEM'),
(NEWID(), '2026-10-16', N'วันหยุดธนาคาร', 2026, SYSDATETIME(), N'SYSTEM'),
(NEWID(), '2026-10-23', N'วันหยุดธนาคาร', 2026, SYSDATETIME(), N'SYSTEM'),
(NEWID(), '2026-12-07', N'วันหยุดธนาคาร', 2026, SYSDATETIME(), N'SYSTEM'),
(NEWID(), '2026-12-10', N'วันหยุดธนาคาร', 2026, SYSDATETIME(), N'SYSTEM'),
(NEWID(), '2026-12-31', N'วันหยุดธนาคาร', 2026, SYSDATETIME(), N'SYSTEM'),
(NEWID(), '2027-01-01', N'วันหยุดธนาคาร', 2027, SYSDATETIME(), N'SYSTEM'),
(NEWID(), '2027-04-06', N'วันหยุดธนาคาร', 2027, SYSDATETIME(), N'SYSTEM'),
(NEWID(), '2027-04-13', N'วันหยุดธนาคาร', 2027, SYSDATETIME(), N'SYSTEM'),
(NEWID(), '2027-04-14', N'วันหยุดธนาคาร', 2027, SYSDATETIME(), N'SYSTEM'),
(NEWID(), '2027-04-15', N'วันหยุดธนาคาร', 2027, SYSDATETIME(), N'SYSTEM'),
(NEWID(), '2027-05-03', N'วันหยุดธนาคาร', 2027, SYSDATETIME(), N'SYSTEM'),
(NEWID(), '2027-05-04', N'วันหยุดธนาคาร', 2027, SYSDATETIME(), N'SYSTEM'),
(NEWID(), '2027-06-03', N'วันหยุดธนาคาร', 2027, SYSDATETIME(), N'SYSTEM'),
(NEWID(), '2027-07-28', N'วันหยุดธนาคาร', 2027, SYSDATETIME(), N'SYSTEM'),
(NEWID(), '2027-08-12', N'วันหยุดธนาคาร', 2027, SYSDATETIME(), N'SYSTEM'),
(NEWID(), '2027-10-13', N'วันหยุดธนาคาร', 2027, SYSDATETIME(), N'SYSTEM'),
(NEWID(), '2027-10-25', N'วันหยุดธนาคาร', 2027, SYSDATETIME(), N'SYSTEM'),
(NEWID(), '2027-12-06', N'วันหยุดธนาคาร', 2027, SYSDATETIME(), N'SYSTEM'),
(NEWID(), '2027-12-10', N'วันหยุดธนาคาร', 2027, SYSDATETIME(), N'SYSTEM'),
(NEWID(), '2027-12-31', N'วันหยุดธนาคาร', 2027, SYSDATETIME(), N'SYSTEM'),
(NEWID(), '2028-01-03', N'วันหยุดธนาคาร', 2028, SYSDATETIME(), N'SYSTEM'),
(NEWID(), '2028-04-06', N'วันหยุดธนาคาร', 2028, SYSDATETIME(), N'SYSTEM'),
(NEWID(), '2028-04-13', N'วันหยุดธนาคาร', 2028, SYSDATETIME(), N'SYSTEM'),
(NEWID(), '2028-04-14', N'วันหยุดธนาคาร', 2028, SYSDATETIME(), N'SYSTEM'),
(NEWID(), '2028-05-01', N'วันหยุดธนาคาร', 2028, SYSDATETIME(), N'SYSTEM'),
(NEWID(), '2028-05-04', N'วันหยุดธนาคาร', 2028, SYSDATETIME(), N'SYSTEM'),
(NEWID(), '2028-06-05', N'วันหยุดธนาคาร', 2028, SYSDATETIME(), N'SYSTEM'),
(NEWID(), '2028-07-28', N'วันหยุดธนาคาร', 2028, SYSDATETIME(), N'SYSTEM'),
(NEWID(), '2028-08-14', N'วันหยุดธนาคาร', 2028, SYSDATETIME(), N'SYSTEM'),
(NEWID(), '2028-10-13', N'วันหยุดธนาคาร', 2028, SYSDATETIME(), N'SYSTEM'),
(NEWID(), '2028-10-23', N'วันหยุดธนาคาร', 2028, SYSDATETIME(), N'SYSTEM'),
(NEWID(), '2028-12-05', N'วันหยุดธนาคาร', 2028, SYSDATETIME(), N'SYSTEM'),
(NEWID(), '2028-12-11', N'วันหยุดธนาคาร', 2028, SYSDATETIME(), N'SYSTEM'),
(NEWID(), '2029-06-15', N'วันหยุดธนาคาร', 2029, SYSDATETIME(), N'SYSTEM');

COMMIT;
