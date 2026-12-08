CREATE OR ALTER VIEW collateral.vw_BlockReappraisalDueList AS
-- The list's two tabs: Pending (due) and Deleted (marked "reappraisal not required").
-- Consumed rows (a request was raised) are left out.
SELECT
    brd.CollateralMasterId,
    brd.OldAppraisalNumber,
    brd.ProjectName,
    brd.ProjectType,
    brd.ProjectSellingPrice,
    -- Live counts from the project's latest book, not the BlockReappraisalDue snapshot: sale status is
    -- maintained on the book (appraisal.ProjectUnits), and the snapshot was taken from the collateral copy.
    book.TotalUnits,
    book.RemainingUnits,
    brd.LastAppraisedDate,
    brd.DueDate,
    brd.Status,
    -- Server-local (Bangkok) today via GETDATE(), never UTC — matches the bank calendar.
    -- Negative when the due date has already passed (overdue).
    DATEDIFF(DAY, CAST(GETDATE() AS date), brd.DueDate) AS RemainingDay,
    brd.NotRequiredRemark
FROM collateral.BlockReappraisalDue brd
-- Latest book = the appraisal of the newest engagement; the same rule BlockReappraisalJob uses for
-- OldAppraisalNumber / LastAppraisedDate, so the counts belong to the appraisal shown in the row.
OUTER APPLY (
    SELECT TOP 1 e.AppraisalId
    FROM collateral.CollateralEngagements e
    WHERE e.CollateralMasterId = brd.CollateralMasterId
    ORDER BY e.AppraisalDate DESC, e.CreatedAt DESC, e.Id DESC
) le
OUTER APPLY (
    SELECT COUNT(pu.Id)                                          AS TotalUnits,
           COUNT(pu.Id) - ISNULL(SUM(CAST(pu.IsSold AS int)), 0) AS RemainingUnits
    FROM appraisal.Projects p
    JOIN appraisal.ProjectUnits pu ON pu.ProjectId = p.Id
    WHERE p.AppraisalId = le.AppraisalId
) book
WHERE brd.Status IN ('Pending', 'Deleted');
