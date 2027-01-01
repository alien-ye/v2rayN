import datetime as dt
import json
import tempfile
import unittest
from pathlib import Path

from e2e_matrix import build, export


class MatrixTests(unittest.TestCase):
    def test_boundary_gap_mapping_and_private_output(self):
        with tempfile.TemporaryDirectory() as folder:
            root = Path(folder)
            route = dict(Tag="old", Node="=unsafe</script>", Subscription="sub", PolicyGroup="group")
            start = dt.datetime.fromisoformat("2026-01-01T17:59:30+08:00")
            events = [dict(At=(start+dt.timedelta(seconds=t)).isoformat(), Session="s",
                           Event="Checkpoint", Exit="exit", To=route, From=route) for t in (0, 60, 999)]
            (root / "e2e-usage.jsonl").write_text("\n".join(map(json.dumps, events)), encoding="utf-8")
            catalog = [dict(route, Tag="new", Exit="exit", active=True, slots=[])]
            tables, span = build(root, catalog)
            self.assertEqual(len(tables["nodes"][2]), 1)
            self.assertEqual(tables["nodes"][2][0][4:7], [1, .5, .5])
            self.assertIn("1 段", span)
            export(root, tables, span)
            self.assertNotIn("unsafe</script>", (root / "matrix.html").read_text(encoding="utf-8"))
            self.assertIn("'=unsafe", (root / "nodes.csv").read_text(encoding="utf-8-sig"))
            catalog.append(dict(catalog[0], Tag="second"))
            self.assertEqual(len(build(root, catalog)[0]["nodes"][2]), 3)

    def test_round_and_traffic(self):
        with tempfile.TemporaryDirectory() as folder:
            root = Path(folder)
            logs = root / "e2e-history"
            logs.mkdir()
            r = dict(Tag="one", Subscription="sub", Node="front", PolicyGroup="group")
            timing = dict(Success=True, FirstMs=200, RepeatMs=100, ThirdMs=100, Cost=120, Retried=False)
            sample = dict(Route=r, Timing=timing, Score=121, JitterMs=1)
            common = dict(At="2026-01-01T20:29:30+08:00", Exit="exit")
            row = dict(common, Outcome="Complete", Samples=[sample], Before="one", After="one",
                       InitialState="Peak", Updated=["one"], Evidence=dict(State="Peak", Slow=True))
            shadow = dict(EmaChoice="one", ScoreChoice="one", Samples=[dict(Tag="one", EmaMs=125)])
            with (logs / "rounds-test.jsonl").open("w", encoding="utf-8") as out:
                for i in range(5):
                    updated = dict(row, At=f"2026-01-01T20:3{i}:30+08:00", Session="s" if i < 4 else "new")
                    if i == 4:
                        updated["Samples"] = [dict(sample, Timing=dict(timing, FourthMs=110),
                                                   Scoring=dict(Cost=110, WarmMs=100, ColdSpike=False))]
                    if i == 0:
                        updated["TrafficStall"] = dict(Connections=20, Domains=6)
                    if i in (2, 3):
                        updated.update(Shadow=shadow, Health=dict(Alert=True, EpisodeActive=True, Rechecked=2),
                                       HealthChecks=[sample])
                    out.write(json.dumps(updated)+"\n")
                out.write("{")
            item = dict(Tag="one", Route=r, Host="sample.invalid", Connections=1, Up=10, Down=42)
            (logs / "traffic-test.jsonl").write_text(json.dumps(dict(common, Items=[item])), encoding="utf-8")
            tables, _ = build(root)
            self.assertEqual(tables["nodes"][2][0][8:13], [5, 5, 1, 10, 42])
            self.assertEqual(tables["performance"][2][0][10], 120)
            self.assertEqual(tables["domains"][2][0][:3], ["sample.invalid", "sub", "front"])
            self.assertEqual(tables["evidence"][2][0][7], "Slow")
            self.assertEqual(tables["evidence"][2][-1][7], "Slow TrafficStall")
            self.assertEqual(len(tables["shadow"][2]), 2)
            self.assertEqual(tables["shadow"][2][1][-3:], [120, 120, 120])
            self.assertEqual(tables["shadow"][2][0][-3:], [None, None, None])
            self.assertTrue(tables["evidence"][2][1][-7])
            self.assertTrue(tables["evidence"][2][1][-6])
            self.assertEqual(tables["evidence"][2][1][-2:], [2, 1])
            self.assertEqual(len(tables["probes"][2]), 5)
            self.assertEqual(tables["probes"][2][0][-4:], [110, 110, 100, False])
            self.assertEqual(tables["probes"][2][1][-4:], [None] * 4)
            self.assertEqual(tables["probes"][2][1][20], 125)
            for _, headers, rows in tables.values():
                for values in rows:
                    self.assertEqual(len(headers.split()), len(values))
