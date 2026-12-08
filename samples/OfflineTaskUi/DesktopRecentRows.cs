using System.Collections.Immutable;
using Node.Contracts.Ui;

namespace OfflineTaskUi;

// Compatibility path for existing hosts exposing only the frozen ascending PageAsync.
// Page 0 fixes a committed matching count. Since that prefix is immutable, later appends
// cannot change any position below that count. Read at most the two pages spanning its tail.
internal static class DesktopRecentRows
{
    internal static async Task<ImmutableArray<RowView>> ReadAsync(ITaskFacade facade, Guid owner, Guid id,
        ResultCategory category, CancellationToken ct)
    {
        const int size = 100;
        var first = await facade.PageAsync(owner, id, category, 0, size, ct).ConfigureAwait(false);
        long total = first.Total;
        if (total < 0) throw new InvalidDataException();
        var items = ImmutableArray.CreateBuilder<RowView>((int)Math.Min(size, total));
        long start = total - items.Capacity;
        for (long end = total; end > start;)
        {
            ct.ThrowIfCancellationRequested();
            int page = checked((int)((end - 1) / size));
            var part = page == 0 ? first : await facade.PageAsync(owner, id, category, page, size, ct).ConfigureAwait(false);
            long offset = (long)page * size;
            int take = (int)(end - offset);
            if (part.Page != page || part.Size != size || part.Total < total || part.Items.IsDefault || part.Items.Length < take)
                throw new InvalidDataException("The committed prefix changed during the read.");
            int low = (int)Math.Max(0L, start - offset);
            for (int index = take - 1; index >= low; index--) items.Add(part.Items[index]);
            end = offset + low;
        }
        return items.MoveToImmutable();
    }
}
