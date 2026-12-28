namespace DesktopPilot.Core.Mcp;

public sealed record SetOfMarksCandidate(
    string Name,
    string Role,
    PixelRect Bounds,
    bool IsPassword = false,
    bool IsOffscreen = false);

public sealed record SetOfMarksTag(
    int TagId,
    string Name,
    string Role,
    PixelRect Bounds)
{
    public int CenterX => Bounds.Left + (Bounds.Width / 2);
    public int CenterY => Bounds.Top + (Bounds.Height / 2);
}

/// <summary>
/// Selects up to 150 clickable UI controls clipped to the active viewport,
/// excluding password fields and offscreen elements, and assigns 1..N Set-of-Marks tag IDs.
/// </summary>
public static class SetOfMarksPlanner
{
    public const int MaxTags = 150;

    private static readonly HashSet<string> ClickableRoles = new(StringComparer.OrdinalIgnoreCase)
    {
        "button", "hyperlink", "link", "menuitem", "tabitem", "checkbox", "radiobutton",
        "combobox", "edit", "listitem", "treeitem", "splitbutton", "slider", "togglebutton"
    };

    public static bool IsPasswordCandidate(SetOfMarksCandidate candidate) =>
        candidate.IsPassword ||
        candidate.Role.Contains("password", StringComparison.OrdinalIgnoreCase) ||
        candidate.Name.Contains("password", StringComparison.OrdinalIgnoreCase);

    public static bool HasAnyPasswordField(IEnumerable<SetOfMarksCandidate> candidates) =>
        candidates.Any(IsPasswordCandidate);

    public static IReadOnlyList<SetOfMarksTag> Plan(
        IEnumerable<SetOfMarksCandidate> candidates,
        PixelRect viewport,
        int maxTags = MaxTags)
    {
        int limit = Math.Clamp(maxTags, 1, MaxTags);
        var list = new List<SetOfMarksTag>();
        if (viewport.IsEmpty) return list;

        int nextId = 1;
        foreach (var c in candidates)
        {
            if (list.Count >= limit) break;
            if (c.IsOffscreen || c.Bounds.IsEmpty) continue;
            if (IsPasswordCandidate(c)) continue;
            if (!ClickableRoles.Contains(c.Role.Trim())) continue;
            if (!ViewportGuard.IsElementVisibleInViewport(c.Bounds, viewport)) continue;

            list.Add(new SetOfMarksTag(nextId++, c.Name.Trim(), c.Role.Trim(), c.Bounds));
        }

        return list;
    }
}
