-- Per-appraisal committee approval OUTCOME, keyed by AppraisalId and fully decoupled from the
-- workflow tables. This is what the approval-history endpoint reads for legacy / migrated
-- appraisals (which have no workflow.WorkflowInstances row): the authoritative approval flag,
-- committee identity, and the linked meeting.
--
-- Based on appraisal.Appraisals so a row always exists for any appraisal. The authoritative
-- "approved by committee" signal is Appraisals.ApprovedByCommittee (the committee code, set only
-- when the committee approved; NULL otherwise) — the caller derives status from it rather than
-- re-counting votes. Committee code/name and the decision/acknowledgement meeting come from the
-- appraisal.AppraisalReviews outcome row (created at approval) and are best-effort (LEFT JOINs).
--
-- AppraisalReviews.CommitteeId points at workflow.Committees (Code, Name) for reviews approved
-- through the workflow; older rows still point at the legacy appraisal.Committees (CommitteeCode,
-- CommitteeName). Each id lives in only one of the two, so COALESCE(workflow, legacy) resolves both.
CREATE
OR ALTER
VIEW appraisal.vw_AppraisalApprovalOutcome AS
SELECT a.Id AS AppraisalId,
       a.ApprovedByCommittee,
       COALESCE(wc.Code, c.CommitteeCode) AS CommitteeCode,
       COALESCE(wc.Name, c.CommitteeName) AS CommitteeName,
       ar.MeetingId,
       m.Title    AS MeetingTitle,
       m.StartAt  AS MeetingStartAt,
       m.EndedAt  AS MeetingEndedAt
FROM appraisal.Appraisals a
LEFT JOIN appraisal.AppraisalReviews ar ON ar.AppraisalId = a.Id
LEFT JOIN appraisal.Committees c ON c.Id = ar.CommitteeId
LEFT JOIN workflow.Committees wc ON wc.Id = ar.CommitteeId
LEFT JOIN workflow.Meetings m ON m.Id = ar.MeetingId;
