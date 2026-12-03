using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Web.Script.Serialization;

namespace MultiPdfSearchPOC
{
    /// <summary>Writes report.html (self-contained, offline, light/dark) and results.json.</summary>
    static class ReportWriter
    {
        static string H(object s) => WebUtility.HtmlEncode(Convert.ToString(s, CultureInfo.InvariantCulture) ?? "");
        static string N(double v, int dp = 0) => v.ToString("N" + dp, CultureInfo.InvariantCulture);
        static string Ms(double v) => v < 1 ? v.ToString("0.00", CultureInfo.InvariantCulture) : v < 10 ? v.ToString("0.0", CultureInfo.InvariantCulture) : N(v);
        static string Pc(double v) => (v * 100).ToString(v >= 0.9995 ? "0" : "0.0", CultureInfo.InvariantCulture) + "%";
        static string Hours(double h) => h < 1 ? N(h * 60) + " min" : h < 48 ? N(h, 1) + " h" : N(h / 24, 1) + " days";

        public static string Write(EvalResults r, string outDir)
        {
            var json = new JavaScriptSerializer { MaxJsonLength = int.MaxValue }.Serialize(r);
            File.WriteAllText(Path.Combine(outDir, "results.json"), json, Encoding.UTF8);
            return Render(r, Path.Combine(outDir, "report.html"));
        }

        /// <summary>Re-creates a report from a saved results.json (same numbers, no re-run).</summary>
        public static EvalResults LoadResults(string resultsJson) =>
            new JavaScriptSerializer { MaxJsonLength = int.MaxValue }.Deserialize<EvalResults>(File.ReadAllText(resultsJson));

        public static string Render(EvalResults r, string path)
        {
            var sb = new StringBuilder();
            Head(sb, r);
            Summary(sb, r);
            Collection(sb, r);
            Ingestion(sb, r);
            Scaling(sb, r);
            Projection(sb, r);
            Search(sb, r);
            Accuracy(sb, r);
            Samples(sb, r);
            Notes(sb, r);
            Method(sb, r);
            Foot(sb);
            File.WriteAllText(path, sb.ToString(), Encoding.UTF8);
            return path;
        }

        // ------------------------------------------------------------------------------------------ layout

