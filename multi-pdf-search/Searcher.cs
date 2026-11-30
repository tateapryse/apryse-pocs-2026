using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using pdftron.PDF;
using pdftron.PDF.Annots;
using pdftron.SDF;

namespace MultiPdfSearchPOC
{
    /// <summary>One query clause: a single word, a "quoted phrase", or a prefix* wildcard. Clauses are AND-ed.</summary>
    sealed class Clause
    {
        public string Raw;          // what the user typed (without quotes / '*')
        public string[] Tokens;
        public bool Prefix;
        public Regex Matcher;       // whole-word, case-insensitive, tolerant of any punctuation/whitespace between tokens

        public static List<Clause> Parse(string query)
        {
            var list = new List<Clause>();
            foreach (Match m in Regex.Matches(query, "\"([^\"]+)\"|(\\S+)"))
            {
                bool quoted = m.Groups[1].Success;
                string raw = quoted ? m.Groups[1].Value : m.Groups[2].Value;
                bool prefix = !quoted && raw.EndsWith("*");
                raw = raw.TrimEnd('*');
                var toks = SearchIndex.Tokenize(raw).ToArray();
                if (toks.Length == 0) continue;
                if (toks.Length > 1) prefix = false;   // wildcard only supported on single terms

                const string W = @"[\p{L}\p{N}]";
                string body = string.Join($"(?:[^\\p{{L}}\\p{{N}}])+", toks.Select(Regex.Escape));
                string pattern = $"(?<!{W}){body}{(prefix ? W + "*" : "")}(?!{W})";
                list.Add(new Clause
                {
                    Raw = raw, Tokens = toks, Prefix = prefix,
                    Matcher = new Regex(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)
                });
            }
            return list;
        }
    }

    sealed class PageHit
    {
        public int PageId;
        public double Score;
        public int MatchCount;
        public string Snippet;
    }

    static class Searcher
    {
        // ================================================================== 1) indexed search (fast path)

        public static List<PageHit> Search(SearchIndex idx, List<Clause> clauses)
        {
            if (clauses.Count == 0) return new List<PageHit>();
            int n = idx.Pages.Count;

            // Candidate pages per clause from the inverted index (phrase = intersection of its tokens).
            var perClause = clauses.Select(c =>
            {
                int[] set = null;
                for (int t = 0; t < c.Tokens.Length; t++)
                {
                    int[] p = (c.Prefix && t == c.Tokens.Length - 1) ? idx.GetPrefixPostings(c.Tokens[t]) : idx.GetPostings(c.Tokens[t]);
                    set = set == null ? p : Intersect(set, p);
                }
                return (clause: c, pages: set);
            }).ToList();

            // AND across clauses, smallest list first.
            int[] candidates = null;
            foreach (var pc in perClause.OrderBy(x => x.pages.Length))
                candidates = candidates == null ? pc.pages : Intersect(candidates, pc.pages);

            // Verify phrases / word boundaries against stored page text, score with tf-idf, build snippets.
            var hits = new ConcurrentBag<PageHit>();
            Parallel.ForEach(candidates, pid =>
            {
                string text = idx.Pages[pid].Text;
                double score = 0; int total = 0; Match first = null;
                foreach (var pc in perClause)
                {
                    var ms = pc.clause.Matcher.Matches(text);
                    if (ms.Count == 0) return;                       // phrase not contiguous on this page => reject
                    if (first == null || ms[0].Index < first.Index) first = ms[0];
                    double idf = Math.Log(1.0 + (double)n / Math.Max(1, pc.pages.Length));
                    score += (1 + Math.Log(ms.Count)) * idf;
                    total += ms.Count;
                }
                hits.Add(new PageHit { PageId = pid, Score = score, MatchCount = total, Snippet = MakeSnippet(text, first) });
            });

            return hits.OrderByDescending(h => h.Score).ThenBy(h => h.PageId).ToList();
        }

