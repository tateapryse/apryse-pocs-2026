using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using pdftron;

namespace MultiPdfSearchPOC
{
    // =====================================================================================================
    //  Result model (serialized to results.json and rendered into report.html)
    // =====================================================================================================

    sealed class FileRow { public string Name; public int Pages; public double SizeMB; public double Ms; public string Status; public int EmptyPages; public int OcrPages; }
    sealed class ScalePoint { public int Threads; public double Seconds; public double PagesPerSec; public double Speedup; public double Efficiency; }
    sealed class Projection { public long Pages; public double HoursDigital; public double HoursDigital4; public double HoursMix; public double HoursMix4; }
    sealed class QueryRow
    {
        public string Query; public string Kind; public int HitPages; public int HitFiles; public int Matches;
        public double P50Ms; public double P95Ms; public double LocateMs; public int Located;
    }
    sealed class ConcurrencyResult { public int Users; public double Seconds; public long Queries; public double Qps; public double P50Ms; public double P95Ms; public double P99Ms; public double MaxMs; }
    sealed class AccuracyRow { public string Query; public int IndexPages; public int BrutePages; public int Both; public double BruteMs; public double IndexMs; }
    sealed class Discrepancy { public string Query; public string File; public int Page; public string FoundBy; }
    sealed class AccuracyResult
    {
        public int Files; public long Pages; public List<AccuracyRow> Rows = new List<AccuracyRow>(); public List<Discrepancy> Discrepancies = new List<Discrepancy>();
        public int TotalIndex; public int TotalBrute; public int TotalBoth; public double Recall; public double Precision; public double AvgSpeedup;
    }
    sealed class SampleHit { public string File; public int Page; public string Snippet; }
    sealed class SampleResult { public string Query; public List<SampleHit> Hits = new List<SampleHit>(); public string HighlightedPdf; }

    sealed class EvalResults
    {
        public string Title = "Apryse Server SDK – PDF Search Evaluation";
        public string GeneratedLocal, Machine, Cpu, Os, SdkVersion, Folder, ToolVersion = "1.0";
        public int LogicalCores, PhysicalCores; public double RamGB; public bool Anonymized, OcrRequested, OcrUsed;

        // collection profile
        public int Files, FilesOk, FilesEncrypted, FilesError;
        public long Pages, TextPages, EmptyPages, OcrPages;
        public double TotalMB; public int MaxPagesInFile; public double AvgPagesPerFile;

        // ingestion
        public int Threads; public double ExtractSeconds, IndexBuildSeconds, IndexSaveSeconds, PagesPerSec, FilesPerSec, MBPerSec;
        public double PeakMemoryMB, IndexMB, IndexKBPer1kPages, IndexLoadMs; public int UniqueTerms;
        public double OcrSecondsCpu, OcrSecondsPerPage, OcrPagesPerMinute; public int OcrPagesTried; public bool OcrSampleSmall;
        public List<FileRow> Slowest = new List<FileRow>(), Problems = new List<FileRow>();

        // scaling + projection
        public int ScalingFiles; public long ScalingPages; public bool ScalingReliable = true; public List<ScalePoint> Scaling = new List<ScalePoint>();
        public double DigitalPagesPerSec; public string DigitalBasis; public double ScannedShare; public bool MixIncludesOcr;
        public List<Projection> Projections = new List<Projection>();

        // search
        public List<QueryRow> Queries = new List<QueryRow>(); public ConcurrencyResult Concurrent;

        // accuracy + samples
        public AccuracyResult Accuracy; public List<SampleResult> Samples = new List<SampleResult>();
        public List<string> Notes = new List<string>();
    }

    sealed class EvalOptions
    {
        public string Folder, OutDir;
        public int Threads = Environment.ProcessorCount;
        public bool Ocr, Anonymize, Scaling = true, Samples = true;
        public List<string> Queries = new List<string>();
        public int Users = Math.Min(16, Environment.ProcessorCount);
        public int ConcurrentSeconds = 10;
        public int ScalingSeconds = 20;        // approx budget for one 1-thread run of the scaling test (each level runs twice)
        public int AccuracyMaxPages = 3000;    // brute force is slow by design – cap the comparison subset
    }

    // =====================================================================================================
    //  Benchmark runner
    // =====================================================================================================

