using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace SysWeaver.MicroService
{
    /// <summary>
    /// The result of a verification of the audit hash chain (<see cref="SimpleAuditService.VerifyAuditChain"/>)
    /// </summary>
    public sealed class AuditChainReport
    {
        /// <summary>True if no record of the chain was changed, removed, added or reordered, and nothing is missing at the end</summary>
        public bool Ok;
        /// <summary>The number of chained records that were checked</summary>
        public long Records;
        /// <summary>The number of records written before the chain existed (not checked)</summary>
        public long Unchained;
        /// <summary>The first and last place of the chain found in the files</summary>
        public long FirstSeq;
        /// <summary>The last place of the chain found in the files</summary>
        public long LastSeq;
        /// <summary>The last place of the chain that the server wrote (kept outside the audit files)</summary>
        public long HeadSeq;
        /// <summary>What is wrong (at most 50)</summary>
        public String[] Problems;
    }

    sealed partial class SimpleAuditStorage
    {
        #region Hash chain (tamper evidence)

        /// <summary>
        /// The chain state that is kept outside the audit files (<see cref="KeyValueStore.AllApp"/>)
        /// </summary>
        public sealed class ChainState
        {
            /// <summary>The last place written</summary>
            public long Seq { get; set; }
            /// <summary>The hash of the last record written</summary>
            public String Hash { get; set; }
            /// <summary>When it was saved (UTC)</summary>
            public DateTime Time { get; set; }
            /// <summary>The places that were pruned (pairs of first, last)</summary>
            public long[] Pruned { get; set; }
        }

        const String ChainKeyName = "SimpleAudit.ChainKey";
        /// <summary>
        /// The key value store name of the chain state of these folders (one chain per audit storage)
        /// </summary>
        String ChainStateName => "SimpleAudit.ChainState." + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(String.Join("|", StorageFolders.Select(x => Path.GetFullPath(x).TrimEnd(Path.DirectorySeparatorChar).ToLowerInvariant()))))).Substring(0, 16);

        /// <summary>The key of the record hashes (persisted, per application)</summary>
        byte[] ChainKey;
        /// <summary>The last place written (only changed within the write lock)</summary>
        long ChainSeq;
        /// <summary>The hash of the last record written (only changed within the write lock)</summary>
        String ChainHash;
        /// <summary>The pruned places, merged ranges (first, last)</summary>
        readonly List<(long First, long Last)> Pruned = new();
        long SavedSeq = -1;
        DateTime HeadLogged;

        static byte[] GetChainKey()
        {
            try
            {
                var s = KeyValueStore.AllApp.TryGet<String>(ChainKeyName);
                if (!String.IsNullOrEmpty(s))
                {
                    var b = Convert.FromBase64String(s);
                    if (b.Length == 32)
                        return b;
                }
                var n = RandomNumberGenerator.GetBytes(32);
                KeyValueStore.AllApp.Set(ChainKeyName, Convert.ToBase64String(n));
                return n;
            }
            catch
            {
                return RandomNumberGenerator.GetBytes(32);
            }
        }

        /// <summary>
        /// Load the key and the head of the chain; the files written after the head was saved (ex: the process was stopped right after a write) move the head on
        /// </summary>
        void LoadChain()
        {
            ChainKey = GetChainKey();
            ChainState st = null;
            try
            {
                st = KeyValueStore.AllApp.TryGet<ChainState>(ChainStateName);
            }
            catch
            {
            }
            ChainSeq = st?.Seq ?? 0;
            ChainHash = st?.Hash;
            var p = st?.Pruned;
            if (p != null)
                for (int i = 0; i + 1 < p.Length; i += 2)
                    Pruned.Add((p[i], p[i + 1]));
            //  (no saved state: every file is scanned)
            var since = st == null ? DateTime.MinValue : st.Time.AddMinutes(-5);
            Segment[] recent;
            lock (Segments)
                recent = Segments.Where(x => x.LastWrite >= since).ToArray();
            foreach (var s in recent)
                foreach (var l in ReadChainLinks(s.Filename))
                    if (l.Valid && (l.Seq > ChainSeq))
                    {
                        ChainSeq = l.Seq;
                        ChainHash = l.H;
                    }
            SavedSeq = st?.Seq ?? -1;
        }

        void SaveChainState()
        {
            if (ChainSeq == SavedSeq)
                return;
            try
            {
                KeyValueStore.AllApp.Set(ChainStateName, new ChainState
                {
                    Seq = ChainSeq,
                    Hash = ChainHash,
                    Time = DateTime.UtcNow,
                    Pruned = Pruned.SelectMany(x => new[] { x.First, x.Last }).ToArray(),
                });
                SavedSeq = ChainSeq;
            }
            catch (Exception ex)
            {
                Msg?.AddMessage("[SimpleAudit] Failed to save the head of the audit hash chain", ex, MessageLevels.Warning);
            }
            //  The head in the log too (a log shipped elsewhere shows when records at the end were removed), at most once an hour
            var now = DateTime.UtcNow;
            if ((now - HeadLogged).TotalHours >= 1)
            {
                HeadLogged = now;
                Msg?.AddMessage(String.Concat("[SimpleAudit] Audit chain head #", ChainSeq.ToString(System.Globalization.CultureInfo.InvariantCulture), " ", ChainHash), MessageLevels.Info);
            }
        }

        void AddPruned(long[] seqs)
        {
            foreach (var x in seqs.OrderBy(x => x))
            {
                var i = Pruned.FindIndex(r => (x >= r.First - 1) && (x <= r.Last + 1));
                if (i < 0)
                    Pruned.Add((x, x));
                else
                    Pruned[i] = (Math.Min(Pruned[i].First, x), Math.Max(Pruned[i].Last, x));
            }
            //  Merge touching ranges, at most 1000 ranges are kept (the oldest are merged)
            Pruned.Sort((a, b) => a.First.CompareTo(b.First));
            for (int i = Pruned.Count - 1; i > 0; --i)
                if ((Pruned[i].First <= Pruned[i - 1].Last + 1) || (Pruned.Count > 1000))
                {
                    Pruned[i - 1] = (Pruned[i - 1].First, Math.Max(Pruned[i - 1].Last, Pruned[i].Last));
                    Pruned.RemoveAt(i);
                }
        }

        bool IsPruned(long seq)
            => Pruned.Any(r => (seq >= r.First) && (seq <= r.Last));

        String HashOf(String json)
            => Convert.ToBase64String(HMACSHA256.HashData(ChainKey, Encoding.UTF8.GetBytes(json)));

        const String HashMember = ",\"H\":\"";

        /// <summary>
        /// The line of a record with its place in the chain: the record with Seq and P, and its keyed hash H as the last member
        /// (H = HMAC of the line without H, so a verification hashes the exact text that was written)
        /// </summary>
        String ChainLine(Record r)
        {
            r.Seq = ++ChainSeq;
            r.P = ChainHash;
            r.H = null;
            var json = JsonSerializer.Serialize(r, Options);
            var h = HashOf(json);
            ChainHash = h;
            r.Seq = null;
            r.P = null;
            return String.Concat(json.AsSpan(0, json.Length - 1), HashMember, h, "\"}");
        }

        /// <summary>
        /// A record of the chain as read from a file
        /// </summary>
        internal readonly record struct ChainLink(long Seq, String P, String H, bool Valid, int Line);

        /// <summary>
        /// The chained records of a file (records without a place are skipped, a line whose hash doesn't match is returned with Valid false)
        /// </summary>
        IEnumerable<ChainLink> ReadChainLinks(String filename)
        {
            String[] lines;
            try
            {
                using var f = new FileStream(filename, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var r = new StreamReader(f, Encoding.UTF8);
                lines = r.ReadToEnd().Split('\n');
            }
            catch
            {
                yield break;
            }
            for (int i = 0; i < lines.Length; ++i)
            {
                var line = lines[i].TrimEnd('\r');
                if (line.Length <= 1)
                    continue;
                Record rec;
                try
                {
                    rec = JsonSerializer.Deserialize<Record>(line, Options);
                }
                catch (JsonException)
                {
                    //  Incomplete line (a failed write or a terminated process)
                    continue;
                }
                if ((rec?.Seq == null) || (rec.H == null))
                    continue;
                var at = line.LastIndexOf(HashMember, StringComparison.Ordinal);
                var valid = (at > 0) && line.EndsWith("\"}", StringComparison.Ordinal)
                    && CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(HashOf(String.Concat(line.AsSpan(0, at), "}"))), Encoding.ASCII.GetBytes(rec.H));
                yield return new ChainLink(rec.Seq.Value, rec.P, rec.H, valid, i + 1);
            }
        }

        /// <summary>
        /// Count the records of all files that were written before the chain existed
        /// </summary>
        static long CountUnchained(String filename)
        {
            long n = 0;
            try
            {
                foreach (var line in File.ReadLines(filename))
                    if ((line.Length > 1) && !line.Contains("\"Seq\":", StringComparison.Ordinal))
                        ++n;
            }
            catch
            {
            }
            return n;
        }

        /// <summary>
        /// Verify the hash chain of every file: each record is unchanged (its keyed hash), follows the record before it (the place and the previous hash),
        /// nothing is missing between them (except the pruned records) and nothing is missing at the end (the head kept outside the files).
        /// </summary>
        /// <returns>The report</returns>
        public AuditChainReport Verify()
        {
            String[] files;
            long head;
            String headHash;
            lock (WriteLock)
            {
                lock (Segments)
                    files = Segments.Select(x => x.Filename).ToArray();
                head = ChainSeq;
                headHash = ChainHash;
            }
            var problems = new List<String>();
            void Problem(String p)
            {
                if (problems.Count < 50)
                    problems.Add(p);
            }
            var links = new List<(ChainLink L, String File)>();
            long unchained = 0;
            foreach (var f in files)
            {
                unchained += CountUnchained(f);
                foreach (var l in ReadChainLinks(f))
                {
                    links.Add((l, f));
                    if (!l.Valid)
                        Problem(String.Concat("Record #", l.Seq.ToString(System.Globalization.CultureInfo.InvariantCulture), " (", Path.GetFileName(f), " line ", l.Line.ToString(System.Globalization.CultureInfo.InvariantCulture), ") was changed: its hash doesn't match"));
                }
            }
            links.Sort((a, b) => a.L.Seq.CompareTo(b.L.Seq));
            for (int i = 1; i < links.Count; ++i)
            {
                var a = links[i - 1].L;
                var b = links[i].L;
                if (b.Seq == a.Seq)
                {
                    Problem(String.Concat("Record #", b.Seq.ToString(System.Globalization.CultureInfo.InvariantCulture), " is there twice (", Path.GetFileName(links[i].File), " line ", b.Line.ToString(System.Globalization.CultureInfo.InvariantCulture), ")"));
                    continue;
                }
                if (b.Seq != a.Seq + 1)
                {
                    var missing = Enumerable.Range(0, (int)Math.Min(b.Seq - a.Seq - 1, 1000)).Select(x => a.Seq + 1 + x).Where(x => !IsPruned(x)).ToArray();
                    if (missing.Length > 0)
                        Problem(String.Concat("Records #", missing[0].ToString(System.Globalization.CultureInfo.InvariantCulture), (missing.Length > 1 ? " to #" + missing[^1].ToString(System.Globalization.CultureInfo.InvariantCulture) : ""), " are missing (not pruned)"));
                    continue;
                }
                if (!String.Equals(b.P, a.H, StringComparison.Ordinal))
                    Problem(String.Concat("Record #", b.Seq.ToString(System.Globalization.CultureInfo.InvariantCulture), " doesn't follow record #", a.Seq.ToString(System.Globalization.CultureInfo.InvariantCulture), " (the previous hash differs)"));
            }
            var last = links.Count > 0 ? links[^1].L : default;
            if ((links.Count > 0) || (head > 0))
            {
                if (last.Seq < head)
                {
                    var missing = Enumerable.Range(0, (int)Math.Min(head - last.Seq, 1000)).Select(x => last.Seq + 1 + x).Where(x => !IsPruned(x)).ToArray();
                    if (missing.Length > 0)
                        Problem(String.Concat("The last ", (head - last.Seq).ToString(System.Globalization.CultureInfo.InvariantCulture), " record(s) are missing: the server wrote up to #", head.ToString(System.Globalization.CultureInfo.InvariantCulture), ", the files end at #", last.Seq.ToString(System.Globalization.CultureInfo.InvariantCulture)));
                }
                else if ((last.Seq == head) && !String.Equals(last.H, headHash, StringComparison.Ordinal))
                    Problem(String.Concat("The last record #", head.ToString(System.Globalization.CultureInfo.InvariantCulture), " isn't the one the server wrote"));
                else if (last.Seq > head)
                    Problem(String.Concat("The files have records after the last one the server wrote (#", head.ToString(System.Globalization.CultureInfo.InvariantCulture), ")"));
            }
            return new AuditChainReport
            {
                Ok = problems.Count == 0,
                Records = links.Count,
                Unchained = unchained,
                FirstSeq = links.Count > 0 ? links[0].L.Seq : 0,
                LastSeq = last.Seq,
                HeadSeq = head,
                Problems = problems.ToArray(),
            };
        }

        #endregion//Hash chain (tamper evidence)
    }
}
