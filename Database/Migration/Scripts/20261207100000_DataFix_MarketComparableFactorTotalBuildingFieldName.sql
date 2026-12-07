-- ============================================================
-- Data fix: market comparable factor 34 (EN 'Total Building', TH 'จํานวนอาคาร') was seeded with an empty FieldName
-- (20260317002400_SeedData_MarketComparable.sql). The subject column of the comparison grid reads property[FieldName] from
-- the property-detail JSON; there is no such key for the number of buildings, so the frontend computes 'totalBuilding'
-- (the count of B / LB / LSB / LS properties in the group) and needs the factor to point at it.
-- (The seed spells the Thai name with the decomposed sara am: U+0E4D + U+0E32, not the precomposed U+0E33.)
--
-- Deploy together with the FE buildGroupSubject change (same release) - without it the factor 34 subject cell becomes
-- read-only and blank.
--
-- Sets FieldName = 'totalBuilding' for FactorCode '34' ONLY where it is still empty or NULL, so a value an admin set
-- is never overwritten. FieldName is NOT NULL, so the IS NULL branch is dead; kept as a harmless guard. Replay-safe: after the first run no row matches.
-- ============================================================
SET NOCOUNT ON;

UPDATE appraisal.MarketComparableFactors
SET    FieldName = N'totalBuilding'
WHERE  FactorCode = N'34'
  AND (FieldName IS NULL OR LTRIM(RTRIM(FieldName)) = N'');

SELECT @@ROWCOUNT AS TotalBuildingFieldNamesSet;
GO