    static class Evaluation
    {
        public static EvalResults Run(EvalOptions o)
        {
            var r = new EvalResults { Threads = o.Threads, Anonymized = o.Anonymize, OcrRequested = o.Ocr };
            var names = new Anon(o.Anonymize);
            Directory.CreateDirectory(o.OutDir);
            FillEnvironment(r, o);

            // ---------------------------------------------------------------- 1. ingestion (full collection)
            Step("1/6 Extracting text from every PDF");
            var files = Indexer.ListPdfs(o.Folder);
            if (files.Count == 0) throw new Exception($"No PDF files found under {o.Folder}");
            Console.WriteLine($"  {files.Count} PDF files, {o.Threads} threads{(o.Ocr ? ", OCR on" : "")}");

            var clock = Stopwatch.StartNew();
            var extracted = Indexer.ExtractAll(files, o.Threads, o.Ocr, clock);
            r.ExtractSeconds = clock.Elapsed.TotalSeconds;

            clock.Restart();
            var idx = Indexer.Assemble(extracted);
            r.IndexBuildSeconds = clock.Elapsed.TotalSeconds;
            string indexPath = Path.Combine(o.OutDir, "index.idx");
            clock.Restart();
            idx.Save(indexPath);
            r.IndexSaveSeconds = clock.Elapsed.TotalSeconds;
            clock.Restart();
            SearchIndex.Load(indexPath);
            r.IndexLoadMs = clock.Elapsed.TotalMilliseconds;
            r.PeakMemoryMB = Process.GetCurrentProcess().PeakWorkingSet64 / 1048576.0;

            ProfileCollection(r, extracted, idx, names, indexPath);
            Console.WriteLine($"  {r.Pages:N0} pages in {r.ExtractSeconds:F1}s = {r.PagesPerSec:F1} pages/sec");

            // ---------------------------------------------------------------- 2. thread scaling
            if (o.Scaling)
            {
                Step("2/6 Thread-scaling test (digital text only)");
                RunScaling(r, extracted, o);
            }
            else Step("2/6 Thread-scaling test skipped (--no-scaling)");
            BuildProjection(r);

            // ---------------------------------------------------------------- 3. queries
            Step("3/6 Choosing test queries");
            var queries = PickQueries(idx, o.Queries);
            Console.WriteLine($"  {queries.Count} queries ({(o.Queries.Count > 0 ? "yours + " : "")}auto-selected from the collection's own vocabulary)");

            Step("4/6 Search speed (single user + concurrent users)");
            RunQueryBenchmarks(r, idx, queries, names, o);

            // ---------------------------------------------------------------- 5. accuracy
            Step("5/6 Accuracy: index vs. brute-force Apryse TextSearch");
            RunAccuracy(r, idx, queries, names, o);

            // ---------------------------------------------------------------- 6. samples
            Step("6/6 Sample results");
            if (o.Samples && !o.Anonymize) RunSamples(r, idx, queries, names, o);
            else Console.WriteLine("  skipped (anonymized report)");

            AddNotes(r, o);
            return r;
        }

        static void Step(string s) => Console.WriteLine("\n== " + s);

        // ------------------------------------------------------------------------------------------ profile

