# Benchmarks

Two different things live here:

- **`live.py`** asks real Claude Code sessions the same questions with and without CallThread. This is the evidence.
- **`run.py`** plays scripted tool calls against the server. It is useful for noticing when an answer grows, and says
  nothing about savings.

## Results

Cost of a session with CallThread compared with the same questions without it, December 2026:

| Test | Model | Sessions (with / without) | Cost | Likely range |
| --- | --- | ---: | ---: | --- |
| **"Who calls this?", nopCommerce** ([rules set beforehand](callers-test.md)) | Sonnet 5.6 | 3 / 3 | **−17%** | −21% to −11% |
| Mixed questions, eShop and nopCommerce | Sonnet 5.6 | 16 / 20 | −6% | −11% to no change |
| Mixed questions, eShop and nopCommerce | Opus 5.5 and 5.6 | 4 / 4 | +2% | too few to say |

- **Correctness was about the same.** Both models found nearly every expected fact by grep alone.
- **What helps is exactness:** callers, usages, overloads and renames. Broad "how does this work" questions showed no
  reliable saving.
- **Claude's C# language-server plugin** was compared too (4 of the 20 sessions without CallThread). Claude never called its
  lookup tool in 19 questions, so those sessions amount to more grep sessions.

### The 79% that wasn't

The first benchmark was `run.py`. It compared scripted CallThread calls with an idealised script of greps and file reads and
reported 79 to 81% fewer tokens. Live sessions showed why that was wrong: a real model greps in a few well-aimed commands,
checks answers it already has, and spends much of its budget on things no search tool affects, such as its own context and
writing the reply. The scripted percentages are no longer reported anywhere.

## Running live sessions

**This spends real usage**, so it prints the number of sessions and stops unless you pass `--yes`.

```bash
python3 benchmarks/live.py --corpus nopcommerce --set callers --reps 3 --model claude-sonnet-5-6 --yes
python3 benchmarks/live.py --arm other=other.mcp.json --yes              # another MCP server as an extra arm
python3 benchmarks/live.py --plugin-arm csharp-lsp=path/to/plugin --yes  # a Claude Code plugin as an extra arm
python3 benchmarks/live.py --report-only
```

It needs the .NET 10 SDK, git and Claude Code. The first run clones eShop and nopCommerce at pinned commits into `.work/`.

- One process answers all questions of a session, so the solution loads once, as in normal use.
- The order of the arms rotates, so drift and warm caches favour none of them.
- Answers are checked against the facts in `questions/live.json`. The patterns can be too strict about names: read an answer
  before counting it as wrong.
- `total_cost_usd` is a running total for the session. Use the last value, never the sum.

`data/` has the answers, costs and token counts behind the callers test.

## Checking response sizes

```bash
python3 benchmarks/run.py                 # every corpus, about 90 seconds once cached
python3 benchmarks/run.py --corpus eshop --question es-flow-cancel-order
python3 -m unittest discover -s benchmarks/tests
```

Results go to `.work/results/`.

### What it measures

Each question in `questions/<corpus>.json` has two scripted plans that end with the same answer:

- **CallThread plan**: the MCP tool calls a model would make, sent to the real server over stdio.
- **Baseline plan**: the `Grep` / `Glob` / `Read` calls a model would make without the server, run by a
  deterministic emulation of Claude Code's built-in tools ([benchlib/baseline.py](benchlib/baseline.py)).

For each plan the harness records:

| Metric | Meaning |
| --- | --- |
| tokens | What the plan adds to the context: every tool call's input (name + JSON arguments) plus its full result |
| calls | Tool calls, i.e. model turns |
| tokens counting re-reads | Each turn re-reads everything returned so far, so this sums the context over the plan's turns (no prompt-caching discount) |
| grep only | The baseline's first search alone: the cheapest an agent can get away with, often without a complete answer |
| answer check | Whether the evidence each plan gathered contains the facts the answer rests on, and for location questions, grep's false matches and recall against the compiler's answer |

The one-time cost of CallThread's tool definitions and instructions (about 5.4k tokens with 19 tools, sent once per session)
is reported separately with a break-even point.

### Adding a question

Add an entry to `questions/<corpus>.json`:

```jsonc
{
  "id": "es-refs-foo",                 // unique, prefixed by corpus
  "category": "references",            // references | implementations | hierarchy | flow | impact | structure
  "question": "Where is Foo.Bar called?",
  "truth": {
    "locations": ["src/A.cs:14"],      // optional: path:line set the answer must contain
    "facts": [                         // literal strings the gathered evidence must contain
      "FooHandler",
      {"label": "A.Create", "roslyn": "A.Create", "baseline": "Task Create("}  // when the two show it differently
    ]
  },
  "roslyn":   [{"tool": "find_references", "args": {"symbol": "Foo.Bar"}}],   // MCP tools, or Grep/Glob/Read
  "baseline": [
    {"id": "g1", "phase": "locate", "tool": "Grep", "args": {"pattern": "Bar\\(", "type": "cs", "output_mode": "content", "-n": true}},
    {"tool": "ReadHits", "from": "g1", "exclude": ["tests/"]}   // read around each hit of g1
  ],
  "notes": "Why the plans look the way they do."
}
```

Grep arguments mirror Claude Code's Grep tool (`pattern`, `path`, `glob`, `type`, `output_mode`, `-n`, `-i`,
`-C`, `head_limit`); patterns are Python regular expressions. Run the question alone with `--question` and check
the answer column before committing.

To add a corpus, add it to `corpora.json` with a pinned `commit`, then a matching questions file.
