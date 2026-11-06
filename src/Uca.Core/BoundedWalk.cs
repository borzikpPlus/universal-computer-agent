namespace Uca.Core;

/// <summary>
/// Breadth-first read of a huge tree (Telegram's chat list): one provider round trip per container, under a node
/// budget, descending only into what can be on screen. It never touches an element registry or any lock: the round
/// trips, which a busy app stretches to seconds, run unlocked, and the caller registers the whole read afterwards
/// (<see cref="ElementRegistry{TEl}.Commit"/>), so one window's walk never stalls another window's observe (P2.T1).
/// </summary>
public static class BoundedWalk
{
    /// <param name="children">The element's children (isRoot: the root's arrived with it), or null when the read failed.</param>
    /// <param name="read">Turns an element into its node under the given parent (not yet added to it).</param>
    /// <param name="leaf">Nodes kept but never entered (a browser's page documents, P3.T7): no round trip for their children.</param>
    public static ElementNode Run<TEl>(TEl root, int maxNodes, Rect? viewport,
        Func<TEl, bool, IReadOnlyList<TEl>?> children, Func<TEl, ElementNode?, ElementNode> read, Func<ElementNode, bool>? leaf = null)
    {
        int budget = maxNodes - 1;
        var rootNode = read(root, null);
        var queue = new Queue<(TEl El, ElementNode Node)>();
        queue.Enqueue((root, rootNode));
        bool first = true;
        while (queue.Count > 0 && budget > 0)
        {
            var (el, node) = queue.Dequeue();
            var kids = children(el, first);
            first = false;
            if (kids is null) continue;
            for (int i = 0; i < kids.Count && budget > 0; i++)
            {
                budget--;
                var kn = read(kids[i], node);
                node.Children.Add(kn);
                if (Descends(kn, viewport) && leaf?.Invoke(kn) != true) queue.Enqueue((kids[i], kn));
            }
        }
        return rootNode;
    }

    /// <summary>
    /// Geometry, not IsOffscreen: Qt never sets it and Firefox sets it on everything while covered. Zero-size
    /// wrappers may still hold visible children. Leaves-by-nature are not worth a round trip.
    /// </summary>
    public static bool Descends(ElementNode n, Rect? viewport) =>
        (viewport is not { } v || n.Bounds.IsEmpty || !n.Bounds.Intersect(v).IsEmpty)
        && n.Role is not ("text" or "image" or "separator" or "thumb" or "scrollbar");
}