        static void ProfileCollection(EvalResults r, Extracted[] ex, SearchIndex idx, Anon names, string indexPath)
        {
            r.Files = ex.Length;
            r.FilesOk = ex.Count(e => e.Doc.Status == "ok");
            r.FilesEncrypted = ex.Count(e => e.Doc.Status.StartsWith("encrypted"));
            r.FilesError = ex.Count(e => e.Doc.Status.StartsWith("error"));
            r.Pages = idx.Pages.Count;
            r.OcrPages = idx.Pages.Count(p => p.FromOcr);
            r.EmptyPages = idx.Pages.Count(p => p.Text.Length == 0);
            r.TextPages = r.Pages - r.EmptyPages - r.OcrPages;
            r.TotalMB = ex.Sum(e => e.Doc.Size) / 1048576.0;
            r.MaxPagesInFile = ex.Length == 0 ? 0 : ex.Max(e => e.Pages.Count);
            r.AvgPagesPerFile = r.FilesOk == 0 ? 0 : (double)r.Pages / r.FilesOk;
            r.PagesPerSec = r.Pages / Math.Max(0.001, r.ExtractSeconds);
            r.FilesPerSec = r.Files / Math.Max(0.001, r.ExtractSeconds);
            r.MBPerSec = r.TotalMB / Math.Max(0.001, r.ExtractSeconds);
            r.UniqueTerms = idx.TermCount;
            r.IndexMB = new FileInfo(indexPath).Length / 1048576.0;
            r.IndexKBPer1kPages = r.Pages == 0 ? 0 : r.IndexMB * 1024 / r.Pages * 1000;
            r.OcrUsed = r.OcrPages > 0 || ex.Any(e => e.OcrPagesTried > 0);
            r.OcrSecondsCpu = ex.Sum(e => e.OcrMs) / 1000;
            int ocrTried = ex.Sum(e => e.OcrPagesTried);
            r.OcrSecondsPerPage = ocrTried == 0 ? 0 : r.OcrSecondsCpu / ocrTried;      // per page, with up to Threads OCR jobs running at once
            r.OcrPagesTried = ocrTried;
            r.OcrPagesPerMinute = r.OcrSecondsPerPage == 0 ? 0 : 60.0 * r.Threads / r.OcrSecondsPerPage;
            r.OcrSampleSmall = ocrTried > 0 && ocrTried < r.Threads * 4;

            FileRow Row(Extracted e) => new FileRow
            {
                Name = names.File(e.Doc.Path), Pages = e.Pages.Count, SizeMB = e.Doc.Size / 1048576.0, Ms = e.ElapsedMs,
                Status = e.Doc.Status, EmptyPages = e.Pages.Count(p => p.Text.Length == 0), OcrPages = e.Pages.Count(p => p.FromOcr)
            };
            r.Slowest = ex.OrderByDescending(e => e.ElapsedMs).Take(10).Select(Row).ToList();
            r.Problems = ex.Where(e => e.Doc.Status != "ok").Select(Row).ToList();

            // per-file CSV (full detail, stays on this machine)
            using (var w = new StreamWriter(Path.Combine(Path.GetDirectoryName(indexPath), "files.csv")))
            {
                w.WriteLine("file,status,pages,size_mb,extract_ms,ms_per_page,empty_pages,ocr_pages,ocr_ms");
                foreach (var e in ex)
                    w.WriteLine(string.Join(",", Csv(names.File(e.Doc.Path)), Csv(e.Doc.Status), e.Pages.Count, (e.Doc.Size / 1048576.0).ToString("F3"),
                        e.ElapsedMs.ToString("F1"), (e.Pages.Count == 0 ? 0 : e.ElapsedMs / e.Pages.Count).ToString("F1"),
                        e.Pages.Count(p => p.Text.Length == 0), e.Pages.Count(p => p.FromOcr), e.OcrMs.ToString("F0")));
            }
        }

        static string Csv(string s) => "\"" + (s ?? "").Replace("\"", "\"\"") + "\"";

        // ------------------------------------------------------------------------------------------ scaling

