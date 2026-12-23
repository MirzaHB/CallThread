# What the benchmarks say

## Read this first: live sessions (2026-12-23)

The percentages further down (79 to 81%) come from scripted plans, not a real model, and **should not be quoted as
savings**. In real Claude Code sessions:

- **"Who calls or uses this?" questions: 17% cheaper** on Sonnet 5.6 in a test whose questions and pass mark were
  committed beforehand ([callers-test.md](callers-test.md)). Earlier sessions gave 14%.
- **A mix of question types: about 6% cheaper** on Sonnet 5.6, and that may be chance (likely range 11% cheaper to no
  change). Questions that weren't about callers or usages showed no saving.
- **Opus: no saving** in single sessions (about 2% more expensive).
- **Correctness: about the same** with and without it. The strong models found nearly every expected fact by grep.


Second run, 2026-12-12, against CallThread at `9669a0a` (after M3/M4: 19 tools, including trace_flow,
message_handlers, endpoints and di_registrations). 22 questions on three codebases. Numbers are from
[results/REPORT.md](results/REPORT.md); re-run `python3 benchmarks/run.py` to refresh them. This file is
written by hand, so it will drift from the generated report as the server changes.

## Headline

| Corpus | Size | CallThread | grep + read | Saved |
| --- | --- | ---: | ---: | ---: |
| SampleShop (fixture) | 6 projects, 588 lines | 1,329 tokens · 8 calls | 6,933 tokens · 31 calls | 81% |
| eShop | 25 projects, 18k lines | 5,739 tokens · 12 calls | 28,068 tokens · 42 calls | 80% |
| nopCommerce | 40 projects, 393k lines | 6,168 tokens · 7 calls | 36,294 tokens · 33 calls | 83% |
| **All 22 questions** | | **13,236** | **71,295** | **81%** |

Up from 75% on the first run (`ac36f93`, 21 questions). Counting the context that every later turn re-reads,
the saving is 93 to 95%, because CallThread needs about a quarter as many turns (27 vs 106).

The price of admission doubled: the 19 tool definitions and instructions now cost about 5.4k tokens once per
session (2.9k before). On the real codebases that is paid back within the first two questions; on the tiny
fixture it takes about seven.

Every answer was complete on both sides. The baseline is an idealised expert (see the README), so savings for a
real agent should be larger.

## After the field-test fixes (2026-12-12, `dab1e8e`)

Three cross-service eShop questions were added (25 questions in all). They cover the boundaries the field test
found trace_flow could not cross. All 25 answers are complete on both sides.

| Corpus | CallThread | grep + read | Saved |
| --- | ---: | ---: | ---: |
| SampleShop | 1,324 tokens · 8 calls | 6,933 tokens · 31 calls | 81% |
| eShop (11 questions) | 8,486 tokens · 15 calls | 33,622 tokens · 58 calls | 75% |
| nopCommerce | 6,168 tokens · 7 calls | 36,294 tokens · 33 calls | 83% |
| **All 25** | **15,978 · 30 calls** | **76,849 · 122 calls** | **79%** |

That is about 1.2 calls per question with CallThread and 4.9 with grep and read, the same as before.

- **Checkout, WebApp to order** (`es-flow-checkout-cross-service`): 1,676 vs 4,006 tokens, 1 vs 11 calls.
  - One `trace_flow` from `BasketState.CheckoutAsync` now follows the HTTP call into `OrdersApi.CreateOrderAsync`.
    It continues to `CreateOrderCommandHandler`, and follows the gRPC calls into Basket.API.
  - Before the fixes it stopped at `[HTTP out] HttpClient.SendAsync`.
  - Generated protobuf code is now hidden from traces, so one call covers the whole route, `DeleteBasketAsync` included.
- **Integration-event handlers** (`es-bus-paid-handlers`): 295 vs 866 tokens, 1 call each.
  - This is a control case: one grep on the event name finds everything because eShop names files after types.
- **gRPC GetBasket** (`es-grpc-getbasket`): 644 vs 682 tokens, 1 vs 4 calls.
  - Tokens are about even, and CallThread saves the calls.
- **Overall saving fell from 81% to 79%.** That comes from adding the new questions, not from a regression: the
  existing questions moved by less than 1%.
- **Session overhead** went up to about 3.3k tokens. Six core tools now load upfront (`anthropic/alwaysLoad`), and
  their descriptions grew.

