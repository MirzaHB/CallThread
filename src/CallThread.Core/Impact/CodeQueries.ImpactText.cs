using CallThread.Core.Formatting;
using CallThread.Core.Impact;

namespace CallThread.Core.Queries;

public sealed partial class CodeQueries
{
    private static readonly HashSet<string> UpwardOutgoing = new(StringComparer.Ordinal) { "implements", "overrides" };

    /// <summary>Compact text for Claude: one block per changed symbol with the entry points and members it reaches.</summary>
    private string RenderImpact(ChangeImpact impact, int hiddenTests)
    {
        var o = new Output(Budget);
        var nodes = impact.Nodes.ToDictionary(n => n.Id, StringComparer.Ordinal);
        var against = impact.Base is { } b ? $" vs {b.Ref} ({b.Commit[..Math.Min(7, b.Commit.Length)]})" : "";
        o.Line($"change_impact · {impact.Scope}{against} · {Output.Plural(impact.Summary.ChangedSymbols, "changed symbol")} · "
            + $"{Output.Plural(impact.Summary.AffectedEntryPoints, "entry point")} · {Output.Plural(impact.Summary.Entities, "entity", "entities")}");

        var changed = impact.Nodes.Where(n => n.Change is not null).ToList();
        if (changed.Count == 0)
            o.Line("No C# symbols changed.");

        var incoming = impact.Edges.ToLookup(e => e.To, StringComparer.Ordinal);
        var outgoing = impact.Edges.ToLookup(e => e.From, StringComparer.Ordinal);

        // Members of a type that was added or removed as a whole fold into that type's line.
        var wholeTypes = changed.Where(n => n.Id.StartsWith("T:", StringComparison.Ordinal) && n.Change!.Type is "added" or "removed")
            .ToDictionary(n => n.Id[2..], n => n.Change!.Type, StringComparer.Ordinal);
        var folded = new Dictionary<string, int>(StringComparer.Ordinal);
        changed = changed.Where(n =>
        {
            if (FoldInto(n) is not { } owner) return true;
            folded[owner] = folded.GetValueOrDefault(owner) + 1;
            return false;
        }).ToList();

        foreach (var node in changed)
        {
            var c = node.Change!;
            var lines = (c.LinesAdded > 0 ? $"+{c.LinesAdded}" : "") + (c.LinesRemoved > 0 ? (c.LinesAdded > 0 ? " " : "") + $"−{c.LinesRemoved}" : "");
            var tags = new List<string>();
            if (c.SignatureChanged == true) tags.Add("signature changed");
            if (node.Tags is { } t) tags.AddRange(t);
            var parts = new List<string> { node.Name };
            if (node.Id.Length > 2 && folded.TryGetValue(node.Id[2..], out var memberCount))
                parts[0] += $" ({(c.Type == "added" ? "+" : "−")}{Output.Plural(memberCount, "member")})";
            if (lines.Length > 0) parts.Add(lines);
            if (node.Location is { } l) parts.Add($"{l.Path}:{l.Line}");
            if (tags.Count > 0) parts.Add("[" + string.Join(", ", tags) + "]");
            o.Line(Output.Pad(c.Type, 9) + string.Join("  ", parts));

            // Everything that depends on this node.
            var reached = new List<ImpactNode>();
            var seen = new HashSet<string>(StringComparer.Ordinal) { node.Id };
            var queue = new Queue<string>([node.Id]);
            while (queue.Count > 0)
            {
                var id = queue.Dequeue();
                var next = incoming[id].Select(e => e.From)
                    .Concat(outgoing[id].Where(e => UpwardOutgoing.Contains(e.Kind)).Select(e => e.To));
                foreach (var n in next)
                {
                    if (!seen.Add(n) || !nodes.TryGetValue(n, out var dep)) continue;
                    if (dep.Kind == "entity") continue;
                    reached.Add(dep);
                    queue.Enqueue(n);
                }
            }

            var entries = reached.Where(IsEntryPoint).Select(EntryLabel).Distinct().ToList();
            var others = reached.Where(n => !IsEntryPoint(n) && n.Change is null)
                .OrderBy(n => n.Distance).Select(n => n.Name).Distinct().ToList();
            o.Line(entries.Count > 0
                ? "  ← " + string.Join(", ", entries)
                : others.Count > 0 ? "  ← no entry point reached"
                : ImpactBuilder.IsPage(node) ? "  ← opened by its URL"
                : reached.Any(n => n.Change is not null) ? "  ← used only by other changed code"
                : impact.Truncated == true ? "  ← no users within the node budget"
                : "  ← nothing in the solution uses it");
            if (others.Count > 0)
                o.Line($"  affects {others.Count}: " + string.Join(", ", others.Take(6)) + (others.Count > 6 ? $", +{others.Count - 6} more" : ""));

            var uses = outgoing[node.Id]
                .Where(e => e.Kind is "calls" or "uses_entity")
                .Select(e => nodes.GetValueOrDefault(e.To))
                .OfType<ImpactNode>()
                .Where(n => n.Change is null || FoldInto(n) is not { } owner || owner != node.Id[2..])
                .Select(n => n.Kind == "entity" ? n.Name + " [entity]" : n.Name)
                .Distinct()
                .ToList();
            if (uses.Count > 0)
                o.Line("  uses: " + string.Join(", ", uses.Take(6)) + (uses.Count > 6 ? $", +{uses.Count - 6} more" : ""));
        }

        if (impact.Unmapped is { Count: > 0 } unmapped)
            o.Line("not mapped: " + string.Join("; ", unmapped.Select(u => $"{u.Path} ({u.Reason})")));
        if (hiddenTests > 0)
            o.Line($"{Output.Plural(hiddenTests, "user")} in test projects hidden; pass includeTests=true to include.");
        if (impact.Truncated == true)
            o.Line($"truncated: {impact.TruncationHint}");
        foreach (var w in impact.Warnings ?? [])
            o.Line($"warning: {w}");

        return o.Render("Narrow with scope=staged, pass fewer changes, or use format=json.");

        string? FoldInto(ImpactNode n)
        {
            if (wholeTypes.Count == 0 || n.Id.Length < 3 || n.Id[1] != ':') return null;
            var name = n.Id[2..];
            var paren = name.IndexOf('(');
            if (paren >= 0) name = name[..paren];
            for (var dot = name.LastIndexOf('.'); dot > 0; dot = name.LastIndexOf('.', dot - 1))
            {
                var owner = name[..dot];
                if (wholeTypes.TryGetValue(owner, out var type) && type == n.Change!.Type) return OutermostOwner(owner, type);
            }
            return null;
        }

        string OutermostOwner(string owner, string type)
        {
            for (var dot = owner.LastIndexOf('.'); dot > 0; dot = owner.LastIndexOf('.', dot - 1))
                if (wholeTypes.TryGetValue(owner[..dot], out var t) && t == type) owner = owner[..dot];
            return owner;
        }

        static bool IsEntryPoint(ImpactNode n) => n.Kind is "endpoint" or "handler" or "hostedService" || ImpactBuilder.IsPage(n);

        static string EntryLabel(ImpactNode n) => n.Kind switch
        {
            "frontend" => $"{n.Name} [{n.Tags!.First(t => t.StartsWith(ImpactBuilder.PageTag, StringComparison.Ordinal))}]",
            "hostedService" => n.Name + " [hosted]",
            "handler" => n.Name + " [handler]",
            _ => n.Name + (n.Tags?.Contains("auth") == true ? " [auth]" : ""),
        };
    }
}
