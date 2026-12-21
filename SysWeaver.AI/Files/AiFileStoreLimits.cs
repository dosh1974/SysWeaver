using System;

namespace SysWeaver.AI
{
    /// <summary>
    /// The limits of an <see cref="AiFileStore"/>: how much it may keep in memory and on disc, and when a file goes to disc
    /// </summary>
    public sealed class AiFileStoreLimits
    {
        /// <inheritdoc />
        public override string ToString() => String.Concat(
            "Memory: ", (MaxMemoryBytes >> 10).ToString(), " KB, disc: ", (MaxDiscBytes >> 10).ToString(), " KB, files over ", (DiscThresholdBytes >> 10).ToString(), " KB on disc");

        /// <summary>
        /// The most bytes the files kept in memory may use (documents and small files, with the earlier versions of the documents)
        /// </summary>
        public long MaxMemoryBytes = 10L << 20;

        /// <summary>
        /// The most bytes the files kept on disc may use
        /// </summary>
        public long MaxDiscBytes = 100L << 20;

        /// <summary>
        /// A file (that isn't an editable document) larger than this is kept on disc
        /// </summary>
        public long DiscThresholdBytes = 100L << 10;

        /// <summary>
        /// The number of earlier versions kept of each document (to look at or go back to)
        /// </summary>
        public int DocumentVersions = 10;

        /// <summary>
        /// True to keep every file on disc (except documents that are created as such)
        /// </summary>
        public bool AlwaysDisc;

        /// <summary>
        /// Get a copy
        /// </summary>
        /// <returns>The copy</returns>
        public AiFileStoreLimits Clone() => (AiFileStoreLimits)MemberwiseClone();

        /// <summary>
        /// Make the limits of a chat store from the parameters of the AI service, with the overrides of the session parameters
        /// </summary>
        /// <param name="sp">The service parameters, null for the defaults</param>
        /// <param name="p">The session parameters, null for no overrides</param>
        /// <returns>The limits</returns>
        public static AiFileStoreLimits From(AiServiceParams sp, AiSessionParams p)
        {
            var l = new AiFileStoreLimits();
            if (sp != null)
            {
                l.MaxMemoryBytes = Bytes(sp.FileStoreMemoryMB, 20);
                l.MaxDiscBytes = Bytes(sp.FileStoreDiscMB, 20);
                l.DiscThresholdBytes = Bytes(sp.FileStoreDiscThresholdKB, 10);
                l.DocumentVersions = Math.Max(0, sp.DocumentVersions);
            }
            if (p != null)
            {
                if (p.FileStoreMemoryMB.HasValue)
                    l.MaxMemoryBytes = Bytes(p.FileStoreMemoryMB.Value, 20);
                if (p.FileStoreDiscMB.HasValue)
                    l.MaxDiscBytes = Bytes(p.FileStoreDiscMB.Value, 20);
                if (p.FileStoreDiscThresholdKB.HasValue)
                    l.DiscThresholdBytes = Bytes(p.FileStoreDiscThresholdKB.Value, 10);
            }
            return l;
        }

        static long Bytes(double v, int shift)
            => v <= 0 ? 0 : (long)Math.Min(v * (1L << shift), long.MaxValue / 2);
    }
}
