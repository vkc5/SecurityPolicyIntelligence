#!/usr/bin/env python3
"""Phase 6 performance and bounded-concurrency measurements against the ISOLATED API (restored copy), standard library only.

  perf.py search  <out.json>                    search latency (keyword/semantic/hybrid × query types), sequential
  perf.py browse  <out.json>                    document list/details/dashboard/notifications latency, sequential
  perf.py ai      <out.json> <questions.txt> N  N assistant questions, sequential (one conversation each)
  perf.py load    <out.json> <questions.txt> <users> <requests-per-user> [kind]
                                                 bounded concurrency: <users> parallel clients (kind = ai | search | mixed)
Environment: SPI_EVAL_PASSWORD; API (default https://localhost:7102; the development port 7002 is refused).
Every request records wall-clock latency, HTTP status and (for the assistant) the answer status. Nothing is retried.
"""
import json, os, ssl, statistics, sys, threading, time, urllib.error, urllib.parse, urllib.request

API = os.environ.get("API", "https://localhost:7102")
if "7002" in API:
    sys.exit("refusing the development API")
CTX = ssl.create_default_context()
CTX.check_hostname = False
CTX.verify_mode = ssl.CERT_NONE


def call(method, path, token=None, body=None, timeout=600):
    data = json.dumps(body).encode() if body is not None else None
    req = urllib.request.Request(API + path, data=data, method=method)
    req.add_header("Content-Type", "application/json")
    if token:
        req.add_header("Authorization", "Bearer " + token)
    t0 = time.perf_counter()
    try:
        with urllib.request.urlopen(req, context=CTX, timeout=timeout) as r:
            payload = r.read()
            status = r.status
    except urllib.error.HTTPError as e:
        payload, status = e.read(), e.code
    except Exception as e:  # timeouts, refused connections
        return {"status": 0, "ms": (time.perf_counter() - t0) * 1000, "error": type(e).__name__}
    ms = (time.perf_counter() - t0) * 1000
    try:
        parsed = json.loads(payload) if payload else None
    except ValueError:
        parsed = None
    return {"status": status, "ms": ms, "json": parsed}


def login(email):
    r = call("POST", "/api/v1/auth/login", body={"email": email, "password": os.environ["SPI_EVAL_PASSWORD"]})
    return r["json"]["sessionToken"]


def stats(values):
    v = sorted(values)
    if not v:
        return None
    q = lambda p: v[min(len(v) - 1, max(0, int(round(p / 100 * (len(v) - 1)))))]
    out = {"n": len(v), "min": round(v[0], 1), "p50": round(q(50), 1), "mean": round(statistics.mean(v), 1), "p95": round(q(95), 1), "max": round(v[-1], 1)}
    if len(v) >= 100:
        out["p99"] = round(q(99), 1)
    return out


def summarize(rows, key=lambda r: r["name"]):
    groups = {}
    for r in rows:
        groups.setdefault(key(r), []).append(r)
    return {k: {"latency_ms": stats([r["ms"] for r in g if r["status"] == 200]), "requests": len(g),
                "errors": sum(1 for r in g if r["status"] != 200), "statuses": sorted({r["status"] for r in g})} for k, g in groups.items()}


def ask(token, question):
    conv = call("POST", "/api/v1/assistant/conversations", token, {"title": "P6 perf"})
    if conv["status"] not in (200, 201):
        return {"status": conv["status"], "ms": conv["ms"], "answer_status": None}
    cid = conv["json"]["id"]
    r = call("POST", f"/api/v1/assistant/conversations/{cid}/messages", token, {"question": question})
    answer = (r.get("json") or {}).get("answer") or {}
    call("DELETE", f"/api/v1/assistant/conversations/{cid}", token)
    return {"status": r["status"], "ms": r["ms"], "answer_status": answer.get("status"), "error": r.get("error")}


SEARCHES = [
    ("simple word", "q=password"),
    ("publication identifier", "q=SP%20800-63B"),
    ("control identifier", "q=AC-2"),
    ("natural language", "q=" + urllib.parse.quote("how long must a password be when it is the only factor")),
    ("filters + sort", "q=incident&language=en&format=pdf&sort=newest"),
    ("pagination page 3", "q=security&page=3&pageSize=20"),
    ("browse (no text)", "pageSize=20"),
]


