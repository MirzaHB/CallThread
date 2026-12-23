using CallThread.Core.Formatting;

namespace CallThread.Core.Queries;

public sealed partial class CodeQueries
{
    /// <summary>A line in a rendered tree (hierarchies, call graphs).</summary>
    private sealed class TreeNode(string text)
    {
        public string Text { get; set; } = text;

        public List<TreeNode> Children { get; } = [];

        /// <summary>A helper-like node (getter, static helper, exception constructor) trace_flow may hide.</summary>
        public bool Collapsible { get; set; }

        /// <summary>This node and all its descendants.</summary>
        public int Count => 1 + Children.Sum(c => c.Count);

        /// <summary>True when this node and every descendant are <see cref="Collapsible"/>.</summary>
        public bool AllCollapsible => Collapsible && Children.All(c => c.AllCollapsible);

        public TreeNode Add(string text)
        {
            var child = new TreeNode(text);
            Children.Add(child);
            return child;
        }
    }

    /// <summary>Writes children of <paramref name="root"/> with box-drawing guides (├─ └─ │).</summary>
    private static void RenderTree(Output o, TreeNode root, string indent = "")
    {
        for (var i = 0; i < root.Children.Count; i++)
        {
            var child = root.Children[i];
            var last = i == root.Children.Count - 1;
            o.Line(indent + (last ? "└─ " : "├─ ") + child.Text);
            RenderTree(o, child, indent + (last ? "   " : "│  "));
        }
    }
}
