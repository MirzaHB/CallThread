# CallThread token benchmarks (M5)

Measures how many tokens and tool calls Claude spends answering realistic questions about a C# codebase
**with CallThread** versus **with grep and file reads only**, on the repo's fixture and two real open-source
solutions. Latest results: [results/REPORT.md](results/REPORT.md). What they mean for the server:
[FINDINGS.md](FINDINGS.md).

## Run it

Needs the .NET 10 SDK, git, Python 3.10+ (standard library only) and network access for the first run
(shallow-clones two repos at pinned commits into `benchmarks/.work/`, about 200 MB, and restores their NuGet
packages into your usual NuGet cache, which can take a few GB if you have none of them yet).

```bash
python3 benchmarks/run.py                          # build the server, run every corpus, write results/
python3 benchmarks/run.py --corpus eshop           # one corpus (REPORT.md still covers all result files)
python3 benchmarks/run.py --question es-flow-cancel-order --corpus eshop
python3 benchmarks/run.py --tokenizer anthropic    # exact token counts, needs ANTHROPIC_API_KEY
python3 benchmarks/run.py --server callthread     # benchmark an installed build instead of this repo's source
python3 benchmarks/run.py --report-only            # re-render REPORT.md from results/*.json
python3 -m unittest discover -s benchmarks/tests   # harness self-tests (no .NET needed)
```

A full run takes about 90 seconds once the corpora are cached. `results/` is meant to be committed so changes
in the numbers show up in review; full tool outputs (which include third-party source text) are kept in
`.work/results-full/` only.

## Live sessions

`live.py` asks real Claude Code sessions the questions in `questions/live.json`, with and without CallThread, and
checks each answer against a list of expected facts. **It spends real usage**, so it only prints the session count
unless you pass `--yes`.

```bash
python3 benchmarks/live.py --corpus eshop --reps 3 --yes
python3 benchmarks/live.py --corpus nopcommerce --reps 3 --yes
python3 benchmarks/live.py --arm spannercg=spannercg.mcp.json --yes   # compare with another MCP server
python3 benchmarks/live.py --report-only
```

One process answers all questions of a session, so the solution loads once. `total_cost_usd` is a running total for
the session: use the last value (or differences), never the sum. Results go to `.work/live/`.

## What is measured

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

## Keeping the comparison fair

The scripts are written to favour the baseline, so the savings are a lower bound:

- **The baseline is an idealised expert.** It never takes a wrong turn, never repeats a search, and knows which
  files to open. It often uses a sharper pattern than a model would start with (e.g. `orderRepository.GetAsync(`
  rather than `GetAsync`, which matches 58 lines on eShop).
- **It reads as little as it can.** Files up to 300 lines are read whole; in bigger files it reads from the header
  of the method that contains the hit down to 10 lines past it (`ReadHits` in [run.py](run.py)). Real agents
  usually read whole files.
- **Cheap output format.** Paths are relative (Claude Code prints absolute paths, which cost more) and the noisy
  MAUI projects in eShop are left out of the baseline's searches as well as the solution.
- **The CallThread plan pays for its rough edges.** Where an answer stops short (a call tree that can't follow a
  message wrapper, `callers` stopping at a MediatR handler), the follow-up calls a model would make are in the plan
  and counted.
- **Control cases are included**: questions where one grep already answers (implementations listed on the class
  line, one-file hierarchies). They show where the server does *not* save much.

## Caveats

- **Scripted, not live.** The plans are what a competent agent would do, written by hand. They don't capture a
  live model's detours (which mostly cost the baseline more) or whether a model actually picks CallThread over
  grep. A live A/B mode (Claude Code headless, with and without the MCP server, reading token usage from its JSON
  output) would measure that and is the natural next step; it needs an API key and is not built yet.
- **Token counts are estimates by default** (characters ÷ 3.5). Both sides use the same counter, so ratios are
  reliable; use `--tokenizer anthropic` for exact numbers.
- **Question selection.** 22 questions across 6 kinds, chosen by us. Each question's notes explain its plan.
- **SDK pins.** eShop and nopCommerce pin newer .NET 10 SDK feature bands than some machines have; the harness
  points the scratch checkout's `global.json` at the newest installed 10.x SDK and records that in the report.
- **Restore matters.** Without `dotnet restore`, Roslyn can't resolve package references, calls don't bind, and
  queries come back *empty instead of failing*. The harness restores every corpus and records the server's
  compile-error count with each run.

## Layout

```
run.py                entry point: prepare corpora, run both plans, score, write results
corpora.json          the codebases: path or repo + pinned commit, solution, projects/folders left out,
                      extra server_args (SampleShop runs with --no-index so the fixture stays clean)
questions/*.json      questions, plans and expected facts per corpus
benchlib/
  mcp_client.py       minimal stdio MCP client
  baseline.py         Grep / Glob / Read emulation
  corpora.py          checkout, SDK pin, solution filter, restore, MSBuild isolation
  scoring.py          answer checks: facts and locations
  tokens.py           approx and Anthropic token counters
  report.py           results/REPORT.md
tests/                harness self-tests
results/              REPORT.md and per-corpus JSON (token counts and locations, no source text)
.work/                git-ignored: corpora checkouts, full outputs, token cache
```

## Adding a question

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
