# "Who calls this?" test: rules set before running

Everything above "Result" was written and committed before any session was run. Earlier sessions suggested CallThread makes "who calls or uses
this?" questions about 14% cheaper on Sonnet, but that group was picked after seeing some results. This test
checks the claim on new questions.

- **Questions:** the 8 in `questions/live.json` under `nopcommerce` / `callers`. They were chosen from the source by
  text search, and CallThread was not run on any of them first. Some are easy for grep on purpose.
- **Sessions:** Claude Sonnet 5.6, medium effort, 3 with CallThread and 3 without, alternating which goes first.
- **Pass:** mean session cost at least 10% lower with CallThread, and its answers no less correct. Facts marked
  missing are checked by hand on both sides before counting.
- **Fail:** anything else. The cost claim is then dropped.
- **Also reported:** time and tokens, which don't affect the verdict. All sessions count; none are discarded unless
  the session itself fails to run.

```bash
python3 benchmarks/live.py --corpus nopcommerce --set callers --reps 3 --model claude-sonnet-5-6 --yes
```

## Result (2026-12-23): pass

The answers and costs are in [data/callers-2026-12-23.json](data/callers-2026-12-23.json).

| Mean per session (8 questions) | CallThread | Without | Difference |
| --- | ---: | ---: | ---: |
| **Cost** | **$0.93** | **$1.11** | **−17%** |
| Fresh input tokens | 107,789 | 130,773 | −18% |
| Cached input tokens | 2,860,985 | 3,450,220 | −17% |
| Output tokens | 20,817 | 24,492 | −15% |
| Time | 166 s | 181 s | −8% |

Session costs: 0.92, 0.95, 0.90 with; 1.15, 1.14, 1.04 without. Every session with it was cheaper than every one
without. With three a side that ordering happens by luck 1 time in 20. Seven of the eight questions were cheaper on
average; the broadest (reward points) cost 5% more.

### Per question

| | Question, as asked | With | Without | Cost |
| --- | --- | ---: | ---: | ---: |
| 1 | What can a visitor do that ends up running IShoppingCartService.MigrateShoppingCartAsync? list every way in, plugins included | $0.208 | $0.283 | -26% |
| 2 | What are all the ways a customer's reward points balance can change through IRewardPointService.AddRewardPointsHistoryEntryAsync? go up to the action or order step that causes it | $0.282 | $0.269 | +5% |
| 3 | I want to add a required parameter to IEncryptionService.CreatePasswordHash. what code has to change, tests included? | $0.076 | $0.089 | -15% |
| 4 | Who calls ICustomerService.ApplyDiscountCouponCodeAsync outside of tests? | $0.040 | $0.071 | -44% |
| 5 | Where do gift card codes get generated? list each place that calls GenerateGiftCardCode and what the user did to get there | $0.138 | $0.155 | -11% |
| 6 | IShoppingCartService.DeleteShoppingCartItemAsync has two overloads. which code calls the one that takes an item id instead of the item itself? | $0.070 | $0.088 | -20% |
| 7 | Would renaming ICustomerService.InsertCustomerAddressAsync break anything? which places call it, plugins and tests included | $0.048 | $0.064 | -25% |
| 8 | What can cause an order to be voided through IOrderProcessingService.VoidOfflineAsync? | $0.063 | $0.094 | -33% |

**Correctness.** All expected facts were found on both sides; the one answer marked down (grep, `CreatePasswordHash`)
gave line numbers instead of some method names. Reading every answer:

- One CallThread answer had a real mistake: it listed registration and first-time Facebook sign-up as ways to
  migrate a cart. They reach the method's caller, but a check there skips the migration. The other five answers,
  three of them from grep, got this right. A call tree shows what can be reached, not which conditions stop it.
- Miscounted totals above a correct list: one CallThread answer, four grep answers.

**Limits.** One codebase, one model, eight questions written by the tool's author, three sessions a side.
