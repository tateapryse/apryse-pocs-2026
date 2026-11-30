# Multi-PDF Keyword Search – Apryse Server SDK POC

Only dependency: PDFNet (`Lib\PDFNet\x64\PDFNet.dll`). Target: .NET Framework 4.8, x64.

## Why "index once, locate on demand"

| Approach | Cost per query | Use when |
|---|---|---|
| **Brute force** (`TextSearch` on every page of every file) | O(entire corpus): parses every page each time | < ~100 files, one-off searches |
| **Index + locate** (this POC) | O(matching pages): inverted-index lookup in microseconds, then `TextSearch` only on hit pages for coordinates | Repeated searches, large corpora, server workloads |

Measured on `Samples\TestFiles` (36 PDFs / 210 pages, 12 threads):
- full index build 3.3 s · incremental re-index (no changes) 0.27 s · index size 231 KB
- query (resident index) **~0.1 ms** vs brute-force scan **2.5–4.3 s**
- exact highlight quads for hits: ~100 ms (only the matched pages are opened)

## Pipeline

```
INGEST (parallel, one PDFDoc per thread)
  PDFDoc → InitSecurityHandler → per page TextExtractor.GetAsText()
        └─ empty page + --ocr → OCRModule.ProcessPDF on a 1-page scratch doc
  → page text + inverted index (term → page ids, delta/varint, gzip) → *.idx
  incremental: unchanged files (size + mtime) are reused without opening them

QUERY
  parse: words (AND) · "phrases" · prefix*
  → intersect postings (smallest first) → candidate pages
  → verify phrase/whole-word with regex on stored page text → tf-idf rank + snippet

LOCATE (optional, hit pages only)
  TextSearch.Begin(doc, pattern, e_whole_word|e_highlight, page, page)
  → Highlights quads (PDF coordinates for WebViewer/UI) → optional Highlight annots
```

## Usage

Prerequisites: .NET SDK 8+ (builds net48), the Apryse Server SDK for .NET Framework (`PDFNetDotNet4`, not included
in this repo), and a license key.

```
set APRYSE_LICENSE_KEY=<your key>
dotnet build -c Release -p:ApryseSdkDir=C:\path	o\PDFNetDotNet4
set E=bin\Release
et48\MultiPdfSearchPOC.exe

%E% index  C:\docs --index docs.idx [--threads 8] [--ocr] [--resources <SDK>\Lib\Windows]
%E% search "\"john smith\" invoice" --index docs.idx --top 20 --locate --annotate out\hits
%E% repl   --index docs.idx          (index stays loaded in memory, like a server)
%E% scan   C:\docs "john smith"      (brute-force baseline, for comparison)
```

`--ocr` needs the OCR module (`OCRModule.exe` in the SDK's `Lib\Windows`); it is auto-detected when the exe runs
inside the SDK tree, otherwise pass `--resources`.

## Production plan

1. **Ingestion service**: watch folder / upload queue → extract → update index. Run OCR **once** at ingestion
   and store the searchable PDF (then `--locate` also works for scanned pages). Track failed/encrypted files.
2. **Search API** (ASP.NET): keep the index resident in memory; `GET /search?q=` returns file/page/snippet;
   `GET /locate?file=&page=&q=` returns quads for the viewer (WebViewer can draw them client-side).
3. **Scale-out of storage** (same Apryse extraction, swap the index store only):
   up to ~1M pages → this in-memory/file index or SQLite FTS5; beyond that or multi-node → Lucene.NET,
   Elasticsearch/OpenSearch, or Azure AI Search. The extraction and locate steps stay unchanged.
4. **Tuning**: `--threads` ≈ physical cores (extraction is CPU-bound); sharding the index per tenant/folder;
   language-specific tokenization (CJK, Thai) and stemming/fuzzy matching if needed.
5. **Edge cases**: password-protected PDFs (pass the password via `InitStdSecurityHandler`), hyphenated
   line breaks, very large files (stream page by page – already done).
