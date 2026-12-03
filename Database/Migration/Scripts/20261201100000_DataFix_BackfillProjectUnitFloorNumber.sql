-- ============================================================
-- Data fix: block condo units now carry FloorNumber (the floor name as printed, nvarchar(10)) next to FloorLevel (the int that
-- used to be called Floor and still drives the floor-increment price). Units saved before FloorNumber existed have only the
-- level, so give them its text ("12" for level 12): every screen and the book read FloorNumber and no longer fall back.
--
-- Both ProjectUnits tables: appraisal.ProjectUnits (the working copy) and collateral.ProjectUnits (the master copy).
-- Only rows with FloorNumber NULL and a FloorLevel; a name someone already typed is never overwritten. Replay-safe: after the
-- first run no row matches. Not in the EF migration on purpose (backfills never go inside a schema migration).
-- ============================================================
SET NOCOUNT ON;

UPDATE appraisal.ProjectUnits
SET    FloorNumber = CAST(FloorLevel AS nvarchar(10))
WHERE  FloorNumber IS NULL
  AND  FloorLevel IS NOT NULL;

SELECT @@ROWCOUNT AS AppraisalProjectUnitFloorNumbersSet;

UPDATE collateral.ProjectUnits
SET    FloorNumber = CAST(FloorLevel AS nvarchar(10))
WHERE  FloorNumber IS NULL
  AND  FloorLevel IS NOT NULL;

SELECT @@ROWCOUNT AS CollateralProjectUnitFloorNumbersSet;
GO