        static void RunScaling(EvalResults r, Extracted[] ex, EvalOptions o)
        {
            // Estimate single-thread speed from per-file timings (excluding OCR), then size a subset to ~ScalingSeconds at 1 thread.
            var ok = ex.Where(e => e.Doc.Status == "ok" && e.Pages.Count > 0).ToList();
            double cpuSec = ok.Sum(e => e.ElapsedMs - e.OcrMs) / 1000;
            long okPages = ok.Sum(e => (long)e.Pages.Count);
            if (ok.Count == 0 || okPages == 0) { Console.WriteLine("  not enough readable files"); return; }
            double rate1 = okPages / Math.Max(0.001, cpuSec);
            long target = (long)Math.Max(50, rate1 * o.ScalingSeconds);

            // Spread the sample evenly across the collection (not the first N alphabetically) and make sure there are
            // enough files to keep every thread busy (>= 8 per thread when available).
            var rng = new Random(7);
            var shuffled = ok.OrderBy(_ => rng.Next()).ToList();
            int minFiles = Math.Min(shuffled.Count, o.Threads * 8);
            var subset = new List<string>(); long pages = 0;
            foreach (var e in shuffled) { if (pages >= target && subset.Count >= minFiles) break; subset.Add(e.Doc.Path); pages += e.Pages.Count; }
            r.ScalingFiles = subset.Count; r.ScalingPages = pages;
            r.ScalingReliable = subset.Count >= o.Threads * 4;

            var levels = new List<int>();
            for (int t = 1; t < o.Threads; t *= 2) levels.Add(t);
            levels.Add(o.Threads);
            Console.WriteLine($"  subset: {subset.Count} files / {pages:N0} pages; thread levels: {string.Join(", ", levels)}");

            double baseRate = 0;
            foreach (int t in levels)
            {
                double sec = double.MaxValue; long pg = 0;
                for (int run = 0; run < 2; run++)            // best of two runs smooths out disk-cache / background noise
                {
                    var sw = Stopwatch.StartNew();
                    var res = Indexer.ExtractAll(subset, t, ocr: false, quiet: true);
                    sec = Math.Min(sec, sw.Elapsed.TotalSeconds);
                    pg = res.Sum(x => (long)x.Pages.Count);
                }
                double rate = pg / Math.Max(0.001, sec);
                if (t == levels[0]) baseRate = rate / t;
                var sp = new ScalePoint { Threads = t, Seconds = sec, PagesPerSec = rate, Speedup = rate / baseRate, Efficiency = rate / baseRate / t };
                r.Scaling.Add(sp);
                Console.WriteLine($"  {t,3} threads: {rate,8:F1} pages/sec  (speed-up {sp.Speedup:F2}x, efficiency {sp.Efficiency:P0})");
            }
            if (!r.ScalingReliable)
                Console.WriteLine($"  note: only {subset.Count} files for {o.Threads} threads - the largest files limit parallelism, so treat this as indicative");
        }

        static void BuildProjection(EvalResults r)
        {
            // Digital rate: best of (scaling run at full threads) and (full run with OCR time removed).
            double ocrWall = r.OcrSecondsCpu / Math.Max(1, r.Threads);
            double fullDigital = (r.Pages - r.OcrPages) / Math.Max(0.001, r.ExtractSeconds - ocrWall);
            r.DigitalPagesPerSec = fullDigital;
            r.DigitalBasis = $"full collection, {r.Threads} threads" + (r.OcrUsed ? ", OCR time excluded" : "");
            var best = r.Scaling.Count > 0 ? r.Scaling.OrderByDescending(x => x.PagesPerSec).First() : null;
            if (best != null && best.PagesPerSec > fullDigital)
            {
                r.DigitalPagesPerSec = best.PagesPerSec;
                r.DigitalBasis = $"thread-scaling test, best at {best.Threads} threads";
            }

            r.ScannedShare = r.Pages == 0 ? 0 : (double)(r.OcrPages + r.EmptyPages) / r.Pages;
            r.MixIncludesOcr = r.OcrUsed && r.OcrSecondsPerPage > 0;

            foreach (long p in new long[] { 100_000, 1_000_000, 10_000_000 })
            {
                double digital = p / Math.Max(0.001, r.DigitalPagesPerSec) / 3600;
                double mix = digital;
                if (r.MixIncludesOcr)
                {
                    double scanned = p * r.ScannedShare;
                    mix = (p - scanned) / Math.Max(0.001, r.DigitalPagesPerSec) / 3600
                        + scanned * r.OcrSecondsPerPage / Math.Max(1, r.Threads) / 3600;
                }
                r.Projections.Add(new Projection { Pages = p, HoursDigital = digital, HoursDigital4 = digital / 4, HoursMix = mix, HoursMix4 = mix / 4 });
            }
        }

        // ------------------------------------------------------------------------------------------ queries

        sealed class TestQuery { public string Text; public string Kind; public bool AccuracyEligible; }

        static readonly HashSet<string> Stop = new HashSet<string>(
            ("the and for are but not you all any can had her was one our out has have this that with from they will would there their what " +
             "which when where who into than then them these those been were your such only also over some more most other each about").Split(' '));

