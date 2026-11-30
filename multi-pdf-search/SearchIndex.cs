using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;

namespace MultiPdfSearchPOC
{
    /// <summary>One indexed source file. Size + LastWriteUtc drive incremental re-indexing.</summary>
    sealed class DocEntry
    {
        public string Path;
        public long Size;
        public long LastWriteUtcTicks;
        public int PageCount;
        public string Status = "ok";          // ok | encrypted | error:<msg>
        public int FirstPageId;               // index into SearchIndex.Pages
    }

    /// <summary>Text of a single page (whitespace-collapsed, original case) – used for phrase verification + snippets.</summary>
    sealed class PageEntry
    {
        public int DocId;
        public int PageNum;                   // 1-based, as used by PDFNet
        public string Text;
        public bool FromOcr;
    }

    /// <summary>
    /// Page-level inverted index: term -> sorted list of global page ids.
    /// Persisted as a single gzip'd binary file (no third-party dependencies).
    /// </summary>
    sealed class SearchIndex
    {
        const int Magic = 0x58444950;          // "PIDX"
        const int Version = 2;                 // v2: postings carry term frequency per page

        public readonly List<DocEntry> Docs = new List<DocEntry>();
        public readonly List<PageEntry> Pages = new List<PageEntry>();
        Dictionary<string, int[]> _postings = new Dictionary<string, int[]>(StringComparer.Ordinal);
        Dictionary<string, ushort[]> _tf = new Dictionary<string, ushort[]>(StringComparer.Ordinal);   // parallel to _postings
        string[] _sortedTerms = Array.Empty<string>();   // for prefix (wildcard) lookups

        public int TermCount => _postings.Count;

        // ------------------------------------------------------------------ tokenizer

        /// <summary>Unicode-aware tokenizer: runs of letters/digits, lower-cased (invariant).</summary>
        public static IEnumerable<string> Tokenize(string text)
        {
            if (string.IsNullOrEmpty(text)) yield break;
            var sb = new StringBuilder(32);
            foreach (char c in text)
            {
                if (char.IsLetterOrDigit(c)) sb.Append(char.ToLowerInvariant(c));
                else if (sb.Length > 0) { yield return sb.ToString(); sb.Clear(); }
            }
            if (sb.Length > 0) yield return sb.ToString();
        }

        // ------------------------------------------------------------------ build

        public void BuildPostings()
        {
            var tmp = new Dictionary<string, (List<int> pids, List<ushort> tf)>(StringComparer.Ordinal);
            var counts = new Dictionary<string, int>(StringComparer.Ordinal);
            for (int pid = 0; pid < Pages.Count; pid++)
            {
                counts.Clear();
                foreach (var tok in Tokenize(Pages[pid].Text))
                    counts[tok] = counts.TryGetValue(tok, out int c) ? c + 1 : 1;
                foreach (var kv in counts)
                {
                    if (!tmp.TryGetValue(kv.Key, out var e)) tmp[kv.Key] = e = (new List<int>(), new List<ushort>());
                    e.pids.Add(pid);                       // pids are visited in ascending order => already sorted
                    e.tf.Add((ushort)Math.Min(kv.Value, ushort.MaxValue));
                }
            }
            _postings = tmp.ToDictionary(kv => kv.Key, kv => kv.Value.pids.ToArray(), StringComparer.Ordinal);
            _tf = tmp.ToDictionary(kv => kv.Key, kv => kv.Value.tf.ToArray(), StringComparer.Ordinal);
            _sortedTerms = _postings.Keys.OrderBy(k => k, StringComparer.Ordinal).ToArray();
        }

        public int[] GetPostings(string term) =>
            _postings.TryGetValue(term, out var p) ? p : Array.Empty<int>();

        /// <summary>Union of postings for every term starting with prefix (binary search on the sorted term list).</summary>
        public int[] GetPrefixPostings(string prefix)
        {
            int lo = 0, hi = _sortedTerms.Length;
            while (lo < hi)
            {
                int mid = (lo + hi) / 2;
                if (string.CompareOrdinal(_sortedTerms[mid], prefix) < 0) lo = mid + 1; else hi = mid;
            }
            var set = new SortedSet<int>();
            for (int i = lo; i < _sortedTerms.Length && _sortedTerms[i].StartsWith(prefix, StringComparison.Ordinal); i++)
                set.UnionWith(_postings[_sortedTerms[i]]);
            return set.ToArray();
        }

        public int DocFrequencyPages(string term) => GetPostings(term).Length;

