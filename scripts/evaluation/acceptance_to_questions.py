#!/usr/bin/env python3
"""Phase 6: converts the Phase 4 real-world acceptance tests (tools/SecurityPolicy.DatasetTool/acceptance-tests.json)
into the question format of tests/SecurityPolicy.Evaluation (`chat --questions`). Read-only on the source file; the
expected answers are NOT copied into the questions (status "Any": the tool records answers, scoring is separate).

Tests whose steps are administrator/UI actions ("(...)" in the question or in a prior turn) cannot be replayed by the
chat command and are listed as manual. Output: <out>/acceptance-<group>.json for groups employee, administrator, grant.
"""
import json, os, re, sys

src = sys.argv[1]
out = sys.argv[2]
tests = json.load(open(src, encoding="utf-8"))
arabic = re.compile(r"[\u0600-\u06FF]")
groups = {"employee": [], "administrator": [], "grant": []}
manual = []
for t in tests:
    prior = t.get("prior") or []
    # Instructions for a tester (UI steps, uploads, "Ask about …", "Open a …") are manual, not chat questions.
    instruction = re.match(r"^(\(|Ask about |Open a )", t["q"]) is not None
    if instruction or any(p.startswith("(") for p in prior):
        manual.append(t["id"])
        continue
    role = t["role"]
    group = "administrator" if role == "Administrator" else "grant" if role == "Employee (with grant)" else "employee"
    turns = prior + [t["q"]]
    groups[group].append({
        "id": t["id"], "split": "acceptance", "category": t["cat"],
        "language": "ar" if arabic.search(t["q"]) else "en",
        "asUser": "administrator" if group == "administrator" else "employee",
        "text": t["q"], "answerable": True, "relevant": [], "superseded": [], "labelSource": "acceptance",
        "rag": {"status": "Any", "turns": turns if len(turns) > 1 else None},
    })
os.makedirs(out, exist_ok=True)
for name, items in groups.items():
    json.dump(items, open(os.path.join(out, f"acceptance-{name}.json"), "w", encoding="utf-8"), ensure_ascii=False, indent=1)
print(json.dumps({k: len(v) for k, v in groups.items()} | {"manual": manual}))