        static List<TestQuery> PickQueries(SearchIndex idx, List<string> user)
        {
            var list = user.Where(q => !string.IsNullOrWhiteSpace(q))
                           .Select(q => new TestQuery { Text = q.Trim(), Kind = "your query", AccuracyEligible = !q.Contains("*") && !q.Trim().Contains(" ") || IsSinglePhrase(q) })
                           .ToList();

            var rnd = new Random(42);
            var terms = idx.Terms().Where(t => t.term.Length >= 4 && t.term.Length <= 20 && t.term.All(char.IsLetter) && !Stop.Contains(t.term))
                                   .OrderBy(t => t.term, StringComparer.Ordinal).ToList();
            if (terms.Count == 0) return list;
            int maxDf = terms.Max(t => t.pages);

            List<string> Pick(IEnumerable<(string term, int pages)> band, int n) =>
                band.OrderBy(_ => rnd.Next()).Take(n).Select(t => t.term).ToList();

            var rare = Pick(terms.Where(t => t.pages <= 2), 3);
            var medium = Pick(terms.Where(t => t.pages >= 3 && t.pages <= Math.Max(3, maxDf / 10)), 4);
            var common = terms.OrderByDescending(t => t.pages).Take(3).Select(t => t.term).ToList();

            foreach (var t in rare) list.Add(new TestQuery { Text = t, Kind = "rare word", AccuracyEligible = true });
            foreach (var t in medium) list.Add(new TestQuery { Text = t, Kind = "medium word", AccuracyEligible = true });
            foreach (var t in common) list.Add(new TestQuery { Text = t, Kind = "common word", AccuracyEligible = true });

            // phrases taken from real page text: two adjacent words on the SAME line (a pair split across a
            // paragraph or heading break is not a phrase a user would type)
            var textPages = idx.Pages.Where(p => p.Text.Length > 200 && !p.FromOcr).ToList();
            for (int tries = 0, added = 0; added < 3 && tries < 300 && textPages.Count > 0; tries++)
            {
                var lines = textPages[rnd.Next(textPages.Count)].Text.Split('\n');
                var toks = SearchIndex.Tokenize(lines[rnd.Next(lines.Length)]).ToArray();
                if (toks.Length < 3) continue;
                int i = rnd.Next(toks.Length - 1);
                if (toks[i].Length < 4 || toks[i + 1].Length < 4 || !toks[i].All(char.IsLetter) || !toks[i + 1].All(char.IsLetter)) continue;
                string ph = $"\"{toks[i]} {toks[i + 1]}\"";
                if (list.Any(q => q.Text == ph)) continue;
                list.Add(new TestQuery { Text = ph, Kind = "phrase", AccuracyEligible = true });
                added++;
            }

            if (medium.Count > 0 && common.Count > 0)
                list.Add(new TestQuery { Text = $"{medium[0]} {common[0]}", Kind = "two words (AND)" });
            if (common.Count > 0)
                list.Add(new TestQuery { Text = common[0].Substring(0, Math.Min(4, common[0].Length)) + "*", Kind = "prefix wildcard" });
            return list;
        }

        static bool IsSinglePhrase(string q) { q = q.Trim(); return q.Length > 2 && q[0] == '"' && q[q.Length - 1] == '"' && q.Count(c => c == '"') == 2; }

