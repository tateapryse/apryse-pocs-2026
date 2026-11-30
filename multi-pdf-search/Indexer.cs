using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using pdftron.PDF;

namespace MultiPdfSearchPOC
{
    /// <summary>Result of extracting one file (with timings, used by the evaluation report).</summary>
    sealed class Extracted
    {
        public DocEntry Doc;
        public List<PageEntry> Pages;
        public double ElapsedMs;      // total time spent on this file (open + extract + OCR)
        public double OcrMs;          // portion of ElapsedMs spent in OCR
        public int OcrPagesTried;
    }

    /// <summary>
    /// Builds / incrementally updates a SearchIndex from a folder of PDFs.
    /// Extraction runs in parallel: one PDFDoc per worker thread (PDFNet is safe for concurrent, separate documents).
    /// </summary>
    static class Indexer
    {
        static readonly Regex Spaces = new Regex(@"[^\S\n]+", RegexOptions.Compiled);     // whitespace except newline
        static readonly Regex Breaks = new Regex(@" ?\n[\s]*", RegexOptions.Compiled);     // any run containing a newline

        /// <summary>Collapse whitespace but keep one '\n' per line break (phrase search still matches across lines).</summary>
        public static string Normalize(string raw) => Breaks.Replace(Spaces.Replace(raw ?? "", " "), "\n").Trim();

        public static List<string> ListPdfs(string folder) =>
            Directory.EnumerateFiles(folder, "*.pdf", SearchOption.AllDirectories)
                     .Select(Path.GetFullPath)
                     .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
                     .ToList();

        public static SearchIndex BuildOrUpdate(string folder, string indexPath, int threads, bool ocr)
        {
            var sw = Stopwatch.StartNew();

            // 1. Previous index (if any) => reuse every unchanged file without re-opening it.
            SearchIndex old = File.Exists(indexPath) ? SearchIndex.Load(indexPath) : null;
            var oldByPath = old?.Docs.Select((d, i) => (d, i))
                               .ToDictionary(t => t.d.Path, t => t.i, StringComparer.OrdinalIgnoreCase)
                            ?? new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

            var files = ListPdfs(folder);
            var results = new Extracted[files.Count];
            var toExtract = new List<int>();
            int reused = 0;

            for (int i = 0; i < files.Count; i++)
            {
                var fi = new FileInfo(files[i]);
                if (old != null && oldByPath.TryGetValue(files[i], out int oi))
                {
                    var od = old.Docs[oi];
                    if (od.Size == fi.Length && od.LastWriteUtcTicks == fi.LastWriteTimeUtc.Ticks)
                    {
                        var pages = old.Pages.Skip(od.FirstPageId).Take(od.PageCount).ToList();
                        results[i] = new Extracted { Doc = od, Pages = pages };
                        reused++;
                        continue;
                    }
                }
                toExtract.Add(i);
            }

            Console.WriteLine($"Files: {files.Count}  (unchanged/reused: {reused}, to extract: {toExtract.Count}, threads: {threads})");

            // 2. Parallel extraction of new / changed files.
            var extracted = ExtractAll(toExtract.Select(i => files[i]).ToList(), threads, ocr, sw);
            for (int k = 0; k < toExtract.Count; k++) results[toExtract[k]] = extracted[k];

            // 3. Assemble a fresh index (deleted files simply drop out) and build postings.
            var idx = Assemble(results);
            idx.Save(indexPath);

            Console.WriteLine($"Indexed {idx.Docs.Count} files / {idx.Pages.Count} pages / {idx.TermCount} unique terms in {sw.Elapsed.TotalSeconds:F2}s");
            Console.WriteLine($"Index file: {indexPath} ({new FileInfo(indexPath).Length / 1024.0:F1} KB)");
            int ocrPages = idx.Pages.Count(p => p.FromOcr);
            int emptyPages = idx.Pages.Count(p => p.Text.Length == 0);
            if (ocrPages > 0) Console.WriteLine($"Pages text-recovered via OCR: {ocrPages}");
            if (emptyPages > 0) Console.WriteLine($"Pages with no text (likely scanned{(ocr ? "" : " - re-run with --ocr")}): {emptyPages}");
            foreach (var f in idx.Docs.Where(d => d.Status != "ok")) Console.WriteLine($"  SKIPPED {Path.GetFileName(f.Path)}: {f.Status}");
            return idx;
        }

