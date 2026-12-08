-- ============================================================
-- BLOCK_UNIT_MAINT_VIEW / BLOCK_UNIT_MAINT_EDIT permissions (Block Unit Maintenance on the appraisal book)
-- Schema: auth
--
-- The Block Unit Maintenance endpoints now enforce these codes by name (policies BlockUnitMaintenanceView and
-- BlockUnitMaintenanceEdit in AuthModule): reads need VIEW; saving, clearing an override and the Excel preview/upload
-- need EDIT. The C# seeder (AuthDataSeed) does not run outside Development, so this script is what puts the codes
-- and the grants on UAT/PRD. Names and descriptions mirror AuthDataSeed.SeedPermissionsAsync.
--
-- Grants: IntAdmin, the only role the seeder gives these two codes (AuthDataSeed, IntAdmin role), and Admin. Both roles
-- get permissions only when they are created (SeedRoleWithPermissionsAsync / SeedAdminRoleAsync are create-only), so an
-- existing role gets the new codes from here. Any other role is granted in the admin UI.
-- A database where the codes are already there (an earlier seeder run) is left unchanged.
--
-- Notes:
--   * auth.Permissions PK column is PermissionId; the code column is PermissionCode.
--   * AspNetRoles lives in the auth schema.
--   * The permissions claim is read when a user signs in: users already holding an IntAdmin session must sign in again.
--
-- Idempotent: every statement is guarded by a NOT EXISTS.
-- ============================================================

-- Stated explicitly like every auth seed script: production runs this through sqlcmd, whose
-- QUOTED_IDENTIFIER default is OFF (see 20260925120000_UpdateSeed_UngateMenuGroups.sql).
SET QUOTED_IDENTIFIER ON;
SET ANSI_NULLS ON;
GO

INSERT INTO auth.Permissions (PermissionId, PermissionCode, DisplayName, [Description], Module, CreatedAt)
SELECT NEWID(), v.PermissionCode, v.DisplayName, v.[Description], N'Appraisal', SYSDATETIME()
FROM (VALUES
    (N'BLOCK_UNIT_MAINT_VIEW', N'View Block Unit Maintenance',
     N'View block/project unit listing and sale-status details'),
    (N'BLOCK_UNIT_MAINT_EDIT', N'Edit Block Unit Maintenance',
     N'Update unit sold status, purchase method, and financing bank')
) AS v (PermissionCode, DisplayName, [Description])
WHERE NOT EXISTS (SELECT 1 FROM auth.Permissions p WHERE p.PermissionCode = v.PermissionCode);

INSERT INTO auth.RolePermissions (RoleId, PermissionId)
SELECT r.Id, p.PermissionId
FROM auth.AspNetRoles r
CROSS JOIN auth.Permissions p
WHERE r.Name IN (N'IntAdmin', N'Admin')
  AND p.PermissionCode IN (N'BLOCK_UNIT_MAINT_VIEW', N'BLOCK_UNIT_MAINT_EDIT')
  AND NOT EXISTS (
      SELECT 1 FROM auth.RolePermissions rp
      WHERE rp.RoleId = r.Id AND rp.PermissionId = p.PermissionId);

PRINT 'BLOCK_UNIT_MAINT_VIEW / BLOCK_UNIT_MAINT_EDIT permissions created (if missing) and granted to IntAdmin and Admin.';
GO
