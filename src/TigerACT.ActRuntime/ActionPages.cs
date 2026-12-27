using System.Collections;
using System.Runtime.CompilerServices;

[assembly: InternalsVisibleTo("TigerACT")]

namespace TigerACT.ActRuntime;

internal sealed class ActionPage<T>(string actor, ActActionSummaryKind kind, T[] rows)
{
    internal string Actor { get; } = actor;
    internal ActActionSummaryKind Kind { get; } = kind;
    internal T[] Rows { get; } = rows;
}

// Pages share immutable rows across publications. History serializers still see a flat list.
internal sealed class ActionPages<T> : IReadOnlyList<T>
{
    internal ActionPage<T>[] Pages { get; }
    public int Count { get; }

    internal ActionPages(ActionPage<T>[] pages)
    {
        Pages = pages;
        foreach (var page in pages) Count += page.Rows.Length;
    }

    public T this[int index]
    {
        get
        {
            foreach (var page in Pages)
            {
                if ((uint)index < (uint)page.Rows.Length) return page.Rows[index];
                index -= page.Rows.Length;
            }
            throw new ArgumentOutOfRangeException(nameof(index));
        }
    }

    internal ActionPages<T> Filter(IReadOnlySet<string> ids, IReadOnlySet<string>? excludeOutgoingDamage = null)
    {
        List<ActionPage<T>>? keep = null;
        for (var i = 0; i < Pages.Length; i++)
        {
            if (ids.Contains(Pages[i].Actor) && (Pages[i].Kind != ActActionSummaryKind.OutgoingDamage ||
                excludeOutgoingDamage?.Contains(Pages[i].Actor) != true)) keep?.Add(Pages[i]);
            else if (keep is null)
            {
                keep = new(Pages.Length);
                for (var j = 0; j < i; j++) keep.Add(Pages[j]);
            }
        }
        return keep is null ? this : new(keep.ToArray());
    }

    public IEnumerator<T> GetEnumerator()
    {
        foreach (var page in Pages)
            foreach (var row in page.Rows) yield return row;
    }

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}