        /// <summary>How many times term occurs on page pid (0 if not at all). Binary search in the posting list.</summary>
        public int TermFrequency(string term, int pid)
        {
            if (!_postings.TryGetValue(term, out var p)) return 0;
            int i = Array.BinarySearch(p, pid);
            return i >= 0 ? _tf[term][i] : 0;
        }

        /// <summary>Every indexed term with the number of pages it appears on (used to auto-pick benchmark queries).</summary>
        public IEnumerable<(string term, int pages)> Terms() => _postings.Select(kv => (kv.Key, kv.Value.Length));

        // ------------------------------------------------------------------ persistence

        public void Save(string path)
        {
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(path)));
            string tmpPath = path + ".tmp";
            using (var fs = File.Create(tmpPath))
            using (var gz = new GZipStream(fs, CompressionLevel.Fastest))
            using (var w = new BinaryWriter(gz, Encoding.UTF8))
            {
                w.Write(Magic); w.Write(Version);

                w.Write(Docs.Count);
                foreach (var d in Docs)
                {
                    w.Write(d.Path); w.Write(d.Size); w.Write(d.LastWriteUtcTicks);
                    w.Write(d.PageCount); w.Write(d.Status); w.Write(d.FirstPageId);
                }

                w.Write(Pages.Count);
                foreach (var p in Pages)
                {
                    w.Write(p.DocId); w.Write(p.PageNum); w.Write(p.FromOcr); w.Write(p.Text ?? "");
                }

                w.Write(_postings.Count);
                foreach (var kv in _postings)
                {
                    w.Write(kv.Key);
                    w.Write(kv.Value.Length);
                    int prev = 0;
                    var tf = _tf[kv.Key];
                    for (int j = 0; j < kv.Value.Length; j++)
                    {
                        Write7Bit(w, kv.Value[j] - prev); prev = kv.Value[j];             // delta + varint
                        Write7Bit(w, tf[j]);
                    }
                }
            }
            if (File.Exists(path)) File.Delete(path);
            File.Move(tmpPath, path);
        }

        public static SearchIndex Load(string path)
        {
            var idx = new SearchIndex();
            using (var fs = File.OpenRead(path))
            using (var gz = new GZipStream(fs, CompressionMode.Decompress))
            using (var bs = new BufferedStream(gz, 1 << 16))
            using (var r = new BinaryReader(bs, Encoding.UTF8))
            {
                if (r.ReadInt32() != Magic) throw new InvalidDataException("Not a POC index file");
                if (r.ReadInt32() != Version) throw new InvalidDataException("Unsupported index version");

                int nd = r.ReadInt32();
                for (int i = 0; i < nd; i++)
                    idx.Docs.Add(new DocEntry
                    {
                        Path = r.ReadString(), Size = r.ReadInt64(), LastWriteUtcTicks = r.ReadInt64(),
                        PageCount = r.ReadInt32(), Status = r.ReadString(), FirstPageId = r.ReadInt32()
                    });

                int np = r.ReadInt32();
                for (int i = 0; i < np; i++)
                    idx.Pages.Add(new PageEntry { DocId = r.ReadInt32(), PageNum = r.ReadInt32(), FromOcr = r.ReadBoolean(), Text = r.ReadString() });

                int nt = r.ReadInt32();
                var dict = new Dictionary<string, int[]>(nt, StringComparer.Ordinal);
                var tfs = new Dictionary<string, ushort[]>(nt, StringComparer.Ordinal);
                for (int i = 0; i < nt; i++)
                {
                    string term = r.ReadString();
                    int n = r.ReadInt32();
                    var arr = new int[n]; var tf = new ushort[n];
                    int prev = 0;
                    for (int j = 0; j < n; j++) { prev += Read7Bit(r); arr[j] = prev; tf[j] = (ushort)Read7Bit(r); }
                    dict[term] = arr; tfs[term] = tf;
                }
                idx._postings = dict; idx._tf = tfs;
                idx._sortedTerms = dict.Keys.OrderBy(k => k, StringComparer.Ordinal).ToArray();
            }
            return idx;
        }

        static void Write7Bit(BinaryWriter w, int v)
        {
            uint u = (uint)v;
            while (u >= 0x80) { w.Write((byte)(u | 0x80)); u >>= 7; }
            w.Write((byte)u);
        }

        static int Read7Bit(BinaryReader r)
        {
            int result = 0, shift = 0; byte b;
            do { b = r.ReadByte(); result |= (b & 0x7F) << shift; shift += 7; } while ((b & 0x80) != 0);
            return result;
        }
    }
}
