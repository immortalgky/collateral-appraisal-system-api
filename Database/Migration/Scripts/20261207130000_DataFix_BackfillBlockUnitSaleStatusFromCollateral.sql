-- ============================================================
-- Data fix: block unit sale status (IsSold / PurchaseBy / LoanBankName) moves from collateral.ProjectUnits into the
-- appraisal book (appraisal.ProjectUnits), where Block Unit Maintenance now edits it. Until now the old Block Unit
-- Maintenance screen wrote it to the collateral master, so the books carry the status as it was at completion and the
-- master carries whatever the screen set afterwards. This copies the master's current status into the book.
--
-- Which book: CollateralMasterUpsertService.UpsertProjectAsync replaces the master's whole unit set (ProjectDetail.
-- ReplaceUnits) from the appraisal it just completed, copying SequenceNumber, room, plot, tower and registration number
-- 1:1 (MapProjectUnits). So the master's units belong to the master's LATEST engagement's appraisal — the same rule
-- vw_BlockReappraisalDueList and BlockReappraisalJob use (AppraisalDate DESC, CreatedAt DESC, Id DESC). Older books of the
-- same project are left alone: they are history, and a reappraisal seeds from the latest book only.
--
-- Match key: SequenceNumber AND room / plot / tower / registration number (null-safe). SequenceNumber alone is exact for
-- the copy, but the identity fields guard against a book whose units were corrected after completion, or a master that
-- an older appraisal replayed over — in those cases a unit is reported unmatched rather than given a neighbour's status.
-- A pair is also dropped when either side occurs more than once for the key (no way to tell which is which).
--
-- Every data shape: sold with Cash; sold with Loan + bank; sold with Loan and no bank (copied as is, SQL bypasses the
-- SetSaleInfo invariant); sold with no PurchaseBy (MarkSoldByReappraisal / MarkSold); a PurchaseBy that is neither Cash nor
-- Loan (stored as no method); unsold with stale PurchaseBy / bank (cleared, as SetSaleInfo does); Cash with a stale bank
-- (cleared). Masters with no engagement, a latest book without a project, or units that match nothing are listed at the end.
--
-- Idempotent and safe to replay: only rows whose values differ are updated, and a unit that already has a sale-status
-- entry in appraisal.ProjectUnitChangeHistory (someone maintained it in the new screen) is never touched, so a replay can
-- not undo their work. No history rows are written for this copy: there is no user to attribute it to.
-- Not in the EF migration on purpose (backfills never go inside a schema migration).
-- ============================================================
SET NOCOUNT ON;

-- 1. The latest book of every live PRJ master.
SELECT cm.Id AS CollateralMasterId, le.AppraisalId
INTO   #LatestBook
FROM   collateral.CollateralMasters cm
CROSS APPLY (
    SELECT TOP 1 e.AppraisalId
    FROM   collateral.CollateralEngagements e
    WHERE  e.CollateralMasterId = cm.Id
    ORDER BY e.AppraisalDate DESC, e.CreatedAt DESC, e.Id DESC
) le
WHERE  cm.CollateralType = 'PRJ'
  AND  cm.IsMaster = 1
  AND  cm.IsDeleted = 0;

-- 2. Collateral unit <-> book unit pairs (ids only: no string columns, so no temp-table collation to trip over).
SELECT cpu.Id AS CollateralUnitId, apu.Id AS AppraisalUnitId
INTO   #Pairs
FROM   #LatestBook lb
JOIN   appraisal.Projects ap       ON ap.AppraisalId = lb.AppraisalId
JOIN   appraisal.ProjectUnits apu  ON apu.ProjectId = ap.Id
JOIN   collateral.ProjectUnits cpu ON cpu.CollateralMasterId = lb.CollateralMasterId
                                  AND cpu.SequenceNumber = apu.SequenceNumber
                                  AND ISNULL(cpu.RoomNumber, N'')              = ISNULL(apu.RoomNumber, N'')
                                  AND ISNULL(cpu.PlotNumber, N'')              = ISNULL(apu.PlotNumber, N'')
                                  AND ISNULL(cpu.TowerName, N'')               = ISNULL(apu.TowerName, N'')
                                  AND ISNULL(cpu.CondoRegistrationNumber, N'') = ISNULL(apu.CondoRegistrationNumber, N'');

