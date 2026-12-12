"""Self-tests for the harness itself (no .NET needed): python3 -m unittest discover -s benchmarks/tests"""

from __future__ import annotations

import sys
import tempfile
import unittest
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))

from benchlib import baseline, scoring  # noqa: E402
from benchlib.tokens import ApproxCounter  # noqa: E402
import run  # noqa: E402


class CorpusTestCase(unittest.TestCase):
    def setUp(self) -> None:
        self._tmp = tempfile.TemporaryDirectory()
        root = Path(self._tmp.name)
        (root / "src/App").mkdir(parents=True)
        (root / "src/App/obj").mkdir()
        (root / "tests").mkdir()
        (root / "skip").mkdir()
        (root / "src/App/Service.cs").write_text("class Service\n{\n    void Run() => Helper.Go();\n}\n")
        (root / "src/App/obj/Generated.cs").write_text("Helper.Go();\n")
        (root / "tests/ServiceTests.cs").write_text("// Helper.Go in a test\n")
        (root / "skip/Other.cs").write_text("Helper.Go();\n")
        big = ["public class Big", "{"]
        for i in range(400):
            big.append(f"    public void M{i}()" if i % 100 == 0 else f"        Call{i}();")
        big.append("}")
        (root / "src/App/Big.cs").write_text("\n".join(big) + "\n")
        self.corpus = baseline.Corpus(root, exclude=["skip"])

    def tearDown(self) -> None:
        self._tmp.cleanup()


class GrepTests(CorpusTestCase):
    def test_content_mode_prints_path_line_text_and_skips_obj_and_excluded(self) -> None:
        text, hits = baseline.grep(self.corpus, {"pattern": r"Helper\.Go", "type": "cs", "output_mode": "content"})
        self.assertEqual(text.splitlines(), [
            "src/App/Service.cs:3:    void Run() => Helper.Go();",
            "tests/ServiceTests.cs:1:// Helper.Go in a test",
        ])
        self.assertEqual(hits, [("src/App/Service.cs", 3), ("tests/ServiceTests.cs", 1)])

    def test_files_with_matches_has_count_header(self) -> None:
        text, _ = baseline.grep(self.corpus, {"pattern": "Helper", "type": "cs"})
        self.assertEqual(text.splitlines()[0], "Found 2 files")

    def test_path_filter_and_context(self) -> None:
        text, _ = baseline.grep(self.corpus, {"pattern": "Run", "path": "src", "output_mode": "content", "-C": 1})
        self.assertEqual(text.splitlines(), [
            "src/App/Service.cs-2-{",
            "src/App/Service.cs:3:    void Run() => Helper.Go();",
            "src/App/Service.cs-4-}",
        ])

    def test_no_matches(self) -> None:
        text, hits = baseline.grep(self.corpus, {"pattern": "Nope", "output_mode": "content"})
        self.assertEqual((text, hits), ("No matches found", []))


class ReadTests(CorpusTestCase):
    def test_read_is_cat_n_style(self) -> None:
        self.assertEqual(baseline.read(self.corpus, {"file_path": "src/App/Service.cs", "offset": 2, "limit": 2}),
                         "     2\t{\n     3\t    void Run() => Helper.Go();")

    def test_read_hits_reads_small_files_whole_and_large_from_member_header(self) -> None:
        hits = [("src/App/Service.cs", 3), ("src/App/Big.cs", 150), ("src/App/Big.cs", 155), ("tests/ServiceTests.cs", 1)]
        reads = run.expand_read_hits({"exclude": ["tests/"]}, hits, self.corpus)
        self.assertEqual(reads, [
            {"file_path": "src/App/Service.cs"},
            # Line 103 holds "public void M100()", the member that contains lines 150 and 155.
            {"file_path": "src/App/Big.cs", "offset": 101, "limit": 65},
        ])


class ScoringTests(unittest.TestCase):
    def test_parses_grouped_and_inline_locations(self) -> None:
        text = (
            "M:X.Run() — 2 refs in 2 files\n"
            "Proj (2)\n"
            "  src/A.cs\n"
            "    14   A.Create\n"
            "    30   A.Reorder\n"
            "Other  src/B.cs:7\n"
        )
        self.assertEqual(scoring.roslyn_locations(text), {"src/A.cs:14", "src/A.cs:30", "src/B.cs:7"})

    def test_parses_compact_and_folder_grouped_locations(self) -> None:
        text = (
            "M:X.Run() — 3 refs in 2 files\n"
            "Proj (3)\n"
            "  src/A.cs: 12, 40\n"
            "src/Infra/  (Infra)\n"
            "  EfRepo.AddAsync  EfRepo.cs:11\n"
            "Other  src/B.cs:7\n"
        )
        self.assertEqual(scoring.roslyn_locations(text),
                         {"src/A.cs:12", "src/A.cs:40", "src/Infra/EfRepo.cs:11", "src/B.cs:7"})

    def test_location_score(self) -> None:
        score = scoring.score_locations(["a.cs:1", "a.cs:2"], {"a.cs:1", "b.cs:9", "c.cs:3"})
        self.assertEqual((score.found, score.false_positives), (1, 2))
        self.assertAlmostEqual(score.recall, 0.5)

    def test_facts_can_differ_per_side(self) -> None:
        facts = ["Shared", {"label": "A.Create", "roslyn": "A.Create", "baseline": "Task Create("}]
        self.assertEqual(scoring.missing_facts(facts, "Shared Task Create(", "baseline"), [])
        self.assertEqual(scoring.missing_facts(facts, "Shared", "roslyn"), ["A.Create"])


class CostTests(unittest.TestCase):
    def test_cumulative_tokens_model_context_regrowth(self) -> None:
        calls = [{"call_tokens": 1, "result_tokens": 9, "output": ""}, {"call_tokens": 1, "result_tokens": 4, "output": ""}]
        self.assertEqual(run.totals(calls), {"calls": 2, "tokens": 15, "cumulative_tokens": 25, "chars": 0})

    def test_approx_counter(self) -> None:
        self.assertEqual(ApproxCounter().count(""), 0)
        self.assertEqual(ApproxCounter().count("x" * 7), 2)


if __name__ == "__main__":
    unittest.main()
