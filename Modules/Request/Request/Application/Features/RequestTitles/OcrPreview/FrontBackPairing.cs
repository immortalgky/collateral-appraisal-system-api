namespace Request.Application.Features.RequestTitles.OcrPreview;

/// <summary>
/// Matches each deed front to its back page across the whole request. A back is the front's when its header
/// number equals a number read on the front, or, failing that, when it is among the back pages that follow the
/// front directly in the same file and has the header number to offer. A back belongs to at most one front.
/// </summary>
internal static class FrontBackPairing
{
    /// <returns>Front entry index to back entry index.</returns>
    public static Dictionary<int, int> Pair(IReadOnlyList<PageEntry> entries)
    {
        var pairs = new Dictionary<int, int>();
        var taken = new HashSet<int>();
        var fronts = Enumerable.Range(0, entries.Count).Where(i => entries[i].Reading.Kind == PageKind.DeedFront).ToList();

        // 1. equal numbers, wherever the back is
        foreach (var f in fronts)
        {
            var ev = entries[f].Reading.Evidence;
            string?[] numbers = [ev?.Margin?.Digits, ev?.Box?.Digits];
            for (var b = 0; b < entries.Count; b++)
            {
                if (taken.Contains(b) || entries[b].Reading.Kind != PageKind.DeedBack) continue;
                var header = entries[b].Reading.BackHeader?.Digits;
                if (header is null || !numbers.Contains(header)) continue;
                pairs[f] = b;
                taken.Add(b);
                break;
            }
        }

        // 2. otherwise the backs that come right after the front in the same file: a deed's back can run over
        //    several sheets, and only one of them may have a readable header number. The run pairs with the first sheet
        //    that has the header number most of its sheets read (on a tie, the first one).
        foreach (var f in fronts.Where(f => !pairs.ContainsKey(f)))
        {
            var run = new List<int>();
            for (var b = f + 1; b < entries.Count && !taken.Contains(b) && entries[b].Reading.Kind == PageKind.DeedBack
                                && entries[b].FileIndex == entries[f].FileIndex && entries[b].PageNumber == entries[b - 1].PageNumber + 1; b++)
                run.Add(b);

            var withHeader = run.Where(b => entries[b].Reading.BackHeader is not null).ToList();
            if (withHeader.Count == 0) continue;
            var majority = TitleNumberResolver.Majority(withHeader.Select(b => entries[b].Reading.BackHeader!.Digits));
            var chosen = withHeader.First(b => entries[b].Reading.BackHeader!.Digits == majority);
            pairs[f] = chosen;
            taken.Add(chosen);
        }

        return pairs;
    }
}