def run_search(out):
    token = login("eval.employee@example.test")
    rows = []
    for mode in ("keyword", "semantic", "hybrid"):
        for name, qs in SEARCHES:
            for i in range(11):  # first call per combination = warm-up, excluded
                r = call("GET", f"/api/v1/search?{qs}&mode={mode}", token)
                if i:
                    rows.append({"name": f"{mode} | {name}", "mode": mode, "status": r["status"], "ms": r["ms"],
                                 "total": (r.get("json") or {}).get("totalCount"), "mode_used": (r.get("json") or {}).get("modeUsed")})
    result = {"rows": rows, "summary": summarize(rows), "by_mode": summarize(rows, key=lambda r: r["mode"])}
    json.dump(result, open(out, "w"), indent=1)
    print(json.dumps(result["by_mode"], indent=1))


def run_browse(out):
    token = login("eval.employee@example.test")
    docs = call("GET", "/api/v1/documents?pageSize=20", token)["json"]["items"]
    paths = [("document list", "/api/v1/documents?pageSize=20"), ("document list page 3", "/api/v1/documents?page=3&pageSize=20"),
             ("document details", f"/api/v1/documents/{docs[0]['id']}"), ("version history", f"/api/v1/documents/{docs[0]['id']}/versions"),
             ("employee dashboard", "/api/v1/dashboard/employee"), ("notifications", "/api/v1/notifications"), ("bookmarks", "/api/v1/bookmarks"),
             ("conversations", "/api/v1/assistant/conversations")]
    rows = []
    for name, p in paths:
        for i in range(21):
            r = call("GET", p, token)
            if i:
                rows.append({"name": name, "status": r["status"], "ms": r["ms"]})
    result = {"rows": rows, "summary": summarize(rows)}
    json.dump(result, open(out, "w"), indent=1)
    print(json.dumps(result["summary"], indent=1))


def run_ai(out, questions, n):
    token = login("eval.employee@example.test")
    rows = []
    for q in questions[:n]:
        r = ask(token, q)
        rows.append({"name": "assistant", "question": q, **r})
        print(f"{r['status']} {r.get('answer_status')} {r['ms'] / 1000:.1f}s  {q[:70]}", flush=True)
    result = {"rows": rows, "summary": summarize(rows)}
    json.dump(result, open(out, "w"), indent=1)
    print(json.dumps(result["summary"], indent=1))


def run_load(out, questions, users, per_user, kind="ai"):
    tokens = [login("eval.employee@example.test") for _ in range(users)]
    rows, lock = [], threading.Lock()
    start = threading.Barrier(users)

    def worker(u):
        start.wait()
        for i in range(per_user):
            if kind == "ai" or (kind == "mixed" and u % 2 == 0):
                r = ask(tokens[u], questions[(u * per_user + i) % len(questions)])
                name = "assistant"
            else:
                mode = ("keyword", "semantic", "hybrid")[i % 3]
                r = call("GET", f"/api/v1/search?{SEARCHES[(u + i) % len(SEARCHES)][1]}&mode={mode}", tokens[u])
                name = "search"
            with lock:
                rows.append({"name": name, "user": u, "t": time.time(), **{k: v for k, v in r.items() if k != "json"}})

    t0 = time.time()
    threads = [threading.Thread(target=worker, args=(u,)) for u in range(users)]
    for t in threads:
        t.start()
    for t in threads:
        t.join()
    wall = time.time() - t0
    result = {"users": users, "per_user": per_user, "kind": kind, "wall_seconds": round(wall, 1),
              "throughput_per_min": round(len(rows) / wall * 60, 2), "rows": rows, "summary": summarize(rows),
              "answer_statuses": {s: sum(1 for r in rows if r.get("answer_status") == s) for s in {r.get("answer_status") for r in rows}}}
    json.dump(result, open(out, "w"), indent=1, default=str)
    print(json.dumps({k: v for k, v in result.items() if k != "rows"}, indent=1, default=str))


if __name__ == "__main__":
    cmd, out = sys.argv[1], sys.argv[2]
    if cmd == "search":
        run_search(out)
    elif cmd == "browse":
        run_browse(out)
    else:
        qs = [l.strip() for l in open(sys.argv[3], encoding="utf-8") if l.strip()]
        if cmd == "ai":
            run_ai(out, qs, int(sys.argv[4]))
        else:
            run_load(out, qs, int(sys.argv[4]), int(sys.argv[5]), sys.argv[6] if len(sys.argv) > 6 else "ai")
