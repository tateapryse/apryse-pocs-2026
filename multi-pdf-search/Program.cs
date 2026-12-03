using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using pdftron;
using pdftron.Common;

namespace MultiPdfSearchPOC
{
    /// <summary>
    /// Multi-PDF keyword search POC using only the Apryse Server SDK (PDFNet).
    ///
    ///   index  &lt;folder&gt;            extract text (parallel) into a page-level inverted index (incremental)
    ///   search "&lt;query&gt;"           query the index: words (AND), "exact phrases", prefix*
    ///          --locate              + exact hit coordinates via PDFNet TextSearch (hit pages only)
    ///          --annotate &lt;dir&gt;      + write highlighted copies of matching PDFs
    ///   repl                         load index once and run many queries (simulates a resident server)
    ///   scan   &lt;folder&gt; "&lt;text&gt;"    brute-force baseline: TextSearch every page, no index
    /// </summary>
    static class Program
    {
        static int Main(string[] args)
        {
            // Double-clicked (no args) or a folder dragged onto the exe => guided evaluation wizard.
            if (args.Length == 0) return Wizard(null);
            if (args.Length == 1 && Directory.Exists(args[0].Trim('"'))) return Wizard(args[0].Trim('"'));
            if (args[0] == "help" || args[0] == "-h" || args[0] == "--help") { Usage(); return 0; }

            if (args[0] == "render")
            {
                // report from a saved results.json: same numbers, latest report layout (no PDFs or license needed)
                var ro = ParseOptions(args.Skip(1).ToArray(), out var rp);
                Require(rp, 1, "render <results.json> [--out report.html]");
                string src = Path.GetFullPath(rp[0]);
                string dst = ro.TryGetValue("out", out var o) ? Path.GetFullPath(o) : Path.Combine(Path.GetDirectoryName(src), "report.html");
                Console.WriteLine("Report: " + ReportWriter.Render(ReportWriter.LoadResults(src), dst));
                return 0;
            }

            var opt = ParseOptions(args.Skip(1).ToArray(), out var positional);
            string indexPath = Path.GetFullPath(opt.TryGetValue("index", out var ip) ? ip : "pdf-search.idx");
            int threads = opt.TryGetValue("threads", out var t) ? int.Parse(t) : Environment.ProcessorCount;

            PDFNet.Initialize(PDFTronLicense.Key);
            try
            {
                switch (args[0])
                {
                    case "index":
                        Require(positional, 1, "index <folder>");
                        bool ocr = opt.ContainsKey("ocr");
                        if (ocr) EnableOcr(opt);
                        Indexer.BuildOrUpdate(positional[0], indexPath, threads, ocr);
                        break;

                    case "search":
                    {
                        Require(positional, 1, "search \"<query>\"");
                        var sw = Stopwatch.StartNew();
                        var idx = SearchIndex.Load(indexPath);
                        Console.WriteLine($"Loaded index ({idx.Docs.Count} files, {idx.Pages.Count} pages) in {sw.ElapsedMilliseconds} ms");
                        RunQuery(idx, string.Join(" ", positional), opt);
                        break;
                    }

                    case "repl":
                    {
                        var idx = SearchIndex.Load(indexPath);
                        Console.WriteLine($"Index loaded: {idx.Docs.Count} files, {idx.Pages.Count} pages. Empty line to quit.");
                        while (true)
                        {
                            Console.Write("query> ");
                            string q = Console.ReadLine();
                            if (string.IsNullOrWhiteSpace(q)) break;
                            RunQuery(idx, q, opt);
                        }
                        break;
                    }

                    case "report":
                    {
                        Require(positional, 1, "report <folder>");
                        var eo = new EvalOptions
                        {
                            Folder = positional[0], Threads = threads,
                            OutDir = opt.TryGetValue("out", out var od) ? Path.GetFullPath(od) : DefaultReportDir(),
                            Ocr = opt.ContainsKey("ocr"), Anonymize = opt.ContainsKey("anonymize"),
                            Scaling = !opt.ContainsKey("no-scaling"), Samples = !opt.ContainsKey("no-samples"),
                            Queries = opt.TryGetValue("queries", out var qs) ? qs.Split(';').ToList() : new List<string>(),
                        };
                        if (opt.TryGetValue("users", out var us)) eo.Users = int.Parse(us);
                        if (opt.TryGetValue("seconds", out var ss)) eo.ConcurrentSeconds = int.Parse(ss);
                        if (opt.TryGetValue("accuracy-pages", out var ap)) eo.AccuracyMaxPages = int.Parse(ap);
                        if (eo.Ocr) EnableOcr(opt);
                        RunReport(eo, open: opt.ContainsKey("open"));
                        break;
                    }

                    case "scan":
                        Require(positional, 2, "scan <folder> \"<text>\"");
                        Searcher.BruteForceScan(positional[0], string.Join(" ", positional.Skip(1)), threads);
                        break;

                    default: Usage(); return 1;
                }
                return 0;
            }
            catch (PDFNetException e) { Console.Error.WriteLine("PDFNet error: " + e.Message); return 2; }
            catch (Exception e) { Console.Error.WriteLine("Error: " + e.Message); return 2; }
            finally { PDFNet.Terminate(); }
        }

