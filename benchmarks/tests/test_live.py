import json
import re
import sys
import unittest
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
import live  # noqa: E402


class LiveTests(unittest.TestCase):
    def test_turn_costs_are_differences_of_the_running_total(self) -> None:
        costs = live.turn_costs([{"session_cost": 0.3}, {"session_cost": 0.5}, {"session_cost": 0.6}])
        self.assertEqual([0.3, 0.2, 0.1], [round(c, 6) for c in costs])

    def test_read_turn_stops_at_the_result_and_counts_requests_once(self) -> None:
        use = {"type": "tool_use", "name": "mcp__callthread__trace_flow"}
        events = [
            {"type": "assistant", "message": {"id": "a", "content": [use]}},
            {"type": "assistant", "message": {"id": "a", "content": [use]}},
            {"type": "result", "result": "done", "total_cost_usd": 0.1, "usage": {"input_tokens": 1, "cache_creation_input_tokens": 2, "output_tokens": 3}},
            {"type": "result", "result": "next question"},
        ]
        turn = live.read_turn(iter(json.dumps(e) for e in events))
        self.assertEqual(("done", 1, 3, {"trace_flow": 2}), (turn["answer"], turn["requests"], turn["input"], turn["tools"]))

    def test_grade_lists_missing_facts(self) -> None:
        self.assertEqual(["store"], live.grade("uses gRPC", {"transport": "gRPC", "store": "Redis"}))

    def test_every_fact_is_a_valid_pattern(self) -> None:
        sets = json.loads((live.HERE / "questions" / "live.json").read_text())
        for question in (q for corpus in sets.values() for questions in corpus.values() for q in questions):
            for pattern in question["facts"].values():
                re.compile(pattern)


if __name__ == "__main__":
    unittest.main()