        static int[] Intersect(int[] a, int[] b)
        {
            var r = new List<int>(Math.Min(a.Length, b.Length));
            int i = 0, j = 0;
            while (i < a.Length && j < b.Length)
            {
                if (a[i] == b[j]) { r.Add(a[i]); i++; j++; }
                else if (a[i] < b[j]) i++; else j++;
            }
            return r.ToArray();
        }

        static string MakeSnippet(string text, Match m, int ctx = 60)
        {
            int s = Math.Max(0, m.Index - ctx), e = Math.Min(text.Length, m.Index + m.Length + ctx);
            return (s > 0 ? "…" : "") + text.Substring(s, m.Index - s) + "[" + m.Value + "]" +
                   text.Substring(m.Index + m.Length, e - m.Index - m.Length) + (e < text.Length ? "…" : "");
        }

        // ================================================================== 2) exact locations (only for hit pages)

        /// <summary>
        /// Re-opens only the documents that matched and runs PDFNet TextSearch restricted to the hit pages,
        /// returning exact quads (for viewer highlighting) and optionally writing highlighted copies.
        /// </summary>
        public static void Locate(SearchIndex idx, List<PageHit> hits, List<Clause> clauses, string annotateDir)
        {
            if (annotateDir != null) Directory.CreateDirectory(annotateDir);

            foreach (var g in hits.GroupBy(h => idx.Pages[h.PageId].DocId))
            {
                var de = idx.Docs[g.Key];
                using (var doc = new PDFDoc(de.Path))
                {
                    doc.InitSecurityHandler();
                    int annotCount = 0;
                    foreach (var h in g.OrderBy(x => idx.Pages[x.PageId].PageNum))
                    {
                        var pe = idx.Pages[h.PageId];
                        if (pe.FromOcr) { Console.WriteLine($"  {Path.GetFileName(de.Path)} p.{pe.PageNum}: (OCR-only page – no text layer in source, page-level hit)"); continue; }

                        foreach (var c in clauses)
                        {
                            foreach (var (matchText, quads) in TextSearchPage(doc, c, pe.PageNum))
                            {
                                var bb = BoundingBox(quads);
                                Console.WriteLine($"  {Path.GetFileName(de.Path)} p.{pe.PageNum}: \"{matchText}\" @ [{bb.x1:F1},{bb.y1:F1},{bb.x2:F1},{bb.y2:F1}]");
                                if (annotateDir != null) { AddHighlight(doc, pe.PageNum, quads); annotCount++; }
                            }
                        }
                    }
                    if (annotateDir != null && annotCount > 0)
                    {
                        string outPath = Path.Combine(annotateDir, Path.GetFileNameWithoutExtension(de.Path) + "_hits.pdf");
                        doc.Save(outPath, SDFDoc.SaveOptions.e_linearized);
                        Console.WriteLine($"  -> wrote {outPath} ({annotCount} highlights)");
                    }
                }
            }
        }

        static IEnumerable<(string text, double[] quads)> TextSearchPage(PDFDoc doc, Clause c, int pageNum)
        {
            var results = new List<(string, double[])>();
            using (var ts = new TextSearch())
            using (var hl = new Highlights())
            {
                int mode = (int)(TextSearch.SearchMode.e_page_stop | TextSearch.SearchMode.e_highlight);
                string pattern;
                if (c.Prefix)
                {
                    mode |= (int)TextSearch.SearchMode.e_reg_expression;
                    pattern = "\\b" + Regex.Escape(c.Raw) + "\\w*";
                }
                else
                {
                    mode |= (int)TextSearch.SearchMode.e_whole_word;
                    pattern = c.Raw;
                }

                ts.Begin(doc, pattern, mode, pageNum, pageNum);
                int pg = 0; string res = "", amb = "";
                while (true)
                {
                    var code = ts.Run(ref pg, ref res, ref amb, hl);
                    if (code == TextSearch.ResultCode.e_found)
                    {
                        var quads = new List<double>();
                        hl.Begin(doc);
                        while (hl.HasNext()) { quads.AddRange(hl.GetCurrentQuads()); hl.Next(); }
                        results.Add((res, quads.ToArray()));
                    }
                    else if (code == TextSearch.ResultCode.e_done) break;
                    // e_page: page boundary – keep going (range is a single page anyway)
                }
            }
            return results;
        }