        static void RunQueryBenchmarks(EvalResults r, SearchIndex idx, List<TestQuery> queries, Anon names, EvalOptions o)
        {
            const int reps = 30;
            foreach (var q in queries)
            {
                var clauses = Clause.Parse(q.Text);
                var hits = Searcher.Search(idx, clauses, snippets: 10);   // warm-up + result counts
                var times = new List<double>();
                for (int i = 0; i < reps; i++)
                {
                    var sw = Stopwatch.StartNew();
                    Searcher.Search(idx, clauses, snippets: 10);
                    times.Add(sw.Elapsed.TotalMilliseconds);
                }
                var lsw = Stopwatch.StartNew();
                int located = Searcher.Locate(idx, hits.Take(10).ToList(), clauses, null, quiet: true);
                double locMs = lsw.Elapsed.TotalMilliseconds;

                r.Queries.Add(new QueryRow
                {
                    Query = names.Query(q.Text, q.Kind), Kind = q.Kind, HitPages = hits.Count,
                    HitFiles = hits.Select(h => idx.Pages[h.PageId].DocId).Distinct().Count(), Matches = hits.Sum(h => h.MatchCount),
                    P50Ms = Pct(times, 0.50), P95Ms = Pct(times, 0.95), LocateMs = locMs, Located = located
                });
            }
            foreach (var q in r.Queries) Console.WriteLine($"  {q.Query,-34} {q.HitPages,6} pages  p50 {q.P50Ms,7:F2} ms");

            // concurrent users hammering the in-memory index
            var parsed = queries.Select(q => Clause.Parse(q.Text)).ToList();
            var all = new ConcurrentBag<List<double>>();
            var stopAt = DateTime.UtcNow.AddSeconds(o.ConcurrentSeconds);
            var total = Stopwatch.StartNew();
            var tasks = Enumerable.Range(0, o.Users).Select(u => Task.Factory.StartNew(() =>
            {
                var local = new List<double>(); int k = u;
                while (DateTime.UtcNow < stopAt)
                {
                    var sw = Stopwatch.StartNew();
                    Searcher.Search(idx, parsed[k++ % parsed.Count], snippets: 10);
                    local.Add(sw.Elapsed.TotalMilliseconds);
                }
                all.Add(local);
            }, TaskCreationOptions.LongRunning)).ToArray();
            Task.WaitAll(tasks);
            double secs = total.Elapsed.TotalSeconds;
            var lat = all.SelectMany(x => x).ToList();
            r.Concurrent = new ConcurrencyResult
            {
                Users = o.Users, Seconds = secs, Queries = lat.Count, Qps = lat.Count / secs,
                P50Ms = Pct(lat, .5), P95Ms = Pct(lat, .95), P99Ms = Pct(lat, .99), MaxMs = lat.Count == 0 ? 0 : lat.Max()
            };
            Console.WriteLine($"  {o.Users} concurrent users for {secs:F0}s: {r.Concurrent.Qps:N0} queries/sec, p95 {r.Concurrent.P95Ms:F2} ms, p99 {r.Concurrent.P99Ms:F2} ms");
        }

        static double Pct(List<double> v, double p)
        {
            if (v.Count == 0) return 0;
            var s = v.OrderBy(x => x).ToList();
            return s[Math.Max(0, Math.Min(s.Count - 1, (int)Math.Ceiling(p * s.Count) - 1))];
        }

        // ------------------------------------------------------------------------------------------ accuracy

        static void RunAccuracy(EvalResults r, SearchIndex idx, List<TestQuery> queries, Anon names, EvalOptions o)
        {
            // Subset of readable files up to AccuracyMaxPages pages (brute force re-reads every page for every query).
            var subsetIds = new HashSet<int>(); long pages = 0;
            for (int d = 0; d < idx.Docs.Count && pages < o.AccuracyMaxPages; d++)
            {
                if (idx.Docs[d].Status != "ok" || idx.Docs[d].PageCount == 0) continue;
                subsetIds.Add(d); pages += idx.Docs[d].PageCount;
            }
            var subsetFiles = subsetIds.Select(d => idx.Docs[d].Path).ToList();
            var acc = new AccuracyResult { Files = subsetIds.Count, Pages = pages };
            Console.WriteLine($"  comparison set: {acc.Files} files / {pages:N0} pages{(acc.Files < r.FilesOk ? " (capped – brute force is slow by design)" : "")}");

            foreach (var q in queries.Where(x => x.AccuracyEligible).Take(10))
            {
                var clauses = Clause.Parse(q.Text);
                if (clauses.Count != 1 || clauses[0].Prefix) continue;
                string pattern = clauses[0].Raw;

                var isw = Stopwatch.StartNew();
                var idxSet = new HashSet<(string, int)>(
                    Searcher.Search(idx, clauses, snippets: 0)
                            .Select(h => idx.Pages[h.PageId])
                            .Where(p => subsetIds.Contains(p.DocId) && !p.FromOcr)     // OCR text isn't in the source PDF, so brute force can't see it
                            .Select(p => (idx.Docs[p.DocId].Path, p.PageNum)));
                double ims = isw.Elapsed.TotalMilliseconds;

                var bsw = Stopwatch.StartNew();
                var bfSet = Searcher.BruteForceFind(subsetFiles, pattern, o.Threads);
                double bms = bsw.Elapsed.TotalMilliseconds;

                int both = idxSet.Count(x => bfSet.Contains(x));
                string shown = names.Query(q.Text, q.Kind);
                acc.Rows.Add(new AccuracyRow { Query = shown, IndexPages = idxSet.Count, BrutePages = bfSet.Count, Both = both, IndexMs = ims, BruteMs = bms });
                foreach (var x in idxSet.Where(x => !bfSet.Contains(x)).Take(10))
                    acc.Discrepancies.Add(new Discrepancy { Query = shown, File = names.File(x.Item1), Page = x.Item2, FoundBy = "index only" });
                foreach (var x in bfSet.Where(x => !idxSet.Contains(x)).Take(10))
                    acc.Discrepancies.Add(new Discrepancy { Query = shown, File = names.File(x.Item1), Page = x.Item2, FoundBy = "brute force only" });
                Console.WriteLine($"  {shown,-34} index {idxSet.Count,5}  brute {bfSet.Count,5}  both {both,5}   ({ims:F1} ms vs {bms:F0} ms)");
            }

            acc.TotalIndex = acc.Rows.Sum(x => x.IndexPages);
            acc.TotalBrute = acc.Rows.Sum(x => x.BrutePages);
            acc.TotalBoth = acc.Rows.Sum(x => x.Both);
            acc.Recall = acc.TotalBrute == 0 ? 1 : (double)acc.TotalBoth / acc.TotalBrute;
            acc.Precision = acc.TotalIndex == 0 ? 1 : (double)acc.TotalBoth / acc.TotalIndex;
            var sp = acc.Rows.Where(x => x.IndexMs > 0).Select(x => x.BruteMs / Math.Max(0.01, x.IndexMs)).ToList();
            acc.AvgSpeedup = sp.Count == 0 ? 0 : sp.Average();
            r.Accuracy = acc;
        }

