namespace Appraisal.Application.Features.Appraisals.GetAppraisalLineage;

/// <summary>
/// Removes soft-deleted appraisals from a lineage without losing what follows them: each surviving
/// appraisal is attached to its nearest surviving ancestor (null when there is none, which makes it a top
/// node). Pure, so it holds no database rules.
///
/// The walk only ever steps through ids present in <paramref name="nodes"/>. A parent outside the set ends
/// the walk with null, and a loop among deleted rows is stopped by the visited set, so the result never
/// contains a cycle as long as <paramref name="rootId"/> is the top of the walk.
/// </summary>
internal static class LineageReparenting
{
    public static IReadOnlyDictionary<Guid, Guid?> Resolve(
        IReadOnlyCollection<(Guid Id, Guid? PrevAppraisalId, bool IsDeleted)> nodes,
        Guid rootId)
    {
        var byId = nodes.ToDictionary(n => n.Id);
        var parents = new Dictionary<Guid, Guid?>();

        foreach (var node in nodes)
        {
            if (node.IsDeleted)
                continue;

            parents[node.Id] = node.Id == rootId ? null : NearestSurvivingAncestor(node, byId, rootId);
        }

        return parents;
    }

    private static Guid? NearestSurvivingAncestor(
        (Guid Id, Guid? PrevAppraisalId, bool IsDeleted) node,
        Dictionary<Guid, (Guid Id, Guid? PrevAppraisalId, bool IsDeleted)> byId,
        Guid rootId)
    {
        var visited = new HashSet<Guid> { node.Id };
        var parentId = node.PrevAppraisalId;

        while (parentId is { } id && byId.TryGetValue(id, out var parent) && visited.Add(id))
        {
            if (!parent.IsDeleted)
                return parent.Id;

            // The root's own PrevAppraisalId leads outside the lineage (or, in a cycle, back into it), so the
            // walk stops there.
            if (parent.Id == rootId)
                return null;

            parentId = parent.PrevAppraisalId;
        }

        return null;
    }
}
