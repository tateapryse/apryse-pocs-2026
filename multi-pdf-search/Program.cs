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
            if (args.Length == 0 || args[0] == "help" || args[0] == "-h") { Usage(); return 0; }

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
            var hits = Searcher.Search(idx, clauses);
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

        static void EnableOcr(Dictionary<string, string> opt)
        {
            string res = opt.TryGetValue("resources", out var r) ? r : FindUp("Lib\\Windows");
            if (res != null) PDFNet.AddResourceSearchPath(res);
            if (!pdftron.PDF.OCRModule.IsModuleAvailable())
                throw new Exception("OCR module not found. Pass --resources <dir containing OCRModule.exe>.");
            Console.WriteLine($"OCR enabled (resources: {res})");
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
            var flags = new HashSet<string> { "ocr", "locate" };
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

Query syntax:  invoice total      both words on the same page (AND)
               ""john smith""       exact phrase (whole words, case-insensitive)
               paym*              prefix wildcard
");
    }
}
