using Appraisal.Application.Features.Appraisals.GetAppraisalLineage;

namespace Appraisal.Tests.Application.Appraisals;

/// <summary>
/// Pins how a lineage survives soft-deleted appraisals: every surviving appraisal hangs off its nearest
/// surviving ancestor, deleted ones disappear, and no input (a missing parent, a loop) can make the walk
/// run forever or produce a cycle the canvas would never draw.
/// </summary>
public class LineageReparentingTests
{
    private static readonly Guid Root = Guid.NewGuid();
    private static readonly Guid A = Guid.NewGuid();
    private static readonly Guid B = Guid.NewGuid();
    private static readonly Guid C = Guid.NewGuid();
    private static readonly Guid D = Guid.NewGuid();

    private static (Guid Id, Guid? PrevAppraisalId, bool IsDeleted) Alive(Guid id, Guid? prev) => (id, prev, false);

    private static (Guid Id, Guid? PrevAppraisalId, bool IsDeleted) Deleted(Guid id, Guid? prev) => (id, prev, true);

    [Fact]
    public void Resolve_NothingDeleted_KeepsEveryStoredParent()
    {
        var parents = LineageReparenting.Resolve([Alive(Root, null), Alive(A, Root), Alive(B, A)], Root);

        Assert.Null(parents[Root]);
        Assert.Equal(Root, parents[A]);
        Assert.Equal(A, parents[B]);
    }

    [Fact]
    public void Resolve_DeletedInTheMiddle_AttachesChildToNearestSurvivingAncestor()
    {
        var parents = LineageReparenting.Resolve(
            [Alive(Root, null), Deleted(A, Root), Deleted(B, A), Alive(C, B)],
            Root);

        Assert.Equal(Root, parents[C]);
        Assert.False(parents.ContainsKey(A));
        Assert.False(parents.ContainsKey(B));
    }

    [Fact]
    public void Resolve_RootDeleted_ItsSurvivingChildrenBecomeTopNodes()
    {
        var parents = LineageReparenting.Resolve(
            [Deleted(Root, null), Alive(A, Root), Alive(B, Root), Alive(C, A)],
            Root);

        Assert.False(parents.ContainsKey(Root));
        Assert.Null(parents[A]);
        Assert.Null(parents[B]);
        Assert.Equal(A, parents[C]);
    }

    [Fact]
    public void Resolve_RootPointsOutsideTheLineage_RootStaysTopNode()
    {
        // The root's own previous appraisal (an AS400 book, or a row the walk did not return) is not in the set.
        var parents = LineageReparenting.Resolve([Alive(Root, Guid.NewGuid()), Alive(A, Root)], Root);

        Assert.Null(parents[Root]);
        Assert.Equal(Root, parents[A]);
    }

    [Fact]
    public void Resolve_ParentMissingFromTheSet_MakesTheNodeATopNode()
    {
        var parents = LineageReparenting.Resolve([Alive(Root, null), Alive(A, Guid.NewGuid())], Root);

        Assert.Null(parents[A]);
    }

    [Fact]
    public void Resolve_LoopAmongDeletedRows_EndsWithNoParent()
    {
        // C → D → B → D …: only deleted rows above C, in a loop that never reaches the root.
        var parents = LineageReparenting.Resolve(
            [Alive(Root, null), Deleted(B, D), Deleted(D, B), Alive(C, D)],
            Root);

        Assert.Null(parents[C]);
    }
}