-- A key that matches more than one unit on either side cannot be paired safely.
;WITH counted AS (
    SELECT COUNT(*) OVER (PARTITION BY AppraisalUnitId)  AS PerBookUnit,
           COUNT(*) OVER (PARTITION BY CollateralUnitId) AS PerCollateralUnit
    FROM   #Pairs
)
DELETE FROM counted WHERE PerBookUnit > 1 OR PerCollateralUnit > 1;

-- 3. Copy the sale status, normalised the way ProjectUnit.SetSaleInfo would leave it.
UPDATE apu
SET    IsSold       = n.IsSold,
       PurchaseBy   = n.PurchaseBy,
       LoanBankName = n.LoanBankName,
       UpdatedAt    = GETDATE(),   -- server-local, never UTC
       UpdatedBy    = N'backfill'
FROM   #Pairs p
JOIN   appraisal.ProjectUnits apu  ON apu.Id = p.AppraisalUnitId
JOIN   collateral.ProjectUnits cpu ON cpu.Id = p.CollateralUnitId
CROSS APPLY (
    SELECT CAST(CASE WHEN cpu.IsSold = 1 THEN 1 ELSE 0 END AS bit) AS IsSold,
           CASE WHEN cpu.IsSold = 1 AND cpu.PurchaseBy = N'Cash' THEN N'Cash'
                WHEN cpu.IsSold = 1 AND cpu.PurchaseBy = N'Loan' THEN N'Loan'
           END AS PurchaseBy,
           CASE WHEN cpu.IsSold = 1 AND cpu.PurchaseBy = N'Loan'
                THEN LEFT(NULLIF(LTRIM(RTRIM(cpu.LoanBankName)), N''), 200)
           END AS LoanBankName
) n
WHERE  NOT EXISTS (
           SELECT 1 FROM appraisal.ProjectUnitChangeHistory h
           WHERE  h.ProjectUnitId = apu.Id AND h.Field IN (N'IsSold', N'PurchaseBy', N'LoanBankName'))
  AND (   apu.IsSold <> n.IsSold
       OR ISNULL(apu.PurchaseBy, N'')   <> ISNULL(n.PurchaseBy, N'')
       OR ISNULL(apu.LoanBankName, N'') <> ISNULL(n.LoanBankName, N''));

SELECT @@ROWCOUNT AS BookUnitsSaleStatusUpdated;

SELECT COUNT(*) AS PairedUnits FROM #Pairs;

-- 4. Collateral units that reached no book unit. Check these by hand before relying on the book for them.
SELECT cm.Id                AS CollateralMasterId,
       a.AppraisalNumber    AS LatestBookAppraisalNumber,
       CASE WHEN lb.CollateralMasterId IS NULL THEN N'MasterHasNoEngagement'
            WHEN ap.Id IS NULL                 THEN N'LatestBookHasNoProject'
            ELSE N'NoUniqueMatchingBookUnit'
       END                  AS Reason,
       cpu.SequenceNumber, cpu.TowerName, cpu.RoomNumber, cpu.PlotNumber,
       cpu.IsSold, cpu.PurchaseBy, cpu.LoanBankName
FROM   collateral.ProjectUnits cpu
JOIN   collateral.CollateralMasters cm ON cm.Id = cpu.CollateralMasterId
                                      AND cm.CollateralType = 'PRJ' AND cm.IsMaster = 1 AND cm.IsDeleted = 0
LEFT JOIN #LatestBook lb        ON lb.CollateralMasterId = cm.Id
LEFT JOIN appraisal.Appraisals a ON a.Id = lb.AppraisalId
LEFT JOIN appraisal.Projects ap  ON ap.AppraisalId = lb.AppraisalId
WHERE  NOT EXISTS (SELECT 1 FROM #Pairs p WHERE p.CollateralUnitId = cpu.Id)
ORDER BY cm.Id, cpu.SequenceNumber;

DROP TABLE #Pairs;
DROP TABLE #LatestBook;
GO
