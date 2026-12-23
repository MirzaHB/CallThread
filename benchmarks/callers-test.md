# "Who calls this?" test: rules set before running

Written and committed before any session was run. Earlier sessions suggested CallThread makes "who calls or uses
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
python3 benchmarks/live.py --corpus nopcommerce --set callers --reps 3 --model claude-sonnet-5-6 --tag warm --yes
```