        static void RunQuery(SearchIndex idx, string query, Dictionary<string, string> opt)
        {
            int top = opt.TryGetValue("top", out var tp) ? int.Parse(tp) : 20;
            var clauses = Clause.Parse(query);
            var sw = Stopwatch.StartNew();
            var hits = Searcher.Search(idx, clauses, snippets: top);
            double ms = sw.Elapsed.TotalMilliseconds;

            int docCount = hits.Select(h => idx.Pages[h.PageId].DocId).Distinct().Count();
            Console.WriteLine($"Query [{string.Join(" AND ", clauses.Select(c => (c.Tokens.Length > 1 ? $"\"{c.Raw}\"" : c.Raw) + (c.Prefix ? "*" : "")))}]: " +
                              $"{hits.Count} page(s) in {docCount} file(s), {hits.Sum(h => h.MatchCount)} match(es) – {ms:F2} ms");

            foreach (var h in hits.Take(top))
            {
                var pe = idx.Pages[h.PageId];
                Console.WriteLine($"  {h.Score,6:F2}  {Path.GetFileName(idx.Docs[pe.DocId].Path)}  p.{pe.PageNum}  ({h.MatchCount}x){(pe.FromOcr ? " [ocr]" : "")}");
                Console.WriteLine($"          {h.Snippet}");
            }
            if (hits.Count > top) Console.WriteLine($"  … {hits.Count - top} more (use --top N)");

            if (opt.ContainsKey("locate") || opt.ContainsKey("annotate"))
            {
                sw.Restart();
                Console.WriteLine("Exact locations (PDFNet TextSearch on hit pages only):");
                Searcher.Locate(idx, hits.Take(top).ToList(), clauses, opt.TryGetValue("annotate", out var dir) ? Path.GetFullPath(dir) : null);
                Console.WriteLine($"Located in {sw.Elapsed.TotalMilliseconds:F0} ms");
            }
        }

        static void RunReport(EvalOptions eo, bool open)
        {
            var total = Stopwatch.StartNew();
            Console.WriteLine($"Evaluating {Path.GetFullPath(eo.Folder)}");
            Console.WriteLine($"Report folder: {eo.OutDir}");
            var results = Evaluation.Run(eo);
            string html = ReportWriter.Write(results, eo.OutDir);
            Console.WriteLine($"\nDone in {total.Elapsed.TotalMinutes:F1} min. Report: {html}");
            if (open && Environment.GetEnvironmentVariable("APRYSE_EVAL_NO_OPEN") == null) { try { Process.Start(html); } catch { } }
        }

        /// <summary>Guided mode for prospects: ask a few questions, run the evaluation, open the report.</summary>
        static int Wizard(string folder)
        {
            Console.WriteLine("==============================================================");
            Console.WriteLine(" Apryse PDF Search Evaluation Kit");
            Console.WriteLine(" Measures text extraction, indexing, search speed and accuracy");
            Console.WriteLine(" on YOUR PDFs. Everything runs locally - nothing is uploaded.");
            Console.WriteLine("==============================================================\n");
            try
            {
                while (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder))
                {
                    if (folder != null) Console.WriteLine("  Folder not found, try again.");
                    Console.Write("Folder containing your PDFs (you can drag it into this window): ");
                    folder = (Console.ReadLine() ?? "").Trim().Trim('"');
                    if (folder.Length == 0) folder = null;
                }

                PDFNet.Initialize(PDFTronLicense.Key);
                var eo = new EvalOptions { Folder = folder, OutDir = DefaultReportDir() };
                var opt = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

                if (TryEnableOcr(opt, quiet: true))
                    eo.Ocr = Ask("Run OCR on scanned pages? Slower, but makes scanned pages searchable", false);
                eo.Anonymize = Ask("Anonymize file names and words in the report (to share it with Apryse)", false);
                Console.WriteLine();

                RunReport(eo, open: true);
                return 0;
            }
            catch (Exception e) { Console.Error.WriteLine("\nError: " + e.Message); return 2; }
            finally
            {
                try { PDFNet.Terminate(); } catch { }
                Console.Write("\nPress Enter to close...");
                Console.ReadLine();
            }
        }

        static bool Ask(string q, bool def)
        {
            Console.Write($"{q}? [{(def ? "Y/n" : "y/N")}]: ");
            string a = (Console.ReadLine() ?? "").Trim().ToLowerInvariant();
            return a.Length == 0 ? def : a.StartsWith("y");
        }

        static string DefaultReportDir() =>
            Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "reports", DateTime.Now.ToString("yyyyMMdd-HHmmss"));

        static void EnableOcr(Dictionary<string, string> opt)
        {
            if (!TryEnableOcr(opt, quiet: false))
                throw new Exception("OCR module not found. Pass --resources <dir containing OCRModule.exe>.");
        }

        static bool TryEnableOcr(Dictionary<string, string> opt, bool quiet)
        {
            // kit layout: <exe>\ocr\OCRModule.exe ; SDK layout: <sdk>\Lib\Windows\OCRModule.exe
            var candidates = new List<string>();
            if (opt.TryGetValue("resources", out var r)) candidates.Add(r);
            candidates.Add(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "ocr"));
            var up = FindUp("Lib\\Windows"); if (up != null) candidates.Add(up);
            foreach (var c in candidates.Where(Directory.Exists)) PDFNet.AddResourceSearchPath(c);
            bool ok = pdftron.PDF.OCRModule.IsModuleAvailable();
            if (ok && !quiet) Console.WriteLine("OCR enabled");
            return ok;
        }

        static string FindUp(string rel)
        {
            for (var d = new DirectoryInfo(AppDomain.CurrentDomain.BaseDirectory); d != null; d = d.Parent)
            {
                string p = Path.Combine(d.FullName, rel);
                if (Directory.Exists(p)) return p;
            }
            return null;
        }

        static Dictionary<string, string> ParseOptions(string[] a, out List<string> positional)
        {
            var o = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            positional = new List<string>();
            var flags = new HashSet<string> { "ocr", "locate", "anonymize", "no-scaling", "no-samples", "open" };
            for (int i = 0; i < a.Length; i++)
            {
                if (a[i].StartsWith("--"))
                {
                    string k = a[i].Substring(2);
                    if (flags.Contains(k) || i + 1 >= a.Length) o[k] = "true"; else o[k] = a[++i];
                }
                else positional.Add(a[i]);
            }
            return o;
        }

        static void Require(List<string> p, int n, string usage)
        {
            if (p.Count < n) throw new ArgumentException("Usage: MultiPdfSearchPOC " + usage);
        }

        static void Usage() => Console.WriteLine(@"
MultiPdfSearchPOC – keyword search across many PDFs with the Apryse Server SDK

  index  <folder> [--index file.idx] [--threads N] [--ocr] [--resources <dir>]
  search ""<query>"" [--index file.idx] [--top N] [--locate] [--annotate <outDir>]
  repl   [--index file.idx] [--top N] [--locate]
  scan   <folder> ""<text>"" [--threads N]          (brute force, no index)
  report <folder> [--out dir] [--threads N] [--ocr] [--anonymize] [--queries ""a;b;c""]
                  [--users N] [--seconds N] [--accuracy-pages N] [--no-scaling] [--no-samples] [--open]
                  full evaluation on your PDFs -> report.html, results.json, files.csv

  render <results.json> [--out report.html]   re-create a report from saved results (no re-run)

  (no arguments)  guided evaluation wizard - or drag a folder onto the exe

Query syntax:  invoice total      both words on the same page (AND)
               ""john smith""       exact phrase (whole words, case-insensitive)
               paym*              prefix wildcard
");
    }
}