**Caveat.** The baseline here is an idealised, scripted emulation of grep and read, not a live model. In real
Claude Code sessions the field test (T1 to T4) measured ties and one loss in total tokens. In those sessions the
cost was driven by the number of requests and by ToolSearch round trips, which this harness does not model.
Treat these percentages as an upper bound on what the tool can save per question, not as the expected saving
per session. The field-test sessions need re-running locally to measure the fixes.

## Where it wins, and where it doesn't

**Big wins (80 to 96%)** come from questions where grep finds candidates and the agent has to read code to
confirm them:

- Multi-hop "who ends up calling this" through large files: nopCommerce's order email (13.2k → 0.5k tokens,
  14 → 1 calls) and checkout to payment plugin (7.0k → 0.4k).
- References where the name is common or calls go through interfaces: eShop `IOrderRepository.GetAsync`
  (7.8k → 0.6k), `IBasketRepository.UpdateBasketAsync` (7.8k → 0.3k; an unrelated WebApp `UpdateBasketAsync`
  gives grep 5 false matches out of 12).
- Feature flows with trace_flow: SampleShop's POST /api/orders in one call (2.8k → 0.5k, 13 → 1 calls), through
  DI registrations and `Publish` to both notification handlers.
- Wide impact lists: `find_references compact=true` on `ICustomerService.GetCustomerByIdAsync` (151 refs in 60
  files) now fits in one call (7.2k → 1.5k; it took four calls and lost to grep on re-reads before).

**Small wins (18 to 38%)** where one grep line already is the answer: one-file hierarchies, the plugin controller
listing, the payment-method listing, reading one method's source, and the project graph.

## Fixed since the first run (verified)

- Unrestored solutions now warn: "⚠ 6 of 6 projects have unresolved references …; run `dotnet restore`".
- `find_implementations` groups by folder with short names (eShop's 18 handlers: 1,336 → 445 tokens, now 61%
  cheaper than grep instead of 17% dearer) and no longer labels direct generic implementations "(indirect)".
- Ambiguous names answer in one call: `IIntegrationEventHandler` resolves to the generic interface, and
  `describe_symbol Order` describes both matches.
- `find_references compact=true` handles wide fan-out without truncating whole projects.

## Still to fix or build

1. **IdentifiedCommand-style wrappers break trace_flow.** eShop's `PUT /api/orders/cancel` sends
   `IdentifiedCommand<CancelOrderCommand, bool>`. trace_flow fans out to all 7 closed
   `IdentifiedCommandHandler<,>` handlers and reports the inner `Send(command.Command)` as "no handler found", so
   it never reaches `CancelOrderCommandHandler`. Binding the type arguments along the path (T = CancelOrderCommand)
   would resolve it. The plan needs two more trace_flow calls; this question saves 63% instead of ~85%.
2. **Domain events published as `INotification` are lost.** `DispatchDomainEventsAsync` publishes each entity's
   events through the base type, so trace_flow shows "IPublisher.Publish(INotification) ⇒ (no handler found)",
   and `message_handlers OrderCancelledDomainEvent` says "never sent/published in the solution", which is
   misleading. Suggest: when a Publish argument is a base type, list the concrete events created along the path
   (`AddDomainEvent(new OrderCancelledDomainEvent(...))`) and their handlers, and say "published dynamically"
   rather than "never published".
3. **`callers` stops at MediatR handlers.** `callers Order.SetPaidStatus` ends at
   `SetPaidOrderStatusCommandHandler.Handle`; a second call (message_handlers) finds the sender. Continuing upward
   through "sent from" would make it one call.
4. **Wide hierarchy listings repeat long paths.** `type_hierarchy BasePluginController` (35 entries) still costs
   1.3k tokens, only 18% below grep. The folder grouping that find_implementations now uses would help here too.
5. **Tool definitions grew to ~5.4k tokens.** Worth watching as tools are added: on small repos and one-question
   sessions the fixed cost dominates. Shorter descriptions, or fewer, broader tools, pay off directly.

## Not measured yet

- Whether a live model actually chooses CallThread over grep (PLAN.md risk "Claude ignores the tools"). The
  harness is scripted; a live A/B mode with Claude Code headless is the next step and needs an API key.
- Exact token counts: the default counter estimates (chars ÷ 3.5); `--tokenizer anthropic` gives exact ones.
- Cold-start speed with the SQLite index: SampleShop runs with `--no-index` so the fixture stays clean; the two
  real corpora run with the index on.
