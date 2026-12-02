-- =============================================
-- Data Fix: Thai descriptions for condominium property types and project types
-- =============================================

-- Parameter group: Propertytype
UPDATE parameter.Parameters
SET    Description = N'อาคารชุด'
WHERE  [group] = 'PropertyType' and (Code = 'U' and Language = 'TH')

UPDATE parameter.Parameters
SET    Description = N'สิทธิการเช่าอาคารชุด'
WHERE  [group] = 'PropertyType' and (Code = 'LSU' and Language = 'TH')

-- Parameter group: ProjectType
UPDATE parameter.Parameters
SET    Description = N'อาคารชุด'
WHERE  [group] = 'ProjectType' and (Code = 'U' and Language = 'TH')