        // ------------------------------------------------------------------------------------------ samples

        static void RunSamples(EvalResults r, SearchIndex idx, List<TestQuery> queries, Anon names, EvalOptions o)
        {
            string hlDir = Path.Combine(o.OutDir, "highlighted");
            bool wroteHighlights = false;
            foreach (var q in queries.Where(x => x.Kind == "medium word" || x.Kind == "phrase" || x.Kind == "your query").Take(4))
            {
                var clauses = Clause.Parse(q.Text);
                var hits = Searcher.Search(idx, clauses, snippets: 3);
                if (hits.Count == 0) continue;
                var s = new SampleResult { Query = q.Text };
                foreach (var h in hits.Take(3))
                {
                    var p = idx.Pages[h.PageId];
                    s.Hits.Add(new SampleHit { File = names.File(idx.Docs[p.DocId].Path), Page = p.PageNum, Snippet = h.Snippet });
                }
                if (!wroteHighlights)
                {
                    // one highlighted copy so the prospect can open a PDF and see exact match positions
                    var firstDoc = idx.Pages[hits[0].PageId].DocId;
                    var docHits = hits.Where(h => idx.Pages[h.PageId].DocId == firstDoc).ToList();
                    try
                    {
                        Searcher.Locate(idx, docHits, clauses, hlDir, quiet: true);
                        string f = Path.Combine(hlDir, Path.GetFileNameWithoutExtension(idx.Docs[firstDoc].Path) + "_hits.pdf");
                        if (File.Exists(f)) { s.HighlightedPdf = "highlighted/" + Path.GetFileName(f); wroteHighlights = true; }
                    }
                    catch (Exception ex) { Console.WriteLine("  could not write highlighted sample: " + ex.Message); }
                }
                r.Samples.Add(s);
            }
            Console.WriteLine($"  {r.Samples.Count} sample queries{(wroteHighlights ? ", 1 highlighted PDF written" : "")}");
        }

        // ------------------------------------------------------------------------------------------ notes / environment

