CREATE
OR ALTER
VIEW appraisal.vw_AppraisalList AS
SELECT a.Id,
       a.AppraisalNumber,
       a.RequestId,
       r.RequestNumber,
       a.Status AS Status,
       a.AppraisalType,
       a.InspectionNumber,
       a.Priority,
       a.IsPma,
       a.Purpose,
       a.Channel,
       a.BankingSegment,
       a.FacilityLimit,
       a.GroupTag,
       a.RequestedBy,
       a.RequestedAt,
       a.SLAHours,
       a.SLADueDate,
       a.SLAStatus,
       CAST(a.SLAHours AS DECIMAL(9,2)) / 8.0                                               AS SLABusinessDays,
       a.CreatedAt,
       va.AppraisedValue                                                                    AS AppraisalValue,
       (SELECT COUNT(*) FROM appraisal.AppraisalProperties ap WHERE ap.AppraisalId = a.Id) AS PropertyCount,
       -- Distinct collateral type codes on this appraisal, comma-joined (e.g. 'B, L, LB').
       -- Sourced from BOTH places the type can live, because they are mutually exclusive in
       -- practice: normal appraisals carry N AppraisalProperties, while block appraisals have no
       -- AppraisalProperties at all and hold their type on the 1:1 Projects row. ProjectType codes
       -- ('U'/'LB'/'L') share the PropertyType wire format, so they union directly.
       -- This is a display aggregate — the propertyType FILTER runs the equivalent union as a
       -- semi-join (see AppraisalFilterBuilder), it does not read this column.
       -- Ordered by the first property of each type the appraiser ADDED (SequenceNumber, then Id),
       -- so the list reads in the order the appraisal itself does — not alphabetically by code,
       -- which once translated reads as a shuffle. GROUP BY dedupes across both sources; a block
       -- appraisal's single ProjectType sorts first (0), which is moot since it has no properties.
       (SELECT STRING_AGG(pt.PropertyType, ', ') WITHIN GROUP (ORDER BY pt.FirstSeq, pt.FirstId)
        FROM (SELECT src.PropertyType, MIN(src.Seq) AS FirstSeq, MIN(src.Id) AS FirstId
              FROM (SELECT ap3.PropertyType, ap3.SequenceNumber AS Seq, ap3.Id
                    FROM appraisal.AppraisalProperties ap3
                    WHERE ap3.AppraisalId = a.Id
                      AND ap3.PropertyType IS NOT NULL
                    UNION ALL
                    SELECT pr.ProjectType, 0, NULL
                    FROM appraisal.Projects pr
                    WHERE pr.AppraisalId = a.Id
                      AND pr.ProjectType IS NOT NULL) src
              GROUP BY src.PropertyType) pt)                                        AS PropertyTypes,
       -- Latest active assignment info
       la.AssigneeUserId,
       la.AssigneeCompanyId,
       -- The bank's own appraiser following up an EXTERNAL assignment. AssigneeUserId is only
       -- populated for Internal assignments, so consumers that need "the internal staff on this
       -- book" must pick by AssignmentType (see reporting.vw_RCAS_OlaBase).
       la.InternalAppraiserId,
       la.InternalAppraiserName,
       la.ExternalAppraiserId,
       la.ExternalAppraiserName,
       la.AssignmentType,
       la.AssignmentStatus,
       la.AssignedAt                                                                       AS AssignedDate,
       la.SubmittedAt,   -- first-submission timestamp (external: sent-to-bank; internal: execution→check); SLA end-point
       -- Company name for external assignments. The Thai name rides alongside (not instead of) the
       -- English one so the client can pick by its own locale; NULLIF collapses '' to NULL.
       comp.Name                                                                           AS CompanyName,
       NULLIF(comp.NameLocal, N'')                                                         AS CompanyNameLocal,
       -- Customer name from request. CustomerCount rides alongside it because the name is only
       -- ONE of them (see the OUTER APPLY below) — the list shows "+N" so a row that matched a
       -- customer it is not displaying does not read as a wrong result.
       c.Name                                                                              AS CustomerName,
       (SELECT COUNT(*) FROM request.RequestCustomers rc WHERE rc.RequestId = a.RequestId) AS CustomerCount,
       -- First property location: land if there is one, otherwise the condo unit's.
       COALESCE(ll.Province, cc.Province)                                                   AS Province,
       COALESCE(ll.District, cc.District)                                                   AS District,
       COALESCE(ll.SubDistrict, cc.SubDistrict)                                             AS SubDistrict,
       -- Latest appointment
       apt.AppointmentDateTime,
       -- Display name of the internal assignee (AssigneeUserId holds the bank code, e.g. P5229).
       -- APPENDED LAST on purpose: every downstream view names its columns, and appending keeps
       -- each existing column at its ordinal regardless.
       asg.AssigneeName,
       -- Who raised the request (the RM): the user code and the name the request captured at the
       -- time. Read from the request row already joined above, so no extra join. Appended last
       -- for the same reason as AssigneeName.
       r.Requestor                                                                         AS RequestorCode,
       NULLIF(r.RequestorName, N'')                                                        AS RequestorName,
       -- The appraisal (valuation) date: ValuationAnalyses.ValuationDate only. It is re-derived from the
       -- latest non-cancelled appointment on every pricing save; offline external engagements stamp it
       -- from the paper book. NULL means no valuation date yet; there is no CompletedAt fallback, by
       -- decision. The `apt` apply is NOT used here on purpose: an apply runs for every row before
       -- ORDER BY ... TOP can pick a page, so sorting or range-filtering on this column would cost
       -- ~3.5 s CPU over 105k rows. Appended last for the same reason as AssigneeName.
       va.ValuationDate                                                                    AS AppraisalDate,
       -- Suspended from external result retrieval. APPENDED LAST on purpose, same reason as
       -- AssigneeName: reporting.vw_RCAS_* bind this view positionally, so existing columns must
       -- keep their ordinal.
       a.IsSuspended,
       -- ElapsedHours / RemainingHours are computed in C# (GetAppraisalsQueryHandler) using
       -- IBusinessTimeCalculator so they exclude weekends, holidays and lunch. They are NOT
       -- derived here: a SQL DATEDIFF would count calendar hours (nights/weekends included).
       -- CreatedAt (elapsed start) and SLADueDate (remaining end) are already exposed above.
       --
       -- The previous appraisal this one continues from (ReAppraisal / Progressive). Two sources,
       -- never both set: PrevAppraisalId for a prior appraisal in CAS (its number is looked up),
       -- the row's own PrevAppraisalNumber for a legacy AS400 "99A…" book that is not in CAS.
       -- A PK seek, evaluated only for the page rows (the handler selects by Id). Appended last
       -- for the same reason as AssigneeName.
       COALESCE((SELECT p.AppraisalNumber FROM appraisal.Appraisals p WHERE p.Id = a.PrevAppraisalId AND p.IsDeleted = 0),
                a.PrevAppraisalNumber)                                                     AS PrevAppraisalNumber
