using System.Text;

namespace CallThread.Core.Formatting;

/// <summary>
/// Line-based response builder with a hard character budget. When the budget runs out the
/// remaining lines are dropped and replaced by a single note telling the caller how to narrow.
/// </summary>
public sealed class Output(int maxChars)
{
    private readonly List<string> _lines = [];

    public Output Line(string line = "")
    {
        _lines.Add(line);
        return this;
    }

    public int Count => _lines.Count;

    /// <summary>The lines written so far.</summary>
    public IReadOnlyList<string> Lines => _lines;

    /// <summary>Characters written so far (including newlines), to plan what fits in the budget.</summary>
    public int Length => _lines.Sum(l => l.Length + 1);

    /// <summary>Renders, truncating at the budget. <paramref name="narrowHint"/> is appended when lines were dropped.</summary>
    public string Render(string? narrowHint = null)
    {
        var sb = new StringBuilder();
        for (var i = 0; i < _lines.Count; i++)
        {
            var line = _lines[i];
            if (sb.Length + line.Length + 1 > maxChars && i > 0)
            {
                var omitted = _lines.Count - i;
                sb.Append("… ").Append(omitted).Append(omitted == 1 ? " more line" : " more lines").Append(" omitted (output budget).");
                if (narrowHint is not null) sb.Append(' ').Append(narrowHint);
                sb.Append('\n');
                break;
            }

            sb.Append(line).Append('\n');
        }

        return sb.ToString().TrimEnd('\n');
    }

    /// <summary>Pads to a column so short lists line up without costing many characters.</summary>
    public static string Pad(string s, int width) => s.Length >= width ? s + " " : s.PadRight(width);

    public static string Plural(int n, string singular, string? plural = null)
        => n == 1 ? $"1 {singular}" : $"{n} {plural ?? singular + "s"}";
}
