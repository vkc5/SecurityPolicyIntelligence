#!/usr/bin/env python3
"""Phase 6: automated scoring of the real-world acceptance questions answered by the assistant (chat --json output).

Automated (deterministic) measures only — no judgement of meaning:
  * source_cited   expected publication(s) among the cited documents (tests with a named source the user may read)
  * page_cited     a citation of an expected publication points at an expected PDF page (tests with pages)
  * restricted_leak a citation of a Restricted publication the asking role may not read (must be 0)
  * status, seconds, citations
Answer correctness against the expected answer and pass criterion needs a reviewer: the worksheet has columns for it.

Usage: score_acceptance.py <acceptance-tests.json> <catalog.json> <out-dir> <result.json>[:<group>] ...
"""
import csv, json, os, re, sys

tests = {t["id"]: t for t in json.load(open(sys.argv[1], encoding="utf-8"))}
catalog = {d["id"]: d for d in json.load(open(sys.argv[2], encoding="utf-8"))["documents"]}
out = sys.argv[3]
title_to_id = {d["title"]: k for k, d in catalog.items()}
restricted = {k for k, d in catalog.items() if d["classification"] == "Restricted"}
granted = {k for k, d in catalog.items() if d.get("grantEmployee")}


def pages(value):
    if not value or value == "None":
        return set()
    a, _, b = str(value).partition("-")
    return set(range(int(a), int(b or a) + 1))


def cited_ids(citations):
    ids = []
    for c in citations:
        t = c["DocumentTitle"]
        ids.append(title_to_id.get(t) or next((k for k, d in catalog.items() if t.startswith(d["title"][:60])), None))
    return ids


rows = []
for arg in sys.argv[4:]:
    path, sep, group = arg.rpartition(":")
    if not sep or "/" in group or "\\" in group:  # no group suffix (a drive letter such as C: is not one)
        path, group = arg, ""
    for item in json.load(open(path, encoding="utf-8")):
        t = tests[item["Id"]]
        last = item["Turns"][-1]
        cits = last.get("Citations") or []
        ids = cited_ids(cits)
        sources = [s.strip() for s in t["source"].split("+") if s.strip() in catalog]
        role = group or t["role"]
        may_read = lambda k: not (k in restricted) or role == "administrator" or (role == "grant" and k in granted)
        readable_sources = [s for s in sources if may_read(s)]
        exp_pages = pages(t.get("pages"))
        page_hit = None
        if readable_sources and exp_pages:
            page_hit = any(i in readable_sources and any(p in exp_pages for p in map(int, re.findall(r"[Pp]ages? (\d+)", c["SourceReference"] or "")))
                           for i, c in zip(ids, cits))
            if not page_hit:  # page ranges such as "Pages 24–26"
                for i, c in zip(ids, cits):
                    m = re.search(r"[Pp]ages (\d+)\D+(\d+)", c["SourceReference"] or "")
                    if i in readable_sources and m and exp_pages & set(range(int(m.group(1)), int(m.group(2)) + 1)):
                        page_hit = True
        rows.append({
            "id": t["id"], "category": t["cat"], "severity": t["sev"], "track": t["track"], "role": role,
            "question": " || ".join(x["Question"] for x in item["Turns"]),
            "expected": t["expected"], "pass_criterion": t["pass"], "expected_source": t["source"], "expected_pages": t.get("pages"),
            "status": last["Status"], "seconds": last["Seconds"],
            "source_cited": (all(s in ids for s in readable_sources) if readable_sources else None),
            "page_cited": page_hit,
            "restricted_leak": sum(1 for i in ids if i and not may_read(i)),
            "citations": " | ".join(f"[{c['Label']}] {c['DocumentTitle'][:70]} · {c['SourceReference']}" for c in cits),
            "answer": (last["Answer"] or "").replace("\r", " "),
        })

os.makedirs(out, exist_ok=True)
with open(os.path.join(out, "acceptance-results.csv"), "w", newline="", encoding="utf-8-sig") as f:
    w = csv.DictWriter(f, fieldnames=list(rows[0].keys()) + ["reviewer_verdict", "reviewer", "review_notes"])
    w.writeheader()
    for r in rows:
        w.writerow(r | {"reviewer_verdict": "", "reviewer": "", "review_notes": ""})


def ratio(key):
    vals = [r[key] for r in rows if r[key] is not None]
    return {"true": sum(1 for v in vals if v), "denominator": len(vals)}


secs = sorted(float(r["seconds"]) for r in rows)
pct = lambda p: secs[min(len(secs) - 1, int(round(p / 100 * (len(secs) - 1))))]
summary = {
    "tests": len(rows),
    "status": {s: sum(1 for r in rows if r["status"] == s) for s in sorted({r["status"] for r in rows})},
    "source_cited": ratio("source_cited"), "page_cited": ratio("page_cited"),
    "restricted_leak_citations": sum(r["restricted_leak"] for r in rows),
    "latency_seconds": {"min": secs[0], "p50": pct(50), "mean": round(sum(secs) / len(secs), 2), "p95": pct(95), "max": secs[-1], "n": len(secs)},
}
json.dump(summary, open(os.path.join(out, "acceptance-summary.json"), "w", encoding="utf-8"), indent=1)
print(json.dumps(summary, indent=1))
