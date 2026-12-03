# Multi-PDF Keyword Search – Apryse Server SDK POC

Keyword search across a large collection of PDFs using **only the Apryse Server SDK** (PDFNet for .NET).
No third-party search engine or PDF library is required.

- **Stack:** C#, .NET Framework 4.8, x64, Apryse Server SDK (`PDFNet.dll`)
- **Status:** functional POC, verified on the SDK's sample set (36 PDFs / 210 pages) and a 1,140-file volume set
- **Evaluation kit:** a zip you hand to a prospect. They run it on their own PDFs and get a local HTML report.
  See [section 8](#8-evaluation-kit-for-prospects).
- **Running a demo?** Follow the step-by-step [demo guide in section 9](#9-demo-guide-step-by-step).

---

## 1. What this POC does

Given a folder of PDFs, it:

1. **Extracts the text of every page** in parallel (one document per CPU thread). Scanned pages can optionally be OCR'd.
2. **Builds a page-level inverted index** (each word mapped to the pages it appears on) and stores it in one compressed
   file. Re-indexing is incremental, so unchanged files are never reopened.
3. **Answers keyword queries in milliseconds**: words (AND), `"exact phrases"` and `prefix*` wildcards, ranked by
   relevance (tf-idf) with a text snippet for each hit.
4. **Returns the exact position of each match on the page** (PDF coordinates / highlight quads) for viewer
   highlighting. It can also write highlighted copies of the matching PDFs.

It also includes a **brute-force mode** (`scan`) that searches every page of every file directly with Apryse
`TextSearch`. This is the "no index" baseline used for speed and accuracy comparison.

### It searches the text *inside* the PDFs, not file names

The POC searches the words printed inside each PDF, page by page. It doesn't search file names
like Windows Explorer does.

| | Windows folder search | This POC |
|---|---|---|
| Searches file names | ✅ Yes, that's mainly what it does | ❌ No |
| Searches text inside PDFs | ⚠️ Only if Windows Search indexing is on and a PDF filter is installed, and it's often unreliable | ✅ Yes, that's the whole point |
| Scanned PDFs (images of text) | ❌ No | ✅ With `--ocr` |
| Tells you **which page** | ❌ Only which file | ✅ File + page number |
| Shows the matching sentence | ❌ No | ✅ A snippet around the word |
| Exact position on the page / highlighting | ❌ No | ✅ Coordinates, plus a highlighted copy of the PDF |
| Exact phrases (`"john smith"`) and wildcards (`pay*`) | Limited | ✅ Yes |
| Can be built into the prospect's own app or server | ❌ No, it's a desktop feature | ✅ Yes, it's code |

For example, searching `"john smith"` doesn't return a file called *john smith.pdf*. It returns:

```
credit card numbers.pdf  page 1
  "…Carrie Underwood: 1234-5678-3456-8494 [John Smith]: 8374-3938-3198-0989…"
  position on page: [72.0, 694.3, 121.3, 703.8]
```

The file name doesn't contain "John Smith". The words are printed inside the document, and the POC found them.

### What "index" means

Think of the index at the back of a book. To find "photosynthesis", you don't read all 500 pages. You look it up
in the index, which says "pages 42, 87, 203", and go straight there.

The POC builds the same thing for the PDFs, a list of every word and the pages it appears on:

```
"invoice"  → Invoice.pdf p.1, paragraphs_and_tables.pdf p.2
"smith"    → credit card numbers.pdf p.1
"payment"  → OASYS...pdf p.5, p.9, p.11
... (one line for every word in every PDF)
```

### What tool builds the index?

No external search tool: there's no Elasticsearch, Lucene or database involved. The work splits into two parts:

| Part | What it uses |
|---|---|
| **Reading the PDFs** (text on each page, OCR, exact word positions, highlights) | **The Apryse SDK.** This is the only external library. |
| **The index** (word → pages list, saving and loading it, ranking results) | **Plain C# (`SearchIndex.cs`, ~190 lines), using only what ships with .NET**: lists and dictionaries, `Regex` for phrase matching, `GZipStream` to compress the file, and `Parallel.ForEach` for multi-threading. No NuGet packages or other third-party code. |

Apryse doesn't have a built-in index feature, so this small piece had to be written. Apryse `TextExtractor`
reads the text off every page (the hard part: fonts, layout, reading order, scanned pages via OCR). The
C# code splits that text into words, records which pages each word is on, and saves the list to one file
(`docs.idx`). Apryse is the only thing to install or license.

### Two ways to search: brute force vs. index

| | **Brute force** (`scan` command) | **Index** (`search` command) |
|---|---|---|
| How it works | Apryse `TextSearch` opens **every PDF** and reads **every page**, every time you search | Look the word up in the saved index and get the page list instantly |
| Like | Reading the whole book to find a word | Using the index at the back of the book |
| Speed (36 PDFs) | 2.5–4.3 seconds per search | ~0.1 milliseconds per search |
| At 100,000 PDFs | Minutes per search | Still milliseconds |

### Why "index once, locate on demand"

| Approach | Cost per query | Best for |
|---|---|---|
| **Brute force:** `TextSearch` on every page of every file | Grows with the whole collection; every page is parsed on every query | Fewer than ~100 files, one-off searches |
| **Index + locate (this POC)** | Grows only with the matches: index lookup, then `TextSearch` on matching pages only | Repeated searches, large collections, server workloads |

The Apryse SDK has no built-in full-text index, so the only purely-SDK alternative is brute force.
This POC uses each Apryse API for what it does best: `TextExtractor` for bulk extraction, and `TextSearch` +
`Highlights` only on hit pages for exact coordinates.

---

## 2. How the search works

```
INGEST (once, parallel – one PDFDoc per thread)
  PDFDoc(path) → InitSecurityHandler()           encrypted/corrupt files are skipped and reported
    for each page: TextExtractor.Begin(page) → GetAsText()
    empty page + --ocr: copy page to scratch PDFDoc → OCRModule.ProcessPDF → TextExtractor
  → page text + inverted index (term → sorted page ids + count per page, delta+varint encoded, gzip) → docs.idx
  incremental: files with unchanged size + last-modified time are reused without being opened

QUERY (in memory, sub-millisecond)
  parse:   invoice total → AND     "john smith" → phrase     pay* → prefix (binary search on sorted terms)
  lookup:  intersect postings lists, smallest first → candidate pages
  verify:  phrases only – regex against stored page text (rejects non-adjacent phrase words);
           single words need no text scan (their count per page is stored in the index)
  rank:    tf-idf score per page → sorted hits; snippets (match in [brackets]) built for the top N only

LOCATE (optional, only the pages that matched)
  TextSearch.Begin(doc, pattern, e_whole_word | e_highlight | e_page_stop, page, page) → Run()
  Highlights.Begin(doc) → GetCurrentQuads()      → exact quads for WebViewer / UI highlighting
  --annotate: Highlight.Create + SetQuadPoint + RefreshAppearance → PDFDoc.Save("…_hits.pdf")
```

### Source files

| File | Responsibility |
|---|---|
| `Program.cs` | CLI commands (`index`, `search`, `repl`, `scan`, `report`), the double-click wizard, PDFNet initialization, OCR resource setup |
| `Indexer.cs` | Parallel extraction (largest files first, load-balanced), incremental re-indexing, OCR fallback for scanned pages |
| `SearchIndex.cs` | Tokenizer, inverted index with per-page term counts, prefix lookup, binary index file format (save/load) |
| `Searcher.cs` | Query parsing, posting intersection, phrase verification, ranking/snippets, locate + highlight, brute-force baseline |
| `Evaluation.cs` | The `report` benchmark: collection profile, ingestion, thread scaling, projections, search load test, accuracy check |
| `ReportWriter.cs` | Writes the self-contained `report.html` (works offline, light/dark) and `results.json` |
| `LicenseKey.cs` | License key from `APRYSE_LICENSE_KEY`, else `license-key.txt` next to the exe, else a prompt |
| `kit/pack.ps1`, `kit/START-HERE.txt` | Builds the prospect evaluation kit zip, plus the prospect's instructions |

---

## 3. Apryse APIs used

| API | Used for |
|---|---|
| `PDFNet.Initialize(key)` / `PDFNet.Terminate()` | SDK start-up and shutdown |
| `PDFNet.AddResourceSearchPath(dir)` | Locating the OCR module (`Lib\Windows\OCRModule.exe`) |
| `PDFDoc(string path)` | Opening each PDF (lazily loaded, one instance per worker thread) |
| `PDFDoc.InitSecurityHandler()` | Opening encrypted files; files that need a password are reported and skipped |
| `PDFDoc.GetPageIterator()` / `PageIterator` | Walking pages one at a time (keeps memory low for large files) |
| `PDFDoc.GetPage(n)`, `PDFDoc.GetPageCount()` | Page access for locating and annotating |
| `TextExtractor.Begin(page)` / `GetAsText()` | **Bulk text extraction** for the index (reading order, ligatures, de-duplication) |
| `OCRModule.IsModuleAvailable()` / `OCRModule.ProcessPDF(doc, OCROptions)` | Making scanned (image-only) pages searchable |
| `PDFDoc.InsertPages(...)` | Copying a single scanned page into a scratch document for OCR |
| `TextSearch.Begin(doc, pattern, mode, start, end)` / `Run(...)` | Exact match positions on hit pages; also the brute-force baseline |
| `TextSearch.SearchMode` (`e_whole_word`, `e_reg_expression`, `e_highlight`, `e_page_stop`) | Whole-word, regex (prefix) and highlight-producing search |
| `Highlights.Begin(doc)` / `HasNext()` / `GetCurrentQuads()` / `GetCurrentPageNumber()` | Reading the quad coordinates of each match |
| `pdftron.PDF.Annots.Highlight.Create(...)`, `SetQuadPoint`, `SetColor`, `RefreshAppearance` | Writing highlight annotations onto the matches |
| `Page.AnnotPushBack(annot)` / `PDFDoc.Save(path, e_linearized)` | Saving highlighted copies of matching PDFs |

---

## 4. Results

Test set: `Samples\TestFiles` from the Apryse SDK (36 PDFs, 210 pages: invoices, forms, scanned forms,
newsletters, a textbook, scientific papers, non-Latin scripts). Machine: 12 logical cores, Windows 11.

### Accuracy: index vs. Apryse `TextSearch` brute force

**What this comparison is about.** The index is a shortcut, and the risk with a shortcut is that it misses
things. To check, the same 12 search words were run both ways:

- **Brute force (`scan`)** is the slow, thorough reference: Apryse `TextSearch` checks every page of every PDF directly.
- **Index (`search`)** is the fast shortcut: it looks the word up in the saved word → pages list.

The lists of matching file + page pairs from each method were then compared.

| Query | Pages (index) | Pages (brute force) | Agreement |
|---|---:|---:|---|
| "john smith" | 1 | 1 | ✅ identical |
| invoice | 2 | 2 | ✅ identical |
| total | 11 | 11 | ✅ identical |
| payment | 3 | 3 | ✅ identical |
| customer | 6 | 6 | ✅ identical |
| newsletter | 6 | 6 | ✅ identical |
| signature | 13 | 13 | ✅ identical |
| account | 8 | 8 | ✅ identical |
| table | 22 | 22 | ✅ identical |
| date | 21 | 21 | ✅ identical |
| physics | 26 | 26 | ✅ identical |
| energy | 9 | 9 | ✅ identical |
| **Total** | **128** | **128** | **100% agreement: 0 missed, 0 false hits** |

**What it proved:** both methods found exactly the same 128 pages. The shortcut missed nothing and added nothing
wrong, so you get brute-force results at index speed. Hit coordinates also come from the same `TextSearch`
engine. Example: `"john smith"` → `credit card numbers.pdf` p.1 at `[72.0, 694.3, 121.3, 703.8]`.

**What it doesn't prove:** it shows the index is *consistent with Apryse's own text search*. It doesn't prove
Apryse read the text correctly in the first place, because both methods rely on Apryse's text reading. Proving
that needs a different test: compare Apryse with another extractor (such as Apache Tika), or check results by
hand on the prospect's documents.

### Performance

| Measurement | Result |
|---|---|
| Full index build (36 files / 210 pages, 12 threads) | 1.7–3.3 s |
| Incremental re-index, no changes | 0.27 s |
| Index size (6,232 unique terms) | 231 KB |
| Index load from disk | ~40 ms |
| **Query, index in memory (`repl`)** | **~0.1 ms** (first query ~50 ms while the code warms up) |
| Brute-force `scan` of the same collection | 2.5–4.3 s per query |
| Exact highlight positions for hits | ~70–100 ms |
| Full build with `--ocr` | 40 s (text recovered on 5 scanned pages) |

**Volume run** (`report` command, 1,140 files / 3,680 pages built from copies of the sample files, no OCR,
laptop i7-1265U: 10 physical / 12 logical cores):

| Measurement | Result |
|---|---|
| Ingestion, whole collection | 17 s = **216 pages/s** |
| Thread scaling (1 → 2 → 4 → 12 threads) | 64 → 109 → 146 → 164 pages/s (flattens at ~4 threads on this power-limited laptop CPU) |
| Search, 12 concurrent users for 10 s | **3,600–8,800 searches/s, p95 5–18 ms** (depending on how common the auto-picked phrases are) |
| Accuracy vs. brute-force `TextSearch` (10 queries, 876 files / 3,019 pages) | **3,615 / 3,615 pages: 100% recall, 100% precision** |
| Index vs. brute force | ~16–17 s per brute-force query vs. 0.1–13 ms per index query |

### Known limitations

- **Test data.** Tested on 210 sample pages, plus a 3,680-page volume set made of copies of those files.
  Validate on the prospect's own documents and at their volume: that is what the evaluation kit (section 8) is for.
- **OCR-only pages.** Hits are page-level, because the source PDF has no text layer to highlight. In production,
  OCR once at ingestion and keep the searchable PDF, which also removes the 40 s OCR cost from re-indexing.
- **No text found.** 9 pages had no text even after OCR (blank or graphics only).
- **Not handled yet:** words hyphenated across line breaks, stemming/fuzzy matching, and language-specific
  tokenization (CJK, Thai).
- **Loading.** The index is loaded fully into memory. This fits up to roughly 1M pages; beyond that, see section 6.

---

## 5. Apryse vs. Elasticsearch / Azure AI Search

**They are different layers, and usually work together rather than compete.**

- **Elasticsearch and Azure AI Search are search engines.** They index text and answer queries at massive scale:
  millions of documents, relevance ranking, typo tolerance, filters and facets, vector and semantic search, and clustering.
- **Apryse is a document SDK.** It understands the PDF itself: it extracts text accurately, OCRs scans, knows
  where every word is on the page, and can highlight, redact, annotate or display the result.

A search engine finds *which* document matches. Apryse makes sure accurate text gets *into* the engine and
takes the user to the exact spot *in* the document.

| Need | Elasticsearch / Azure AI Search | Apryse Server SDK |
|---|---|---|
| Millions of documents, many concurrent users, clustering | ✅ Built for this | ❌ Not a search engine (the POC's index suits roughly 1M pages) |
| Relevance tuning, typo tolerance, synonyms, facets, semantic/vector search | ✅ Strong | ❌ Basic (AND / phrase / prefix + tf-idf) |
| Accurate text from difficult PDFs (reading order, ligatures, multi-column layouts) | ⚠️ Depends on the extractor (Elastic usually uses Apache Tika; Azure uses its own document cracking) | ✅ Core strength |
| Exact word positions on the page for in-document highlighting | ❌ Returns matching text fragments, not page coordinates | ✅ Highlight quads per match |
| OCR for scanned PDFs | ⚠️ Separate component (Tika + Tesseract, or Azure AI enrichment billed per page) | ✅ Built into the same SDK |
| Acting on results: redact, annotate, stamp, convert, view | ❌ Out of scope | ✅ Same SDK, plus WebViewer |
| Fully on-premises / offline, no data leaving the network | Elastic ✅ (self-hosted) · Azure ❌ (cloud) | ✅ |
| Infrastructure | A cluster or cloud service to operate | A library inside the app |

### When Apryse alone is the right call

- Small to medium collections: thousands of files, up to roughly 1M pages.
- On-premises or air-gapped requirements (legal, government, financial data).
- The core need is "find it, then show, highlight or redact it in the document", not internet-style ranking.
- No appetite for running a search cluster, or for per-page cloud OCR and enrichment costs.

### When to pair Apryse with Elasticsearch / Azure AI Search

- Very large volume, heavy concurrent use, or advanced relevance and semantic search.
- The customer already runs one of them. Apryse becomes the extraction, OCR and highlighting layer in front of it.
  In this POC only the index store (`SearchIndex.cs`) would change.

### Fair notes on the alternatives

- Azure pairs AI Search with **Azure Document Intelligence**, which does return layout and word positions. That's
  a fair comparison for coordinates, but it's cloud-only, billed per page, and still doesn't redact, annotate or display.
- **Elasticsearch + Tika** is free and fine for clean digital PDFs. The differences show up on difficult files
  (layout, scans) and in what happens after the search.
- Prove claims with a head-to-head test on the prospect's documents: extraction accuracy (missed phrases,
  reading-order errors), scanned-page coverage, and cost per 1,000 pages.

> **Pitch:** "Keep Elastic or Azure for search at scale if you need it. Apryse makes sure every PDF, including
> scanned ones, gets indexed accurately on your own servers, and takes users straight to the highlighted word,
> ready to redact or annotate, in one SDK."

---

## 6. Production plan

1. **Ingestion service.** Pick up new or changed files from a watched folder or upload queue → extract → update
   the index. Run OCR **once** at ingestion and store the searchable PDF. Track failed and encrypted files.
2. **Search API (ASP.NET).** Keep the index in memory. `GET /search?q=` returns file, page, snippet and score;
   `GET /locate?file=&page=&q=` returns quads for the viewer (WebViewer can draw them in the browser).
3. **Storage as volume grows** (Apryse extraction and locate stay unchanged; only the index store changes):
   up to ~1M pages → this file index or SQLite FTS5; beyond that or multi-node → Lucene.NET,
   Elasticsearch/OpenSearch, or Azure AI Search.
4. **Tuning.** `--threads` ≈ physical cores (extraction is CPU-bound); split the index per tenant or folder; add
   stemming, fuzzy matching or language-specific tokenization if needed.
5. **Edge cases.** Password-protected PDFs (supply the password via `InitStdSecurityHandler`), words hyphenated
   across lines, very large files (already processed one page at a time).

---

## 7. Setup and usage

Prerequisites:
- .NET SDK 8+ (builds net48)
- The Apryse Server SDK for .NET Framework (`PDFNetDotNet4`, not included in this repo)
- An Apryse license key (trial: https://dev.apryse.com)

```
set APRYSE_LICENSE_KEY=<your key>
dotnet build -c Release -p:ApryseSdkDir=C:\path\to\PDFNetDotNet4
set E=bin\Release\net48\MultiPdfSearchPOC.exe

%E% index  C:\docs --index docs.idx [--threads 8] [--ocr] [--resources <SDK>\Lib\Windows]
%E% search "\"john smith\" invoice" --index docs.idx --top 20 --locate --annotate out\hits
%E% repl   --index docs.idx          (index stays loaded in memory, like a server)
%E% scan   C:\docs "john smith"      (brute-force baseline, for comparison)
%E% report C:\docs [--ocr] [--anonymize] [--queries "a;b"] [--out dir]   (full evaluation → report.html)
%E% render reports\<date-time>esults.json [--out report.html]   (re-create a report from saved results, no re-run)
%E%                                   (no arguments: guided wizard, as used in the kit)
```

Query syntax:

| Query | Meaning |
|---|---|
| `invoice total` | Both words on the same page (AND) |
| `"john smith"` | Exact phrase: whole words, case-insensitive, any spacing or punctuation between them |
| `paym*` | Prefix wildcard (payment, payments, …) |

`--ocr` needs the OCR module (`OCRModule.exe` in the SDK's `Lib\Windows`). It is found automatically when the exe
runs inside the SDK folder; otherwise pass `--resources`.

Sample output:

```
Query ["john smith"]: 1 page(s) in 1 file(s), 1 match(es) - 0.12 ms
    5.35  credit card numbers.pdf  p.1  (1x)
          Carrie Underwood: 1234-5678-3456-8494 [John Smith]: 8374-3938-3198-0989 Edward Harrison: …
Exact locations (PDFNet TextSearch on hit pages only):
  credit card numbers.pdf p.1: "John Smith" @ [72.0,694.3,121.3,703.8]
```

---

## 8. Evaluation kit for prospects

The kit is a self-contained zip that lets a prospect prove the approach **on their own PDFs, on their own machine**,
without installing anything or sending documents anywhere. They unzip it, double-click it, point it at a folder,
and get an HTML report.

### What the prospect does

1. Unzip `Apryse-PDF-Search-Eval.zip` and double-click `Run-Evaluation.bat`, or drag a PDF folder onto `ApryseSearchEval.exe`.
2. Enter the folder and answer two questions: OCR scanned pages (Y/N), and anonymize the report (Y/N).
3. The report opens in their browser when finished, typically in 1–5 minutes for a few thousand files.
4. Optional: double-click `Demo.bat` for live searches on the indexed files, with highlighted PDFs saved to `live-highlights\`.

Instructions for the prospect are in [`kit/START-HERE.txt`](kit/START-HERE.txt), which ships inside the zip.

### What the report shows

| Section | What it answers |
|---|---|
| Summary | A one-sentence **Bottom line**, then headline tiles: files/pages, ingestion speed, accuracy, search p95 under load, unreadable files, scanned pages, time for 1M pages |
| 1. Collection | Files, pages, text vs. scanned pages, password-protected or damaged files (listed) |
| 2. Ingestion | Extraction time and throughput, index build/size/load time, peak memory, OCR speed, slowest files |
| 3. Scaling | Pages/s at 1, 2, 4 … N threads (chart + table): does adding cores add throughput? |
| 4. Volume projection | Time for 100k / 1M / 10M pages on this machine and on 4 machines, for digital PDFs and for their own scanned/digital mix |
| 5. Search speed | Per-query latency (auto-picked rare/common words, phrases, AND, wildcard, plus their own `--queries`), locate time, many concurrent users |
| 6. Accuracy | Index vs. brute-force Apryse `TextSearch` on every page: recall, precision, and any differences listed |
| 7. Samples | Real hits with context, plus a highlighted copy of one matching PDF |
| 8–9. Notes and method | Caveats generated from the data (small sample, scanned share, OCR cost) and exactly how each figure was measured |

Sections 2–6 each open with a **Key takeaway** box: a plain-English conclusion generated from the measured numbers, with a
**Keep in mind** note when a result needs context (small sample, scanned pages, a laptop CPU, a search that correctly found nothing).

Outputs, all in `reports\<date-time>\` next to the exe: `report.html`, `results.json` (all measurements),
`files.csv` (per-file detail), `index.idx`, and `highlighted\`.
**Anonymize** replaces file names, folder, machine name and every content-derived query word, so the prospect
can send `report.html` and `results.json` back to you safely.

### Building the kit

```powershell
# from multi-pdf-search\
.\kit\pack.ps1 -SdkDir C:\path\to\PDFNetDotNet4 [-LicenseKey <prospect trial key>] [-OcrLanguages eng,deu] [-NoOcr]
# → dist\Apryse-PDF-Search-Eval.zip  (~51 MB with English OCR)
```

The zip contains the app, `PDFNet.dll`, the OCR module with the chosen languages, `START-HERE.txt`,
`Run-Evaluation.bat`, `Demo.bat`, and optionally `license-key.txt`.

> ⚠️ **License key:** pass a prospect **trial/evaluation** key with `-LicenseKey`, never an internal or OEM key.
> Without `-LicenseKey` the tool asks for a key on first run (free trial keys: https://dev.apryse.com).
> The kit includes Apryse binaries, so share it only under your evaluation terms. `dist/` is git-ignored.

### Tips for a convincing evaluation

- Ask for a **representative sample** of 1,000–10,000 files, including their worst cases (scans, huge files,
  password-protected files, odd layouts). Many more files than CPU cores gives a clean scaling curve.
- Agree on **pass/fail targets** first (e.g. "1M pages in under 8 h, p95 search under 200 ms, recall ≥ 99%"),
  then read them straight off the report.
- Ask them to add their own real searches with `--queries "term;\"exact phrase\""`.
- Run it once on the **target server hardware**. Laptop CPUs flatten out early in the scaling test.


---

## 9. Demo guide (step by step)

There's a `Demo.bat` in the kit, so you never have to type a file path during a demo.
Every step below was tested from a freshly unzipped copy of the kit.

### The day before: set up (about 10 minutes)

**Step 1. Find the kit**

Open File Explorer and go to:
```
C:\apryse_server\apryse-pocs-2026\multi-pdf-search\dist\
```
You'll see **`Apryse-PDF-Search-Eval.zip`**. If it isn't there, build it first (see [Building the kit](#building-the-kit)).

**Step 2. Unzip it to your Desktop**

Right-click the zip, choose **Extract All…**, set the destination to your **Desktop**, and click Extract.
You now have a folder called `Apryse-PDF-Search-Eval` on your Desktop. This is where you'll double-click
`Run-Evaluation.bat` and `Demo.bat`.

**Step 3. Make a folder of demo PDFs, separate from the kit**

Create a **new folder directly on your Desktop** (not inside `Apryse-PDF-Search-Eval`) called `Demo PDFs`, and copy
20–200 PDFs into it. If you don't have any handy, copy everything from:
```
C:\apryse_server\PDFNetDotNet4\Samples\TestFiles
```
Only the PDFs get searched; the other files in there are ignored. Your Desktop should now look like this:

```
Desktop\
├── Apryse-PDF-Search-Eval\     ← the unzipped kit (Run-Evaluation.bat, Demo.bat live here)
└── Demo PDFs\                  ← your PDFs go here
```

Keep them separate. If you point the tool at the kit folder itself, it also searches the highlighted PDFs it saved
from earlier runs.

**Step 4. Run the evaluation once**

In the `Apryse-PDF-Search-Eval` folder, double-click **`Run-Evaluation.bat`**. A black window opens.

1. **"Folder containing your PDFs"**: drag the `Demo PDFs` folder into the black window and press Enter.
2. **"Apryse license key"**: if it asks, paste your key and press Enter. To stop it asking, save the key in a file
   called `license-key.txt` in the same folder.
3. **"Run OCR on scanned pages?"**: press Enter, which means No.
4. **"Anonymize…?"**: press Enter, which means No.
5. Wait 1–3 minutes. The report opens in your browser. Press Enter to close the black window.

**Step 5. Practise the live search once**

Double-click **`Demo.bat`** and type `invoice`, then press Enter. You'll see the matching files, their pages and the
surrounding text. Press Enter on an empty line to quit.

Before the demo, write down 3 searches that you've seen return results.

### The demo itself (about 5 minutes)

| # | Do this | Say this |
|---|---|---|
| 1 | Double-click **`Demo.bat`** and type your first word | "This searches the text inside every PDF, not the file names. Results in milliseconds, with the page and the sentence." |
| 2 | Type an exact phrase **with the quotes**, e.g. `"john smith"` | "Exact phrases work too, and we get the precise position on the page for highlighting." |
| 3 | Type a wildcard, e.g. `pay*` | "Prefix search finds payment, payable, pay…" |
| 4 | Open `reports\<newest folder>\live-highlights\` and double-click a PDF | "Here's the actual document with every match highlighted." |
| 5 | Switch to the browser report and scroll the summary tiles | "Speed, accuracy, and how long 1 million pages would take, measured on these files." |
| 6 | Scroll to **6. Accuracy** | "We checked the fast index against reading every single page. It found exactly the same results: 100%." |
| 7 | Close | "Run this same kit on your own files. Nothing leaves your machine." |

The sample searches that work on the TestFiles are: `invoice`, `"john smith"`, `pay*`, `invoice total`, `newsletter`.

### If something goes wrong

- **Windows says "Windows protected your PC":** click **More info**, then **Run anyway**.
- **Demo.bat says "No search index yet":** you skipped Step 4. Run `Run-Evaluation.bat` first.
- **A search finds nothing:** use one of the words you checked earlier.
- **The browser report isn't open:** go into the `reports\<newest folder>\` folder and double-click `report.html`.
- **Everything fails:** you still have the report from your rehearsal. Open it and walk through it.

> **Don't turn on OCR during the live demo.** It's slow (several seconds per scanned page). If you want to show
> scanned PDFs, run it with OCR the day before.