FROM appraisal.Appraisals a
         LEFT JOIN request.Requests r ON r.Id = a.RequestId
         -- ORDER BY Id, not a bare TOP 1: without it SQL Server may return a different customer
         -- between executions, and the list lets users SORT by this column — a sort key that can
         -- change under you is how the same page comes back with different rows. Id is a bigint
         -- identity, so this resolves to the customer entered first. IX_RequestCustomer_RequestId
         -- carries the clustered key, so the seek already arrives in Id order and the ORDER BY
         -- adds no sort. CustomerCount below says how many were hidden behind this TOP 1.
         OUTER APPLY (SELECT TOP 1 Name
                      FROM request.RequestCustomers
                      WHERE RequestId = a.RequestId
                      ORDER BY Id) c
         -- "Latest active assignment", as a correlated TOP 1 rather than a
         -- ROW_NUMBER() derived table filtered by `rn = 1` on the outside.
         --
         -- The window form forced SQL Server to number EVERY non-terminal assignment row in the
         -- table before the outer WHERE could apply, because `rn = 1` sits outside the derived
         -- table and cannot be pushed in. On ~105k appraisals that produced a 14M-row Table Spool
         -- and ~11 s of CPU to return one 20-row page — regardless of how narrow the filter was.
         -- APPLY seeks IX_AppraisalAssignments_AppraisalId_AssignedAt_Active once per outer row
         -- instead. Same rows out (verified with EXCEPT both ways over the full table).
         --
         -- `la` MUST stay ahead of `comp` and `apt` below: both reference it (apt correlates on
         -- la.Id, which is projected only for that purpose and is not a view output column).
         OUTER APPLY (SELECT TOP 1 aa.Id,
                             aa.AssigneeUserId,
                             aa.AssigneeCompanyId,
                             aa.InternalAppraiserId,
                             aa.InternalAppraiserName,
                             aa.ExternalAppraiserId,
                             aa.ExternalAppraiserName,
                             aa.AssignmentType,
                             aa.AssignmentStatus,
                             aa.AssignedAt,
                             aa.SubmittedAt
                      FROM appraisal.AppraisalAssignments aa
                      WHERE aa.AppraisalId = a.Id
                        AND aa.AssignmentStatus NOT IN ('Rejected', 'Cancelled')
                      ORDER BY aa.AssignedAt DESC, aa.CreatedAt DESC, aa.Id DESC) la
         LEFT JOIN auth.Companies comp
                   ON comp.Id = TRY_CAST(la.AssigneeCompanyId AS uniqueidentifier)
         -- First property's location. Same rewrite, same reason.
         -- IX_AppraisalProperties_AppraisalId_SequenceNumber is unique, so SequenceNumber alone
         -- already picks one row; Id is appended only so the ordering stays total if that index
         -- is ever relaxed. It costs nothing and cannot change today's result.
         --
         -- Condo details are read as a SECOND-CHOICE source, never a competing one: the land
         -- APPLY below is unchanged, and the condo APPLY only fires where it found nothing. Any
         -- appraisal that has a land row with a province keeps exactly the value it had. Only
         -- appraisals with no such land row — condo-only ones, 23 on the dev database — change,
         -- from NULL to their unit's address. That matters because global search now matches
         -- condo addresses (see AppraisalSearchPredicate) and without this those hits render with
         -- an empty Province cell, which reads as a wrong result rather than a match.
         --
         -- Two APPLYs rather than one over a UNION of both tables: unioning them forces a
         -- source-rank column ahead of SequenceNumber in the ORDER BY, which stops the TOP 1 from
         -- terminating early on IX_AppraisalProperties_AppraisalId_SequenceNumber. Measured on
         -- 105k appraisals, filtering the view by Province: 470 ms as it was, 694 ms with the
         -- union, 515 ms this way.
         --
         -- Column list, order and types are unchanged: reporting.vw_RCAS_* bind this view with
         -- positional records.
         OUTER APPLY (SELECT TOP 1 lad.Province,
                             lad.District,
                             lad.SubDistrict
                      FROM appraisal.AppraisalProperties ap2
                               JOIN appraisal.LandAppraisalDetails lad ON lad.AppraisalPropertyId = ap2.Id
                      WHERE ap2.AppraisalId = a.Id
                        AND lad.Province IS NOT NULL
                      ORDER BY ap2.SequenceNumber, ap2.Id) ll
         -- Condo fallback, correlated on `ll.Province IS NULL` so it short-circuits for every
         -- appraisal that already has a land address — which is all but 23 of them here.
         OUTER APPLY (SELECT TOP 1 cad.Province,
                             cad.District,
                             cad.SubDistrict
                      FROM appraisal.AppraisalProperties ap3
                               JOIN appraisal.CondoAppraisalDetails cad ON cad.AppraisalPropertyId = ap3.Id
                      WHERE ap3.AppraisalId = a.Id
                        AND cad.Province IS NOT NULL
                        AND ll.Province IS NULL
                      ORDER BY ap3.SequenceNumber, ap3.Id) cc
         OUTER APPLY (SELECT TOP 1 AppointmentDateTime
                      FROM appraisal.Appointments
                      WHERE AssignmentId = la.Id
                        AND Status != 'Cancelled'
                      ORDER BY AppointmentDateTime DESC) apt
         -- OUTER APPLY TOP 1 rather than a LEFT JOIN: IX_AspNetUsers_UserName is not unique, so a
         -- join could duplicate a row and could not be eliminated by the optimizer. A TOP 1 apply
         -- returns at most one row, so when a consumer (the RCAS reports) never reads AssigneeName
         -- the apply is dropped from the plan. Joined on UserName, not Id — AssigneeUserId is the
         -- bank code (see vw_AppraisalDetail). The index INCLUDEs FirstName/LastName, so it seeks.
         OUTER APPLY (SELECT TOP 1
                             NULLIF(LTRIM(RTRIM(CONCAT(NULLIF(u.FirstName, N''), N' ',
                                                       NULLIF(u.LastName, N'')))), N'') AS AssigneeName
                      FROM auth.AspNetUsers u
                      WHERE u.UserName = la.AssigneeUserId) asg
         LEFT JOIN appraisal.ValuationAnalyses va ON va.AppraisalId = a.Id
WHERE a.IsDeleted = 0
