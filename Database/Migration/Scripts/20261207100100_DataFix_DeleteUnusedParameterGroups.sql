-- ============================================================
-- Data fix: delete 19 unused legacy parameter groups (every row, both languages, active or not):
--   Appraisal_Indicator, Block_Facilities, Block_Utilities, Condo_PublicUtility, Condo_RoadSurface, Condo_Roof, CondoCondition,
--   ExAC_Decision, ExAD_Decision, ExAE_Decision, ExAS_Decision, ExAV_Decision, Meeting_MoreOptions, NR_Decision,
--   Profit Rent_Market Rental Fee, ProjectLand_Eviction, SaleAdj_CompareVal, Sec_ReleaseRoutebackDecision, Tower_RoadSurface
--
-- A group is kept if an admin pointed an appraisal.MarketComparableFactors.ParameterGroup at it (the only column storing group names).
--
-- The 15 non-condo groups are not referenced by code or views. Condo_RoadSurface, Condo_PublicUtility, Condo_Roof and CondoCondition
-- were only read by the 360 view; the condo form saved with Condo_RoadSurface until 2026-07-10 (FE de2527e07) and with Condo_Roof,
-- Condo_PublicUtility and CondoCondition until 2026-03-23 (FE acda2be46). Codes mean different things in the plain groups
-- (CondoCondition 01-05 match BuildingCondition). No remap is shipped on purpose: only pre-PRD UAT/SIT test data has the old codes.
-- MUST SHIP IN THE SAME RELEASE AS FE PR immortalgky/collateral-appraisal-system-app#603 (switches the 360 view to the plain groups),
-- or the 360 view loses its options.
--
-- parameter.Parameters has no foreign keys pointing at it. Replay-safe: a second run matches nothing. One batch.
--
-- NOTE: CachedParameterRepository is an in-memory cache with a 1 hour absolute expiry; only writes made through the
-- repository evict it, so restart the API after running this script or each instance serves the old rows until it expires.
-- ============================================================
SET NOCOUNT ON;

DELETE FROM parameter.Parameters
WHERE  [group] IN (
        N'Appraisal_Indicator', N'Block_Facilities', N'Block_Utilities', N'Condo_PublicUtility', N'Condo_RoadSurface',
        N'Condo_Roof', N'CondoCondition', N'ExAC_Decision', N'ExAD_Decision', N'ExAE_Decision', N'ExAS_Decision',
        N'ExAV_Decision', N'Meeting_MoreOptions', N'NR_Decision', N'Profit Rent_Market Rental Fee', N'ProjectLand_Eviction',
        N'SaleAdj_CompareVal', N'Sec_ReleaseRoutebackDecision', N'Tower_RoadSurface')
  AND  [group] NOT IN (SELECT ParameterGroup FROM appraisal.MarketComparableFactors WHERE ParameterGroup IS NOT NULL);

SELECT @@ROWCOUNT AS UnusedParameterRowsDeleted;
GO
