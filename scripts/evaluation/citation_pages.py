#!/usr/bin/env python3
"""Phase 6 citation fidelity check (6.6): do the pages the assistant cites contain the evidence in the ORIGINAL file?

For every acceptance answer that cites the expected publication, the cited page numbers (from the server-built source
reference) are extracted from the stored original PDF with `pdftotext` and searched for the expected quote from the
acceptance test (normalized: case, whitespace, hyphenation and ligatures ignored; the first 8 words of the quote).
Also checks that each quote is on the labelled pages (label sanity, independent of the system).

Usage: citation_pages.py <acceptance-tests.json> <catalog.json> <results.csv> <files.txt> <documents-root> <out.json>
files.txt: "title|storedFileIdentifier|version|contentType" lines (current version first), from the restored copy.
"""
import csv, json, re, subprocess, sys, unicodedata

tests = {t["id"]: t for t in json.load(open(sys.argv[1], encoding="utf-8"))}
catalog = {d["id"]: d for d in json.load(open(sys.argv[2], encoding="utf-8"))["documents"]}
rows = list(csv.DictReader(open(sys.argv[3], encoding="utf-8-sig")))
files = {}
for line in open(sys.argv[4], encoding="utf-8"):
    title, ident, version, ctype = line.rstrip("\n").split("|")
    files.setdefault(title, (ident, ctype))  # first = highest version
root = sys.argv[5]


def norm(text):
    text = unicodedata.normalize("NFKC", text).lower().replace("­", "")
    text = re.sub(r"-\s*\n\s*", "", text)
    return re.sub(r"[^\w]+", " ", text).strip()


def page_text(source_id, page):
    ident, ctype = files[catalog[source_id]["title"]]
    if ctype != "application/pdf":
        return None
    path = f"{root}/{ident[:2]}/{ident}.bin"
    out = subprocess.run(["pdftotext", "-q", "-f", str(page), "-l", str(page), "-layout", path, "-"], capture_output=True)
    return norm(out.stdout.decode("utf-8", "replace"))


def cited_pages(reference):
    m = re.search(r"Pages? (\d+)(?:\D(\d+))?", reference or "")
    if not m:
        return []
    a, b = int(m.group(1)), int(m.group(2) or m.group(1))
    return list(range(a, b + 1)) if b - a < 10 else [a]


def quote_key(quote):
    words = norm(quote).split()
    return " ".join(words[:8])


results = []
for r in rows:
    t = tests[r["id"]]
    source = t["source"].strip()
    if not t.get("quote") or source not in catalog or r["status"] != "Answered" or catalog[source]["title"] not in files:
        continue
    key = quote_key(t["quote"])
    title = catalog[source]["title"]
    expected_pages = [int(p) for p in re.findall(r"\d+", str(t.get("pages") or ""))]
    labelled = None
    if expected_pages:
        span = range(expected_pages[0], expected_pages[-1] + 1)
        texts = [page_text(source, p) for p in span]
        labelled = None if any(x is None for x in texts) else any(key in x for x in texts)
    citations = []
    for part in r["citations"].split(" | "):
        if not part or title[:70] not in part:
            continue
        pages = cited_pages(part.split(" · ", 1)[1] if " · " in part else "")
        texts = [page_text(source, p) for p in pages]
        citations.append({"reference": part[:160], "pages": pages,
                          "quote_on_cited_pages": None if not pages or any(x is None for x in texts) else any(key in x for x in texts)})
    results.append({"id": r["id"], "source": source, "quote_key": key, "labelled_pages": t.get("pages"),
                    "quote_on_labelled_pages": labelled, "citations": citations,
                    "any_citation_contains_quote": any(c["quote_on_cited_pages"] for c in citations) if citations else None})

summary = {
    "answers_checked": len(results),
    "with_citation_of_expected_document": sum(1 for x in results if x["citations"]),
    "any_cited_page_contains_quote": sum(1 for x in results if x["any_citation_contains_quote"]),
    "citations_checked": sum(len(x["citations"]) for x in results),
    "citations_containing_quote": sum(1 for x in results for c in x["citations"] if c["quote_on_cited_pages"]),
    "labels_quote_found_on_labelled_pages": sum(1 for x in results if x["quote_on_labelled_pages"]),
    "labels_checked": sum(1 for x in results if x["quote_on_labelled_pages"] is not None),
}
json.dump({"summary": summary, "results": results}, open(sys.argv[6], "w", encoding="utf-8"), ensure_ascii=False, indent=1)
print(json.dumps(summary, indent=1))