        /// <summary>Extracts the given files in parallel. Result order matches the input order.</summary>
        public static Extracted[] ExtractAll(IList<string> files, int threads, bool ocr, Stopwatch clock = null, bool quiet = false)
        {
            clock = clock ?? Stopwatch.StartNew();
            var results = new Extracted[files.Count];
            int done = 0; long pagesDone = 0;
            int step = Math.Max(25, files.Count / 20);

            // Largest files first + one-at-a-time hand-out (no chunking): a big file started last would
            // otherwise leave all other threads idle while it finishes.
            var order = Enumerable.Range(0, files.Count)
                                  .OrderByDescending(i => { try { return new FileInfo(files[i]).Length; } catch { return 0L; } })
                                  .ToList();
            var partitioner = System.Collections.Concurrent.Partitioner.Create(order, System.Collections.Concurrent.EnumerablePartitionerOptions.NoBuffering);

            Parallel.ForEach(partitioner, new ParallelOptions { MaxDegreeOfParallelism = threads }, i =>
            {
                results[i] = ExtractFile(files[i], ocr);
                Interlocked.Add(ref pagesDone, results[i].Pages.Count);
                int n = Interlocked.Increment(ref done);
                if (!quiet && (n % step == 0 || n == files.Count))
                    Console.WriteLine($"  extracted {n}/{files.Count} files, {Interlocked.Read(ref pagesDone)} pages, {clock.Elapsed.TotalSeconds:F1}s");
            });
            return results;
        }

        /// <summary>Combines extraction results into an index (assigns doc ids / page ids) and builds postings.</summary>
        public static SearchIndex Assemble(IEnumerable<Extracted> results)
        {
            var idx = new SearchIndex();
            foreach (var r in results)
            {
                int docId = idx.Docs.Count;
                r.Doc.FirstPageId = idx.Pages.Count;
                r.Doc.PageCount = r.Pages.Count;
                idx.Docs.Add(r.Doc);
                foreach (var p in r.Pages) { p.DocId = docId; idx.Pages.Add(p); }
            }
            idx.BuildPostings();
            return idx;
        }

        public static Extracted ExtractFile(string path, bool ocr)
        {
            var sw = Stopwatch.StartNew();
            var fi = new FileInfo(path);
            var entry = new DocEntry { Path = path, Size = fi.Length, LastWriteUtcTicks = fi.LastWriteTimeUtc.Ticks };
            var result = new Extracted { Doc = entry, Pages = new List<PageEntry>() };
            try
            {
                using (var doc = new PDFDoc(path))
                {
                    if (!doc.InitSecurityHandler())
                    {
                        entry.Status = "encrypted (needs password)";
                        return result;
                    }

                    int pageNum = 0;
                    using (var te = new TextExtractor())
                    {
                        for (PageIterator it = doc.GetPageIterator(); it.HasNext(); it.Next())
                        {
                            pageNum++;
                            te.Begin(it.Current());
                            string text = Normalize(te.GetAsText());
                            bool fromOcr = false;

                            if (text.Length == 0 && ocr)
                            {
                                var osw = Stopwatch.StartNew();
                                text = OcrPage(doc, pageNum);
                                result.OcrMs += osw.Elapsed.TotalMilliseconds;
                                result.OcrPagesTried++;
                                fromOcr = text.Length > 0;
                            }
                            result.Pages.Add(new PageEntry { PageNum = pageNum, Text = text, FromOcr = fromOcr });
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                entry.Status = "error: " + ex.Message.Split('\n')[0].Trim();
            }
            finally
            {
                result.ElapsedMs = sw.Elapsed.TotalMilliseconds;
            }
            return result;
        }

        /// <summary>
        /// Scanned page fallback: copy just that page into a scratch doc, OCR it in memory, extract the text.
        /// (Production recommendation: OCR once at ingestion and persist the searchable PDF instead.)
        /// </summary>
        static string OcrPage(PDFDoc src, int pageNum)
        {
            try
            {
                using (var scratch = new PDFDoc())
                {
                    scratch.InsertPages(0, src, pageNum, pageNum, PDFDoc.InsertFlag.e_none);
                    OCRModule.ProcessPDF(scratch, new OCROptions());
                    using (var te = new TextExtractor())
                    {
                        te.Begin(scratch.GetPage(1));
                        return Normalize(te.GetAsText());
                    }
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"    OCR failed on page {pageNum}: {ex.Message.Split('\n')[0]}");
                return "";
            }
        }
    }
}
