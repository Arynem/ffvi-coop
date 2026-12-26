using System.Collections.Generic;
using System.Linq;

namespace FfviCoop;

record struct Box(int X, int Y, int W, int H);

static class Layout {
    /// A box per player. wanted holds monitor numbers from 1; anyone asking for 0, or for a monitor
    /// that isn't there, goes to the emptiest one. Players on one monitor share it in order.
    public static List<Box> Arrange(IReadOnlyList<int> wanted, IReadOnlyList<Box> monitors, bool stacked) {
        if (monitors.Count == 0) return new();
        var on = wanted.Select(w => w >= 1 && w <= monitors.Count ? w - 1 : -1).ToArray();
        for (int i = 0; i < on.Length; i++)
            if (on[i] < 0) on[i] = Enumerable.Range(0, monitors.Count).OrderBy(m => on.Count(o => o == m)).First();
        return on.Select((m, i) => Split(monitors[m], on.Count(o => o == m), on.Take(i).Count(o => o == m), stacked)).ToList();
    }

    static Box Split(Box m, int n, int i, bool stacked) {
        int cols = n > 2 ? 2 : stacked ? 1 : n, rows = (n + cols - 1) / cols;
        int c = i % cols, r = i / cols;
        int x = m.W * c / cols, y = m.H * r / rows;
        // A last player alone on a row gets the whole of it.
        int right = i == n - 1 ? m.W : m.W * (c + 1) / cols;
        return new(m.X + x, m.Y + y, right - x, m.H * (r + 1) / rows - y);
    }
}