        static (double x1, double y1, double x2, double y2) BoundingBox(double[] q)
        {
            double x1 = double.MaxValue, y1 = double.MaxValue, x2 = double.MinValue, y2 = double.MinValue;
            for (int i = 0; i + 1 < q.Length; i += 2)
            {
                x1 = Math.Min(x1, q[i]); x2 = Math.Max(x2, q[i]);
                y1 = Math.Min(y1, q[i + 1]); y2 = Math.Max(y2, q[i + 1]);
            }
            return (x1, y1, x2, y2);
        }

        static void AddHighlight(PDFDoc doc, int pageNum, double[] q)
        {
            if (q.Length < 8) return;
            var bb = BoundingBox(q);
            var page = doc.GetPage(pageNum);
            var annot = Highlight.Create(doc.GetSDFDoc(), new Rect(bb.x1, bb.y1, bb.x2, bb.y2));
            for (int i = 0; i < q.Length / 8; i++)
            {
                int o = i * 8;
                annot.SetQuadPoint(i, new QuadPoint(new Point(q[o], q[o + 1]), new Point(q[o + 2], q[o + 3]),
                                                    new Point(q[o + 4], q[o + 5]), new Point(q[o + 6], q[o + 7])));
            }
            annot.SetColor(new ColorPt(1, 1, 0), 3);
            annot.RefreshAppearance();
            page.AnnotPushBack(annot);
        }

        // ================================================================== 3) brute-force baseline (no index)

        /// <summary>Direct TextSearch over every page of every file, in parallel. Good for ad-hoc / small sets; O(corpus) per query.</summary>
        public static void BruteForceScan(string folder, string pattern, int threads)
        {
            var sw = Stopwatch.StartNew();
            var files = Directory.EnumerateFiles(folder, "*.pdf", SearchOption.AllDirectories).ToList();
            var perFile = new ConcurrentDictionary<string, List<int>>();
            long pages = 0;

            Parallel.ForEach(files, new ParallelOptions { MaxDegreeOfParallelism = threads }, f =>
            {
                try
                {
                    using (var doc = new PDFDoc(f))
                    {
                        if (!doc.InitSecurityHandler()) return;
                        System.Threading.Interlocked.Add(ref pages, doc.GetPageCount());
                        using (var ts = new TextSearch())
                        using (var hlNone = new Highlights())
                        {
                            int mode = (int)(TextSearch.SearchMode.e_whole_word | TextSearch.SearchMode.e_page_stop);
                            ts.Begin(doc, pattern, mode, -1, -1);
                            int pg = 0; string res = "", amb = "";
                            var found = new List<int>();
                            while (true)
                            {
                                var code = ts.Run(ref pg, ref res, ref amb, hlNone);
                                if (code == TextSearch.ResultCode.e_found) found.Add(pg);
                                else if (code == TextSearch.ResultCode.e_done) break;
                            }
                            if (found.Count > 0) perFile[f] = found;
                        }
                    }
                }
                catch (Exception ex) { Console.WriteLine($"  skip {Path.GetFileName(f)}: {ex.Message.Split('\n')[0]}"); }
            });

            foreach (var kv in perFile.OrderBy(k => k.Key))
                Console.WriteLine($"  {Path.GetFileName(kv.Key)}: {kv.Value.Count} match(es) on page(s) {string.Join(",", kv.Value.Distinct())}");
            Console.WriteLine($"Brute-force scanned {files.Count} files / {pages} pages: {perFile.Values.Sum(v => v.Count)} matches in {perFile.Count} files, {sw.Elapsed.TotalMilliseconds:F0} ms");
        }
    }
}