        static void AddNotes(EvalResults r, EvalOptions o)
        {
            if (r.EmptyPages > 0 && !r.OcrRequested)
                r.Notes.Add($"{r.EmptyPages:N0} pages ({(double)r.EmptyPages / Math.Max(1, r.Pages):P1}) have no text layer (likely scanned). They are not searchable without OCR – re-run with OCR enabled to measure OCR throughput.");
            if (r.EmptyPages > 0 && r.OcrRequested)
                r.Notes.Add($"{r.EmptyPages:N0} pages still have no text after OCR (blank, graphics-only, or OCR could not read them).");
            if (r.OcrUsed)
                r.Notes.Add($"OCR is the dominant cost: about {r.OcrPagesPerMinute:F0} scanned pages per minute on this machine ({r.OcrSecondsPerPage:F1} s per page with up to {r.Threads} OCR jobs at once), versus {r.DigitalPagesPerSec * 60:F0} digital pages per minute. In production, OCR each scanned file once at ingestion and keep the searchable PDF.");
            if (r.OcrSampleSmall)
                r.Notes.Add($"OCR speed was measured on only {r.OcrPagesTried} scanned pages, so the OCR projection is indicative. A folder with more scanned pages gives a more reliable figure.");
            if (!r.ScalingReliable && r.Scaling.Count > 0)
                r.Notes.Add($"The thread-scaling test had only {r.ScalingFiles} files for {r.Threads} threads, so the largest files limit parallelism and efficiency at high thread counts is understated. A folder with many more files than CPU cores gives a clearer picture.");
            if (r.Pages < 2000)
                r.Notes.Add("This collection is small; throughput figures are indicative. Larger collections give more stable numbers.");
            if (r.Accuracy != null && r.Accuracy.Files < r.FilesOk)
                r.Notes.Add($"Accuracy comparison used the first {r.Accuracy.Files} files ({r.Accuracy.Pages:N0} pages) because brute force re-reads every page for every query.");
            r.Notes.Add("Projections assume throughput scales linearly with machines (each machine processes a separate share of files). Validate with a run on the target hardware.");
            r.Notes.Add("The index used here keeps page text in memory. That suits collections up to roughly 1M pages per process; for more, keep text on disk or use an external index store (SQLite FTS5, Lucene.NET, Elasticsearch, Azure AI Search). The Apryse extraction step is unchanged.");
        }

        static void FillEnvironment(EvalResults r, EvalOptions o)
        {
            r.GeneratedLocal = DateTime.Now.ToString("yyyy-MM-dd HH:mm");
            r.Machine = o.Anonymize ? "(hidden)" : Environment.MachineName;
            r.LogicalCores = Environment.ProcessorCount;
            r.Folder = o.Anonymize ? "(hidden)" : Path.GetFullPath(o.Folder);
            try { r.SdkVersion = PDFNet.GetVersionString(); } catch { r.SdkVersion = "?"; }
            try
            {
                using (var k = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0"))
                    r.Cpu = (k?.GetValue("ProcessorNameString") as string)?.Trim();
                using (var k = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion"))
                    r.Os = $"{k?.GetValue("ProductName")} (build {k?.GetValue("CurrentBuild")})";
            }
            catch { }
            r.Cpu = r.Cpu ?? "unknown"; r.Os = r.Os ?? Environment.OSVersion.ToString();
            try
            {
                using (var q = new System.Management.ManagementObjectSearcher("SELECT NumberOfCores FROM Win32_Processor"))
                    foreach (var mo in q.Get()) r.PhysicalCores += Convert.ToInt32(mo["NumberOfCores"]);
            }
            catch { }
            var m = new MEMORYSTATUSEX();
            if (GlobalMemoryStatusEx(m)) r.RamGB = m.ullTotalPhys / 1073741824.0;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
        class MEMORYSTATUSEX
        {
            public uint dwLength = (uint)Marshal.SizeOf(typeof(MEMORYSTATUSEX));
            public uint dwMemoryLoad; public ulong ullTotalPhys, ullAvailPhys, ullTotalPageFile, ullAvailPageFile, ullTotalVirtual, ullAvailVirtual, ullAvailExtendedVirtual;
        }
        [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
        static extern bool GlobalMemoryStatusEx([In, Out] MEMORYSTATUSEX lpBuffer);

        /// <summary>Optional anonymization so the report can be shared back without revealing file names or content words.</summary>
        sealed class Anon
        {
            readonly bool _on; readonly Dictionary<string, string> _files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            readonly Dictionary<string, string> _queries = new Dictionary<string, string>();
            public Anon(bool on) { _on = on; }
            public string File(string path)
            {
                if (!_on) return Path.GetFileName(path);
                lock (_files) { if (!_files.TryGetValue(path, out var n)) _files[path] = n = $"file-{_files.Count + 1:0000}.pdf"; return n; }
            }
            public string Query(string q, string kind)
            {
                if (!_on || kind == "your query") return q;
                if (!_queries.TryGetValue(q, out var n)) _queries[q] = n = $"query-{_queries.Count + 1:00} ({kind}, {q.Trim('"').Length} chars)";
                return n;
            }
        }
    }
}