        static void Head(StringBuilder sb, EvalResults r)
        {
            sb.Append(@"<!doctype html><html lang=""en""><head><meta charset=""utf-8""><meta name=""viewport"" content=""width=device-width,initial-scale=1"">
<title>").Append(H(r.Title)).Append(@"</title>
<style>
.viz-root{color-scheme:light;--surface-0:#f4f3f0;--surface-1:#fcfcfb;--border:#e2e1dc;--grid:#ecebe7;--text-primary:#0b0b0b;--text-secondary:#52514e;--text-muted:#7a7974;
  --series-1:#2a78d6;--good:#0ca30c;--good-text:#006300;--warning:#fab219;--warning-text:#8a5a00;--serious:#ec835a;--critical:#d03b3b;--chip:#f0efec}
@media (prefers-color-scheme:dark){:root:where(:not([data-theme=""light""])) .viz-root{color-scheme:dark;--surface-0:#111110;--surface-1:#1a1a19;--border:#33332f;--grid:#2a2a27;
  --text-primary:#f0efec;--text-secondary:#c3c2b7;--text-muted:#8f8e86;--series-1:#3987e5;--good-text:#4cc24c;--warning-text:#fab219;--chip:#383835}}
*{box-sizing:border-box}body{margin:0}
.viz-root{background:var(--surface-0);color:var(--text-primary);font:14px/1.5 -apple-system,""Segoe UI"",Roboto,Helvetica,Arial,sans-serif;min-height:100vh;padding:32px 16px}
.wrap{max-width:1040px;margin:0 auto}
header h1{font-size:24px;margin:0 0 4px}header p{margin:0;color:var(--text-secondary)}
.privacy{margin-top:12px;display:inline-block;padding:6px 10px;border-radius:6px;background:var(--chip);color:var(--text-secondary);font-size:13px}
section{background:var(--surface-1);border:1px solid var(--border);border-radius:10px;padding:20px 24px;margin:20px 0}
section h2{font-size:18px;margin:0 0 4px}section .lede{color:var(--text-secondary);margin:0 0 16px}
.tiles{display:grid;grid-template-columns:repeat(auto-fill,minmax(180px,1fr));gap:12px}
.tile{border:1px solid var(--border);border-radius:8px;padding:12px 14px;background:var(--surface-1)}
.tile .k{font-size:12px;color:var(--text-secondary);text-transform:uppercase;letter-spacing:.04em}
.tile .v{font-size:26px;font-weight:600;font-variant-numeric:tabular-nums;margin:2px 0}
.tile .s{font-size:12px;color:var(--text-muted)}
.takeaway{border:1px solid var(--border);border-left:4px solid var(--series-1);background:var(--surface-0);border-radius:8px;padding:12px 16px;margin:4px 0 16px}
.takeaway .tk-label{font-size:12px;font-weight:700;text-transform:uppercase;letter-spacing:.05em;color:var(--text-secondary)}
.takeaway .tk-head{font-size:15px;font-weight:600;margin:4px 0 6px;color:var(--text-primary)}
.takeaway ul{margin:0;padding-left:18px}.takeaway li{margin:3px 0}
.takeaway .tk-warn{margin-top:8px;font-size:13px;color:var(--text-secondary)}
.status{display:inline-flex;align-items:center;gap:6px;font-size:12px;font-weight:600}
.status .dot{width:16px;height:16px;border-radius:50%;display:inline-flex;align-items:center;justify-content:center;color:#fff;font-size:11px;line-height:1}
.st-good .dot{background:var(--good)}.st-good{color:var(--good-text)}
.st-warning .dot{background:var(--warning);color:#0b0b0b}.st-warning{color:var(--warning-text)}
.st-critical .dot{background:var(--critical)}.st-critical{color:var(--critical)}
.st-info .dot{background:var(--text-muted)}.st-info{color:var(--text-secondary)}
table{width:100%;border-collapse:collapse;font-variant-numeric:tabular-nums;margin-top:8px}
th,td{text-align:left;padding:6px 8px;border-bottom:1px solid var(--grid);vertical-align:top}
th{font-size:12px;color:var(--text-secondary);font-weight:600;text-transform:uppercase;letter-spacing:.03em}
td.n,th.n{text-align:right}
.muted{color:var(--text-muted)}.small{font-size:12px}
.snip{color:var(--text-secondary)}.snip mark{background:rgba(250,178,25,.35);color:var(--text-primary);padding:0 2px;border-radius:2px}
.chart{margin:8px 0 4px}.chart svg{width:100%;height:auto;display:block}
.chart text{fill:var(--text-secondary);font-size:12px}.chart .axis{stroke:var(--border)}.chart .gridl{stroke:var(--grid)}
.chart .bar{fill:var(--series-1)}.chart .hit{fill:transparent;cursor:default}.chart .hit:hover+.bar,.chart g:hover .bar{opacity:.85}
.chart .lbl{fill:var(--text-primary);font-weight:600}
#tip{position:fixed;pointer-events:none;background:var(--surface-1);color:var(--text-primary);border:1px solid var(--border);border-radius:6px;padding:6px 8px;font-size:12px;white-space:pre;box-shadow:0 2px 8px rgba(0,0,0,.15);z-index:9}
details summary{cursor:pointer;color:var(--text-secondary);margin-top:8px}
ul{margin:6px 0;padding-left:20px}li{margin:3px 0}
code{background:var(--chip);padding:1px 5px;border-radius:4px;font-size:12.5px}
footer{color:var(--text-muted);font-size:12px;text-align:center;margin-top:24px}
</style></head><body><div class=""viz-root""><div class=""wrap"">
<header><h1>").Append(H(r.Title)).Append("</h1><p>Generated ").Append(H(r.GeneratedLocal)).Append(" · Apryse SDK ").Append(H(r.SdkVersion))
              .Append(" · folder: <code>").Append(H(r.Folder)).Append("</code></p>")
              .Append("<div class=\"privacy\">🔒 Everything ran locally on this machine. No documents or text were sent anywhere.")
              .Append(r.Anonymized ? " File names and content words are anonymized in this report." : "").Append("</div></header>");
        }

        static void Foot(StringBuilder sb)
        {
            sb.Append(@"<footer>Apryse PDF Search Evaluation Kit · raw data: <code>results.json</code>, per-file detail: <code>files.csv</code></footer>
</div><div id=""tip"" hidden></div></div>
<script>
(function(){var tip=document.getElementById('tip');
document.querySelectorAll('[data-tip]').forEach(function(el){
 el.addEventListener('mousemove',function(e){tip.textContent=el.getAttribute('data-tip');tip.hidden=false;
   var x=e.clientX+14,y=e.clientY+14;if(x+tip.offsetWidth>innerWidth)x=e.clientX-tip.offsetWidth-14;tip.style.left=x+'px';tip.style.top=y+'px';});
 el.addEventListener('mouseleave',function(){tip.hidden=true;});});})();
</script></body></html>");
        }

        static void Tile(StringBuilder sb, string k, string v, string s, string status = null, string statusLabel = null)
        {
            sb.Append("<div class=\"tile\"><div class=\"k\">").Append(H(k)).Append("</div><div class=\"v\">").Append(H(v)).Append("</div>");
            if (status != null)
            {
                string icon = status == "good" ? "✓" : status == "warning" ? "!" : status == "critical" ? "✕" : "i";
                sb.Append("<div class=\"status st-").Append(status).Append("\"><span class=\"dot\">").Append(icon).Append("</span>").Append(H(statusLabel)).Append("</div>");
            }
            if (!string.IsNullOrEmpty(s)) sb.Append("<div class=\"s\">").Append(H(s)).Append("</div>");
            sb.Append("</div>");
        }

        static void Open(StringBuilder sb, string title, string lede) =>
            sb.Append("<section><h2>").Append(H(title)).Append("</h2>").Append(lede == null ? "" : "<p class=\"lede\">" + lede + "</p>");
        static void Close(StringBuilder sb) => sb.Append("</section>");

        static void Table(StringBuilder sb, string[] head, IEnumerable<string[]> rows, bool[] numeric = null)
        {
            sb.Append("<table><thead><tr>");
            for (int i = 0; i < head.Length; i++) sb.Append(numeric != null && numeric[i] ? "<th class=\"n\">" : "<th>").Append(H(head[i])).Append("</th>");
            sb.Append("</tr></thead><tbody>");
            foreach (var row in rows)
            {
                sb.Append("<tr>");
                for (int i = 0; i < row.Length; i++) sb.Append(numeric != null && numeric[i] ? "<td class=\"n\">" : "<td>").Append(row[i]).Append("</td>");
                sb.Append("</tr>");
            }
            sb.Append("</tbody></table>");
        }

        // ------------------------------------------------------------------------------------------ sections

        static void Summary(StringBuilder sb, EvalResults r)
        {
            Open(sb, "Summary", "Headline results on <b>your</b> documents. Details for each figure follow below.");
            Takeaway(sb, "Bottom line", BottomLine(r), null, null);
            sb.Append("<div class=\"tiles\">");
            Tile(sb, "Files / pages", $"{N(r.Files)} / {N(r.Pages)}", $"{N(r.TotalMB, 1)} MB of PDFs");
            Tile(sb, "Ingestion speed", N(r.PagesPerSec, 1) + " pages/s", $"{r.Threads} threads · whole collection in {N(r.ExtractSeconds, 1)} s");

            if (r.Accuracy != null && r.Accuracy.Rows.Count > 0)
            {
                string st = r.Accuracy.Recall >= 0.995 ? "good" : r.Accuracy.Recall >= 0.97 ? "warning" : "critical";
                Tile(sb, "Accuracy vs. brute force", Pc(r.Accuracy.Recall), $"{N(r.Accuracy.TotalBoth)} of {N(r.Accuracy.TotalBrute)} pages found · {r.Accuracy.Rows.Count} queries",
                     st, st == "good" ? "Matches brute force" : st == "warning" ? "Minor differences" : "Review differences");
            }

            if (r.Concurrent != null)
            {
                string st = r.Concurrent.P95Ms < 100 ? "good" : r.Concurrent.P95Ms < 500 ? "warning" : "critical";
                Tile(sb, "Search time (p95)", Ms(r.Concurrent.P95Ms) + " ms", $"{r.Concurrent.Users} concurrent users · {N(r.Concurrent.Qps)} searches/s",
                     st, st == "good" ? "Interactive speed" : st == "warning" ? "Acceptable" : "Slow");
            }

            int problems = r.FilesEncrypted + r.FilesError;
            Tile(sb, "Unreadable files", N(problems), problems == 0 ? "all files opened" : $"{r.FilesEncrypted} need a password · {r.FilesError} damaged",
                 problems == 0 ? "good" : "warning", problems == 0 ? "None" : "Skipped and reported, run continued");

            if (r.EmptyPages > 0)
                Tile(sb, "Pages with no text", N(r.EmptyPages), $"{Pc((double)r.EmptyPages / Math.Max(1, r.Pages))} of pages · likely scanned",
                     r.OcrRequested ? "info" : "warning", r.OcrRequested ? "Remaining after OCR" : "Need OCR to be searchable");
            if (r.OcrPages > 0)
                Tile(sb, "Recovered by OCR", N(r.OcrPages), $"OCR speed ~{N(r.OcrPagesPerMinute)} pages/min" + (r.OcrSampleSmall ? " (small sample)" : ""), "good", "Now searchable");

            if (r.Projections.Count > 1)
                Tile(sb, "1M pages would take", Hours(r.MixIncludesOcr ? r.Projections[1].HoursMix : r.Projections[1].HoursDigital),
                     r.MixIncludesOcr ? $"this machine · your mix ({Pc(r.ScannedShare)} scanned, with OCR)" : "this machine · digital PDFs");
            sb.Append("</div>");
            Close(sb);
        }

        static void Collection(StringBuilder sb, EvalResults r)
        {
            Open(sb, "1. Your document collection", "What was found in the folder.");
            Table(sb, new[] { "Measure", "Value" }, new[]
            {
                new[] { "PDF files", N(r.Files) },
                new[] { "Opened successfully", $"{N(r.FilesOk)} ({Pc((double)r.FilesOk / Math.Max(1, r.Files))})" },
                new[] { "Need a password (skipped)", N(r.FilesEncrypted) },
                new[] { "Damaged / unreadable (skipped)", N(r.FilesError) },
                new[] { "Total pages", N(r.Pages) },
                new[] { "Pages with a text layer", $"{N(r.TextPages)} ({Pc((double)r.TextPages / Math.Max(1, r.Pages))})" },
                new[] { "Pages made searchable by OCR", N(r.OcrPages) },
                new[] { "Pages with no text (scanned / blank)", $"{N(r.EmptyPages)} ({Pc((double)r.EmptyPages / Math.Max(1, r.Pages))})" },
                new[] { "Total size", N(r.TotalMB, 1) + " MB" },
                new[] { "Average pages per file / largest file", $"{N(r.AvgPagesPerFile, 1)} / {N(r.MaxPagesInFile)} pages" },
            });
            if (r.Problems.Count > 0)
            {
                sb.Append("<details><summary>Files that could not be read (").Append(r.Problems.Count).Append(")</summary>");
                Table(sb, new[] { "File", "Reason" }, r.Problems.Take(200).Select(p => new[] { H(p.Name), H(p.Status) }));
                sb.Append("</details>");
            }
            Close(sb);
        }

        static void Ingestion(StringBuilder sb, EvalResults r)
        {
            Open(sb, "2. Ingestion: extracting text and building the index",
                 "Apryse <code>TextExtractor</code> reads every page (one PDF per thread), then the text is indexed (word → pages).");
            TakeawayIngestion(sb, r);
            Table(sb, new[] { "Measure", "Value" }, new[]
            {
                new[] { "Threads used", $"{r.Threads} (machine: {r.PhysicalCores} physical / {r.LogicalCores} logical cores)" },
                new[] { "Text extraction, whole collection", N(r.ExtractSeconds, 1) + " s" },
                new[] { "Throughput", $"{N(r.PagesPerSec, 1)} pages/s · {N(r.FilesPerSec, 1)} files/s · {N(r.MBPerSec, 1)} MB/s" },
                new[] { "Index build + save", $"{N(r.IndexBuildSeconds, 2)} s + {N(r.IndexSaveSeconds, 2)} s" },
                new[] { "Index size", $"{N(r.IndexMB, 1)} MB ({N(r.IndexKBPer1kPages)} KB per 1,000 pages) · {N(r.UniqueTerms)} unique words" },
                new[] { "Index load time", Ms(r.IndexLoadMs) + " ms" },
                new[] { "Peak memory of the process", N(r.PeakMemoryMB) + " MB" },
                new[] { "OCR", r.OcrUsed ? $"{N(r.OcrPagesTried)} scanned pages · ~{N(r.OcrPagesPerMinute)} pages/min · {N(r.OcrSecondsPerPage, 1)} s per page with up to {r.Threads} OCR jobs at once" : "OCR not used" },
            });
            sb.Append("<details><summary>Slowest 10 files</summary>");
            Table(sb, new[] { "File", "Pages", "OCR'd pages", "Size (MB)", "Time (ms)", "ms/page" },
                  r.Slowest.Select(f => new[] { H(f.Name), N(f.Pages), N(f.OcrPages + (f.EmptyPages > 0 && r.OcrRequested ? f.EmptyPages : 0)), N(f.SizeMB, 2), N(f.Ms), N(f.Pages == 0 ? 0 : f.Ms / f.Pages, 1) }),
                  new[] { false, true, true, true, true, true });
            sb.Append("</details>");
            Close(sb);
        }

        static void Scaling(StringBuilder sb, EvalResults r)
        {
            if (r.Scaling.Count == 0) return;
            Open(sb, "3. Does it scale with more CPU cores?",
                 $"The same {N(r.ScalingFiles)} files ({N(r.ScalingPages)} pages, digital text only) extracted with an increasing number of threads. " +
                 "Near-linear speed-up means adding cores, or machines, adds throughput.");
            TakeawayScaling(sb, r);

            // single-series bar chart: pages/sec by thread count
            const int W = 680, Hh = 260, ml = 56, mr = 16, mt = 24, mb = 40;
            double max = r.Scaling.Max(s => s.PagesPerSec);
            double step = NiceStep(max / 4); double top = Math.Ceiling(max / step) * step;
            int n = r.Scaling.Count; double plotW = W - ml - mr, plotH = Hh - mt - mb;
            double slot = plotW / n, bw = Math.Min(48, slot * 0.6);
            var svg = new StringBuilder();
            svg.Append($"<svg viewBox=\"0 0 {W} {Hh}\" role=\"img\" aria-label=\"Pages per second by thread count\">");
            for (double v = 0; v <= top + 1e-9; v += step)
            {
                double y = mt + plotH - v / top * plotH;
                svg.Append($"<line class=\"gridl\" x1=\"{ml}\" x2=\"{W - mr}\" y1=\"{F(y)}\" y2=\"{F(y)}\"/>");
                svg.Append($"<text x=\"{ml - 8}\" y=\"{F(y + 4)}\" text-anchor=\"end\">{N(v)}</text>");
            }
            svg.Append($"<line class=\"axis\" x1=\"{ml}\" x2=\"{W - mr}\" y1=\"{mt + plotH}\" y2=\"{mt + plotH}\"/>");
            svg.Append($"<text x=\"{ml}\" y=\"{mt - 8}\">pages / second</text>");
            for (int i = 0; i < n; i++)
            {
                var s = r.Scaling[i];
                double cx = ml + slot * i + slot / 2, x = cx - bw / 2, h = Math.Max(1, s.PagesPerSec / top * plotH), y = mt + plotH - h, base0 = mt + plotH;
                double rr = Math.Min(4, h);
                string tip = $"{s.Threads} thread{(s.Threads == 1 ? "" : "s")}\n{N(s.PagesPerSec, 1)} pages/s\nspeed-up {N(s.Speedup, 2)}× · efficiency {Pc(s.Efficiency)}";
                svg.Append($"<g data-tip=\"{H(tip)}\"><rect class=\"hit\" x=\"{F(ml + slot * i)}\" y=\"{mt}\" width=\"{F(slot)}\" height=\"{F(plotH)}\"/>");
                svg.Append($"<path class=\"bar\" d=\"M{F(x)},{F(base0)} V{F(y + rr)} Q{F(x)},{F(y)} {F(x + rr)},{F(y)} H{F(x + bw - rr)} Q{F(x + bw)},{F(y)} {F(x + bw)},{F(y + rr)} V{F(base0)} Z\"/></g>");
                if (i == 0 || i == n - 1) svg.Append($"<text class=\"lbl\" x=\"{F(cx)}\" y=\"{F(y - 6)}\" text-anchor=\"middle\">{N(s.PagesPerSec)}</text>");
                svg.Append($"<text x=\"{F(cx)}\" y=\"{base0 + 18}\" text-anchor=\"middle\">{s.Threads}</text>");
            }
            svg.Append($"<text x=\"{F(ml + plotW / 2)}\" y=\"{Hh - 4}\" text-anchor=\"middle\">threads</text></svg>");
            sb.Append("<div class=\"chart\">").Append(svg).Append("</div>");

            Table(sb, new[] { "Threads", "Time (s)", "Pages/s", "Speed-up", "Efficiency" },
                  r.Scaling.Select(s => new[] { N(s.Threads), N(s.Seconds, 1), N(s.PagesPerSec, 1), N(s.Speedup, 2) + "×", Pc(s.Efficiency) }),
                  new[] { true, true, true, true, true });
            if (!r.ScalingReliable)
                sb.Append("<p class=\"small\"><b>Indicative only:</b> ").Append(N(r.ScalingFiles)).Append(" files for ").Append(r.Threads)
                  .Append(" threads, so the largest files limit parallelism at high thread counts. Use a folder with many more files than CPU cores for a clearer result.</p>");
            sb.Append("<p class=\"small muted\">Efficiency = speed-up ÷ threads. Speed-up normally flattens beyond the number of physical cores (")
              .Append(r.PhysicalCores).Append(" here), and on laptops and hybrid CPUs (performance + efficiency cores) once the power/thermal limit is reached. ")
              .Append("Server CPUs with many full cores scale further; the clearest test is a run on the target server.</p>");
            Close(sb);
        }

        static string F(double v) => v.ToString("0.#", CultureInfo.InvariantCulture);
        static double NiceStep(double raw)
        {
            if (raw <= 0) return 1;
            double p = Math.Pow(10, Math.Floor(Math.Log10(raw))), m = raw / p;
            return (m <= 1 ? 1 : m <= 2 ? 2 : m <= 5 ? 5 : 10) * p;
        }

        static void Projection(StringBuilder sb, EvalResults r)
        {
            if (r.Projections.Count == 0) return;
            string lede = $"Digital PDFs: <b>{N(r.DigitalPagesPerSec, 1)} pages/s</b> on this machine ({H(r.DigitalBasis)}). ";
            if (r.MixIncludesOcr)
                lede += $"Scanned pages: <b>~{N(r.OcrPagesPerMinute)} pages/min</b> for OCR{(r.OcrSampleSmall ? " (measured on few pages – indicative)" : "")}. <b>Your mix</b> applies this collection's share of scanned pages ({Pc(r.ScannedShare)}). ";
            else if (r.ScannedShare > 0)
                lede += $"{Pc(r.ScannedShare)} of your pages look scanned; OCR was not run, so their extra cost is not included. ";
            lede += "This is the one-time initial ingestion; afterwards only new or changed files are processed.";
            Open(sb, "4. What would larger volumes take?", lede);
            TakeawayProjection(sb, r);

            if (r.MixIncludesOcr)
                Table(sb, new[] { "Pages", "Digital only – this machine", "Digital only – 4 machines", "Your mix – this machine", "Your mix – 4 machines" },
                      r.Projections.Select(p => new[] { N(p.Pages), Hours(p.HoursDigital), Hours(p.HoursDigital4), Hours(p.HoursMix), Hours(p.HoursMix4) }),
                      new[] { false, true, true, true, true });
            else
                Table(sb, new[] { "Pages", "This machine", "4 machines" },
                      r.Projections.Select(p => new[] { N(p.Pages), Hours(p.HoursDigital), Hours(p.HoursDigital4) }),
                      new[] { false, true, true });
            sb.Append("<p class=\"small muted\">Assumes a similar document mix and linear scaling across machines (each processes a separate share of files). Validate on the target hardware.</p>");
            Close(sb);
        }

        static void Search(StringBuilder sb, EvalResults r)
        {
            Open(sb, "5. Search speed",
                 "Queries were auto-selected from your collection's own words (rare, medium, common, phrases, AND, wildcard) so they reflect real content. " +
                 "<b>Search</b> = index lookup returning all hits ranked, with snippets for the top 10 (repeated 30×). <b>Locate</b> = Apryse <code>TextSearch</code> finding exact on-page positions for up to 10 hit pages.");
            TakeawaySearch(sb, r);
            Table(sb, new[] { "Query", "Type", "Pages", "Files", "Search p50 (ms)", "Search p95 (ms)", "Locate (ms)" },
                  r.Queries.Select(q => new[] { "<code>" + H(q.Query) + "</code>", H(q.Kind), N(q.HitPages), N(q.HitFiles), Ms(q.P50Ms), Ms(q.P95Ms), q.HitPages == 0 ? "–" : N(q.LocateMs) }),
                  new[] { false, false, true, true, true, true, true });
            if (r.Concurrent != null)
            {
                var c = r.Concurrent;
                sb.Append("<h3 style=\"font-size:15px;margin:18px 0 0\">Many users at once</h3>");
                Table(sb, new[] { "Concurrent users", "Duration", "Searches run", "Searches/s", "p50 (ms)", "p95 (ms)", "p99 (ms)", "Max (ms)" },
                      new[] { new[] { N(c.Users), N(c.Seconds, 0) + " s", N(c.Queries), N(c.Qps), Ms(c.P50Ms), Ms(c.P95Ms), Ms(c.P99Ms), Ms(c.MaxMs) } },
                      new[] { true, true, true, true, true, true, true, true });
                sb.Append("<p class=\"small muted\">p95 = 95% of searches finished within this time. Measured inside one process with the index in memory, as a search service would run it.</p>");
            }
            Close(sb);
        }

        static void Accuracy(StringBuilder sb, EvalResults r)
        {
            var a = r.Accuracy;
            if (a == null || a.Rows.Count == 0) return;
            Open(sb, "6. Accuracy: does the fast index miss anything?",
                 "The index is a shortcut. To prove it misses nothing, each query was also answered the slow, thorough way: " +
                 "Apryse <code>TextSearch</code> reading <b>every page of every file</b> (brute force). The matching file + page lists were compared.");
            TakeawayAccuracy(sb, r);
            sb.Append("<div class=\"tiles\">");
            Tile(sb, "Recall", Pc(a.Recall), $"{N(a.TotalBoth)} of {N(a.TotalBrute)} brute-force pages also found by the index",
                 a.Recall >= 0.995 ? "good" : a.Recall >= 0.97 ? "warning" : "critical", a.Recall >= 0.995 ? "Nothing missed" : "Some pages missed");
            Tile(sb, "Precision", Pc(a.Precision), $"{N(a.TotalBoth)} of {N(a.TotalIndex)} index pages confirmed by brute force",
                 a.Precision >= 0.995 ? "good" : a.Precision >= 0.97 ? "warning" : "critical", a.Precision >= 0.995 ? "No false hits" : "Some extra hits");
            Tile(sb, "Index vs. brute force", Multiple(SpeedMultiple(a)) + " faster", $"typical query (median of {a.Rows.Count}) on {N(a.Pages)} pages");
            sb.Append("</div>");
            Table(sb, new[] { "Query", "Index pages", "Brute-force pages", "Same", "Index (ms)", "Brute force (ms)" },
                  a.Rows.Select(x => new[] { "<code>" + H(x.Query) + "</code>", N(x.IndexPages), N(x.BrutePages),
                                             x.Both == x.BrutePages && x.Both == x.IndexPages ? "✓ identical" : N(x.Both), Ms(x.IndexMs), N(x.BruteMs) }),
                  new[] { false, true, true, true, true, true });
            sb.Append($"<p class=\"small muted\">Comparison set: {N(a.Files)} files / {N(a.Pages)} pages. ")
              .Append("This shows the index is consistent with Apryse's own page-by-page search. Both rely on Apryse's text extraction; to judge extraction quality itself, spot-check results against the documents.</p>");
            if (a.Discrepancies.Count > 0)
            {
                sb.Append("<details open><summary>Differences (").Append(a.Discrepancies.Count).Append(")</summary>");
                Table(sb, new[] { "Query", "File", "Page", "Found by" }, a.Discrepancies.Select(d => new[] { "<code>" + H(d.Query) + "</code>", H(d.File), N(d.Page), H(d.FoundBy) }));
                sb.Append("<p class=\"small muted\">Typical causes: a phrase that runs across a paragraph or heading break (the index matches it, page-by-page TextSearch does not), words split by hyphens or punctuation, ligatures, or text that is hidden on the page.</p></details>");
            }
            Close(sb);
        }

        static void Samples(StringBuilder sb, EvalResults r)
        {
            if (r.Samples.Count == 0) return;
            Open(sb, "7. Sample results from your documents", "Top hits for a few of the test queries, with the matching text in context.");
            foreach (var s in r.Samples)
            {
                sb.Append("<p style=\"margin:14px 0 4px\"><b>Query:</b> <code>").Append(H(s.Query)).Append("</code>");
                if (s.HighlightedPdf != null)
                    sb.Append(" · <a href=\"").Append(H(s.HighlightedPdf)).Append("\">open highlighted PDF</a> <span class=\"small muted\">(copy with every match highlighted)</span>");
                sb.Append("</p>");
                Table(sb, new[] { "File", "Page", "Context" }, s.Hits.Select(h => new[] { H(h.File), N(h.Page), "<span class=\"snip\">" + Mark(h.Snippet) + "</span>" }),
                      new[] { false, true, false });
            }
            Close(sb);
        }

        static string Mark(string snippet)
        {
            // snippets mark the match as [match]; render it as <mark>
            string e = H(snippet);
            int a = e.IndexOf('['), b = a < 0 ? -1 : e.IndexOf(']', a);
            return a >= 0 && b > a ? e.Substring(0, a) + "<mark>" + e.Substring(a + 1, b - a - 1) + "</mark>" + e.Substring(b + 1) : e;
        }

        // ------------------------------------------------------------------------------------------ takeaways
        // Generated from the measured data so the wording always matches the numbers (good, weak, or caveated).

        static void Takeaway(StringBuilder sb, string label, string headline, IEnumerable<string> points, IEnumerable<string> caveats)
        {
            sb.Append("<div class=\"takeaway\" role=\"note\"><div class=\"tk-label\">").Append(H(label)).Append("</div>")
              .Append("<div class=\"tk-head\">").Append(headline).Append("</div>");
            var pts = (points ?? Enumerable.Empty<string>()).Where(x => !string.IsNullOrEmpty(x)).ToList();
            if (pts.Count > 0) { sb.Append("<ul>"); foreach (var x in pts) sb.Append("<li>").Append(x).Append("</li>"); sb.Append("</ul>"); }
            foreach (var c in (caveats ?? Enumerable.Empty<string>()).Where(x => !string.IsNullOrEmpty(x)))
                sb.Append("<div class=\"tk-warn\"><b>Keep in mind:</b> ").Append(c).Append("</div>");
            sb.Append("</div>");
        }

        static double Median(IEnumerable<double> v)
        {
            var s = v.OrderBy(x => x).ToList();
            if (s.Count == 0) return 0;
            return s.Count % 2 == 1 ? s[s.Count / 2] : (s[s.Count / 2 - 1] + s[s.Count / 2]) / 2;
        }

        static double SpeedMultiple(AccuracyResult a) =>
            Median(a.Rows.Select(x => x.BruteMs)) / Math.Max(0.001, Median(a.Rows.Select(x => x.IndexMs)));

        static string Multiple(double m) =>
            m >= 10000 ? "over 10,000×" : m >= 1000 ? "over 1,000×" : m >= 100 ? "over 100×" : N(m, m < 10 ? 1 : 0) + "×";

        static string Sec(double s) => s < 1 ? Ms(s * 1000) + " ms" : N(s, s < 10 ? 1 : 0) + " s";
        static string Size(double mb) => mb < 1 ? N(mb * 1024) + " KB" : N(mb, 1) + " MB";

        static string BottomLine(EvalResults r)
        {
            var parts = new List<string> { $"Apryse read <b>{N(r.FilesOk)} PDFs ({N(r.Pages)} pages) in {Sec(r.ExtractSeconds)}</b>" };
            var hit = r.Queries.Where(q => q.HitPages > 0).ToList();
            if (hit.Count > 0)
                parts.Add(r.Concurrent != null
                    ? $"searches return in <b>{Ms(Median(hit.Select(q => q.P50Ms)))} ms</b> even with {r.Concurrent.Users} users at once"
                    : $"searches return in <b>{Ms(Median(hit.Select(q => q.P50Ms)))} ms</b>");
            if (r.Accuracy != null && r.Accuracy.Rows.Count > 0)
                parts.Add(r.Accuracy.Recall >= 0.9995 && r.Accuracy.Precision >= 0.9995
                    ? "the fast index found <b>exactly what reading every page found (100%)</b>"
                    : $"the fast index found <b>{Pc(r.Accuracy.Recall)}</b> of what reading every page found");
            if (r.Projections.Count > 1)
                parts.Add($"1 million pages would take about <b>{Hours(r.MixIncludesOcr ? r.Projections[1].HoursMix : r.Projections[1].HoursDigital)}</b> on this machine");
            string last = parts.Count > 1 ? parts[parts.Count - 1] : null;
            return parts.Count > 1
                ? string.Join(", ", parts.Take(parts.Count - 1)) + ", and " + last + "."
                : parts[0] + ".";
        }

        static void TakeawayIngestion(StringBuilder sb, EvalResults r)
        {
            int problems = r.FilesEncrypted + r.FilesError;
            string head = $"Apryse read {(problems == 0 ? "all " + N(r.Files) : N(r.FilesOk) + " of " + N(r.Files))} files ({N(r.Pages)} pages) in {Sec(r.ExtractSeconds)}, about {N(r.PagesPerSec)} pages per second.";
            var pts = new List<string>
            {
                $"Building the search index took only <b>{Sec(r.IndexBuildSeconds + r.IndexSaveSeconds)}</b>, so reading the PDFs is the only real cost; indexing on top of it is practically free.",
                $"Light on resources: peak memory <b>{N(r.PeakMemoryMB)} MB</b>, index size {Size(r.IndexMB)} ({N(r.IndexKBPer1kPages)} KB per 1,000 pages).",
            };
            var slow = r.Slowest.FirstOrDefault();
            if (slow != null && slow.Pages > 0)
                pts.Add($"The slowest file was <code>{H(slow.Name)}</code> ({N(slow.Pages)} pages, {N(slow.SizeMB, 1)} MB) at {Sec(slow.Ms / 1000)}; the biggest, most image-heavy files take longest, as expected.");
            pts.Add(problems == 0 ? "Every file opened: no password-protected or damaged files."
                                  : $"{N(problems)} file(s) could not be opened (password or damage). They were skipped and listed in section 1, and the run kept going.");
            if (r.OcrUsed)
                pts.Add($"OCR made <b>{N(r.OcrPages)}</b> scanned pages searchable at about {N(r.OcrPagesPerMinute)} pages/min, far slower than digital text, so OCR is best done once when files are added.");
            var cav = new List<string>();
            if (r.EmptyPages > 0 && !r.OcrRequested)
                cav.Add($"{N(r.EmptyPages)} pages ({Pc((double)r.EmptyPages / Math.Max(1, r.Pages))}) have no text layer (probably scanned) and aren't searchable yet. Re-run with OCR = Y to include them.");
            Takeaway(sb, "Key takeaway", head, pts, cav);
        }

        static void TakeawayScaling(StringBuilder sb, EvalResults r)
        {
            var two = r.Scaling.FirstOrDefault(x => x.Threads == 2);
            var last = r.Scaling.Last();
            string head = two != null
                ? $"Going from 1 to 2 threads made extraction {N(two.Speedup, 1)}× faster ({Pc(two.Efficiency)} efficient), so the work splits across CPU cores."
                : $"{last.Threads} threads were {N(last.Speedup, 1)}× faster than 1 thread.";
            var pts = new List<string>();
            var cav = new List<string>();
            if (last.Efficiency >= 0.6)
                pts.Add($"It keeps scaling: <b>{N(last.Speedup, 1)}× faster at {last.Threads} threads</b>. Adding cores, or machines, adds throughput.");
            else
            {
                pts.Add($"After that it levels off, reaching {N(last.Speedup, 1)}× at {last.Threads} threads.");
                if (!r.ScalingReliable)
                    pts.Add($"Main reason: only <b>{N(r.ScalingFiles)} files for {r.Threads} threads</b>, so the largest files keep a few threads busy while the rest wait.");
                pts.Add($"This machine has {r.PhysicalCores} physical cores ({H(r.Cpu)}). Laptop and hybrid CPUs also hit power limits early.");
                cav.Add("This doesn't mean Apryse stops scaling. Expect better results on a server with many more files than cores; run it there for the definitive number.");
            }
            Takeaway(sb, "Key takeaway", head, pts, cav);
        }

        static void TakeawayProjection(StringBuilder sb, EvalResults r)
        {
            if (r.Projections.Count < 3) return;
            Projection p100k = r.Projections[0], p1m = r.Projections[1], p10m = r.Projections[2];
            bool mix = r.MixIncludesOcr;
            double h1m = mix ? p1m.HoursMix : p1m.HoursDigital, h1m4 = mix ? p1m.HoursMix4 : p1m.HoursDigital4;
            string head = $"1 million pages would take about {Hours(h1m)} on this machine, or {Hours(h1m4)} split across 4 machines.";
            var pts = new List<string>
            {
                $"100,000 pages: <b>{Hours(mix ? p100k.HoursMix : p100k.HoursDigital)}</b>. 10 million pages: <b>{Hours(mix ? p10m.HoursMix : p10m.HoursDigital)}</b> (about {Hours(mix ? p10m.HoursMix4 : p10m.HoursDigital4)} on 4 machines).",
                "This is a <b>one-time cost</b>: after the first run, only new or changed files are processed.",
            };
            if (mix)
                pts.Add($"Includes OCR for your share of scanned pages ({Pc(r.ScannedShare)}). Digital PDFs alone would take {Hours(p1m.HoursDigital)} per million pages, so OCR is the dominant cost.");
            var cav = new List<string>();
            if (!mix && r.ScannedShare > 0)
                cav.Add($"Not included: {Pc(r.ScannedShare)} of the pages look scanned. OCR would add time for those; run with OCR to measure it.");
            cav.Add("Estimated from this machine and this sample, assuming a similar document mix. Confirm on the target hardware.");
            Takeaway(sb, "Key takeaway", head, pts, cav);
        }

        static void TakeawaySearch(StringBuilder sb, EvalResults r)
        {
            var hit = r.Queries.Where(q => q.HitPages > 0).ToList();
            if (hit.Count == 0) return;
            var biggest = hit.OrderByDescending(q => q.HitPages).First();
            string head = $"Searches are near-instant: typically {Ms(Median(hit.Select(q => q.P50Ms)))} ms, and at most {Ms(r.Queries.Max(q => q.P95Ms))} ms (95th percentile), even for common words found on {N(biggest.HitPages)} pages.";
            var pts = new List<string>();
            if (r.Concurrent != null)
            {
                var c = r.Concurrent;
                string verdict = c.P95Ms < 100 ? "Search speed is not the bottleneck." : c.P95Ms < 500 ? "Fast enough for interactive use." : "Slower than interactive; see the notes.";
                pts.Add($"With <b>{c.Users} users searching non-stop at the same time</b>, it handled {N(c.Qps)} searches per second, and 95% finished within {Ms(c.P95Ms)} ms. {verdict}");
            }
            var loc = hit.Where(q => q.Located > 0).ToList();
            if (loc.Count > 0)
                pts.Add($"Finding the exact on-page positions for highlighting takes longer ({N(loc.Min(q => q.LocateMs))}–{N(loc.Max(q => q.LocateMs))} ms) because it reopens the matching PDFs. It's only done for the results being shown.");
            var cav = new List<string>();
            var none = r.Queries.Where(q => q.HitPages == 0).ToList();
            if (none.Count > 0)
                cav.Add($"{none.Count} test search{(none.Count == 1 ? "" : "es")} found nothing ({string.Join(", ", none.Select(q => "<code>" + H(q.Query) + "</code>"))}). " +
                        (none.All(q => q.Kind.Contains("AND")) ? "That's a correct answer, because those words never appear together on the same page, not an error."
                                                              : "That's a correct answer, because no page matches it, not an error."));
            Takeaway(sb, "Key takeaway", head, pts, cav);
        }

        static void TakeawayAccuracy(StringBuilder sb, EvalResults r)
        {
            var a = r.Accuracy;
            bool perfect = a.Recall >= 0.9995 && a.Precision >= 0.9995;
            string head = perfect
                ? $"The fast index found exactly the same {N(a.TotalBrute)} pages as reading every page with Apryse TextSearch: nothing missed, nothing extra."
                : $"The index found {Pc(a.Recall)} of the pages that reading every page found, and {Pc(a.Precision)} of its hits were confirmed.";
            double mIdx = Median(a.Rows.Select(x => x.IndexMs)), mBf = Median(a.Rows.Select(x => x.BruteMs));
            var pts = new List<string>
            {
                $"And it's <b>{Multiple(SpeedMultiple(a))} faster</b>: about {Ms(mIdx)} ms per search instead of {Sec(mBf / 1000)}.",
            };
            if (perfect) pts.Add("So there's <b>no trade-off between speed and accuracy</b>.");
            pts.Add("The gap widens with more documents: brute force slows down as the collection grows, while the index lookup barely changes.");
            var cav = new List<string>();
            if (a.Discrepancies.Count > 0) cav.Add("The differences are listed below, with the usual causes.");
            cav.Add("This proves the index is consistent with Apryse's own page-by-page search. To judge text-extraction quality itself, spot-check a few results against the documents.");
            Takeaway(sb, "Key takeaway", head, pts, cav);
        }

        static void Notes(StringBuilder sb, EvalResults r)
        {
            if (r.Notes.Count == 0) return;
            Open(sb, "8. Notes and caveats", null);
            sb.Append("<ul>");
            foreach (var n in r.Notes) sb.Append("<li>").Append(H(n)).Append("</li>");
            sb.Append("</ul>");
            Close(sb);
        }

        static void Method(StringBuilder sb, EvalResults r)
        {
            Open(sb, "9. How this was measured", null);
            sb.Append("<ul>")
              .Append("<li><b>Machine:</b> ").Append(H(r.Cpu)).Append(" · ").Append(r.PhysicalCores).Append(" physical / ").Append(r.LogicalCores).Append(" logical cores · ").Append(N(r.RamGB, 1)).Append(" GB RAM · ").Append(H(r.Os)).Append("</li>")
              .Append("<li><b>Extraction:</b> each PDF opened with <code>PDFDoc</code>, every page read with <code>TextExtractor</code>; ")
              .Append(r.OcrRequested ? "pages with no text were OCR'd with <code>OCRModule</code>. " : "OCR was not enabled. ")
              .Append("Password-protected and damaged files are skipped and listed.</li>")
              .Append("<li><b>Index:</b> each word mapped to the pages it appears on (plain .NET code, no third-party search engine), saved as <code>index.idx</code> in this folder.</li>")
              .Append("<li><b>Search:</b> words are looked up in the index; phrases are verified against the page text; results ranked by relevance.</li>")
              .Append("<li><b>Locate:</b> Apryse <code>TextSearch</code> + <code>Highlights</code> on the matching pages only, giving exact word positions for highlighting in a viewer.</li>")
              .Append("<li><b>Accuracy:</b> brute-force Apryse <code>TextSearch</code> (whole word) over every page of the comparison set, compared with the index results (OCR-only pages excluded, since their text is not in the source PDF).</li>")
              .Append("<li><b>Files written:</b> <code>report.html</code>, <code>results.json</code>, <code>files.csv</code>, <code>index.idx</code>")
              .Append(r.Samples.Any(s => s.HighlightedPdf != null) ? ", <code>highlighted/</code>" : "").Append(". Delete the folder to remove all of them.</li>")
              .Append("</ul>");
            Close(sb);
        }
    }
}
