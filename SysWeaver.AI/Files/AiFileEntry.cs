using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using SysWeaver.Net;

namespace SysWeaver.AI
{
    /// <summary>
    /// Where the content of a file of an <see cref="AiFileStore"/> is kept
    /// </summary>
    public enum AiFileLocations
    {
        /// <summary>
        /// An editable text document in memory
        /// </summary>
        Document,
        /// <summary>
        /// A file in memory
        /// </summary>
        Memory,
        /// <summary>
        /// A file on disc
        /// </summary>
        Disc,
        /// <summary>
        /// A folder of files on disc (that refer to each other)
        /// </summary>
        Folder,
    }

    /// <summary>
    /// An earlier version of a document: the part of the text that the next version replaced (the text before <see cref="Start"/> and after
    /// <see cref="Start"/> + <see cref="NewLength"/> is the same in both versions)
    /// </summary>
    sealed class AiDocumentDelta
    {
        public AiDocumentDelta(int version, int start, String oldText, int newLength)
        {
            Version = version;
            Start = start;
            OldText = oldText;
            NewLength = newLength;
        }

        /// <summary>
        /// The version that this delta restores
        /// </summary>
        public readonly int Version;

        /// <summary>
        /// Where the changed part starts
        /// </summary>
        public readonly int Start;

        /// <summary>
        /// The text of the earlier version in the changed part
        /// </summary>
        public readonly String OldText;

        /// <summary>
        /// The length of the changed part in the next version
        /// </summary>
        public readonly int NewLength;

        /// <summary>
        /// Turn the next version into this one
        /// </summary>
        /// <param name="next">The text of the next version</param>
        /// <returns>The text of this version</returns>
        public String Undo(String next)
            => String.Concat(next.AsSpan(0, Start), OldText, next.AsSpan(Start + NewLength));

        /// <summary>
        /// The memory used (counted in UTF-8 bytes)
        /// </summary>
        public long Bytes => Encoding.UTF8.GetByteCount(OldText) + 32;

        /// <summary>
        /// Make the delta that turns <paramref name="next"/> back into <paramref name="prev"/>: the common start and end are left out
        /// </summary>
        /// <param name="version">The version of <paramref name="prev"/></param>
        /// <param name="prev">The earlier text</param>
        /// <param name="next">The next text</param>
        /// <returns>The delta</returns>
        public static AiDocumentDelta Make(int version, String prev, String next)
        {
            var max = Math.Min(prev.Length, next.Length);
            var start = prev.AsSpan(0, max).CommonPrefixLength(next.AsSpan(0, max));
            var end = 0;
            var maxEnd = max - start;
            while ((end < maxEnd) && (prev[prev.Length - 1 - end] == next[next.Length - 1 - end]))
                ++end;
            return new AiDocumentDelta(version, start, prev.Substring(start, prev.Length - start - end), next.Length - start - end);
        }
    }

    /// <summary>
    /// A file (or a folder of files) of an <see cref="AiFileStore"/>
    /// </summary>
    sealed class AiFileEntry
    {
        /// <inheritdoc />
        public override string ToString() => String.Concat(Name, " (", Location.ToString(), ", ", Size.ToString(), " bytes)");

        /// <summary>
        /// The key of the entry: the name in lower case (a file of a folder: "folder/relative/path")
        /// </summary>
        public String Key;

        /// <summary>
        /// The name with its casing (a file of a folder: "folder/relative/path")
        /// </summary>
        public String Name;

        /// <summary>
        /// The name it was made with, before a unique suffix was added
        /// </summary>
        public String Wanted;

        /// <summary>
        /// The mime type (with "; charset=UTF-8" for text)
        /// </summary>
        public String Mime;

        /// <summary>
        /// The url of the file (as tools answer it)
        /// </summary>
        public String Url;

        /// <summary>
        /// What made the file, may be null
        /// </summary>
        public String CreatedBy;

        /// <summary>
        /// When the file was added
        /// </summary>
        public DateTime Created;

        /// <summary>
        /// When the file was last changed
        /// </summary>
        public DateTime Modified;

        /// <summary>
        /// When the file was last read or written (UTC ticks)
        /// </summary>
        public long LastUsedTicks;

        /// <summary>
        /// True for an intermediate file that may be removed first when the store is full
        /// </summary>
        public bool Temporary;

        /// <summary>
        /// Where the content is
        /// </summary>
        public AiFileLocations Location;

        /// <summary>
        /// The folder of a file that belongs to a folder, else null
        /// </summary>
        public AiFileEntry Folder;

        /// <summary>
        /// The bytes of a <see cref="AiFileLocations.Memory"/> file
        /// </summary>
        public Byte[] Data;

        /// <summary>
        /// The text of a <see cref="AiFileLocations.Document"/>
        /// </summary>
        public String Text;

        /// <summary>
        /// The version of a document, incremented by every change (1 is the first version)
        /// </summary>
        public int Version = 1;

        /// <summary>
        /// The earlier versions of a document, the latest last (at most <see cref="AiFileStoreLimits.DocumentVersions"/>)
        /// </summary>
        public List<AiDocumentDelta> History;

        /// <summary>
        /// The application's type of a document (its checks and its change notifications), null for none
        /// </summary>
        public AiDocumentType Type;

        /// <summary>
        /// The disc path of a <see cref="AiFileLocations.Disc"/> file or <see cref="AiFileLocations.Folder"/>
        /// </summary>
        public String DiscPath;

        /// <summary>
        /// The bytes used in memory (content, and history of a document)
        /// </summary>
        public long MemoryBytes;

        /// <summary>
        /// The bytes used on disc (a file, all files of a folder, or the disc copy of a memory file)
        /// </summary>
        public long DiscBytes;

        /// <summary>
        /// The size of the content in bytes (a folder: of all of its files)
        /// </summary>
        public long Size;

        /// <summary>
        /// A disc copy of a memory file (see <see cref="IAiFileStore.GetLocalPath(string)"/>), null if none
        /// </summary>
        public String LocalCopy;

        /// <summary>
        /// The version of the content that <see cref="LocalCopy"/> has
        /// </summary>
        public int LocalCopyVersion;

        /// <summary>
        /// The bytes of <see cref="LocalCopy"/>
        /// </summary>
        public long LocalCopyBytes;

        /// <summary>
        /// The http handler of a memory file or document, made for <see cref="HandlerVersion"/>
        /// </summary>
        public IHttpRequestHandler Handler;

        /// <summary>
        /// The version of the content that <see cref="Handler"/> serves
        /// </summary>
        public int HandlerVersion;

        /// <summary>
        /// True when it's removed from the store
        /// </summary>
        public bool Removed;

        /// <summary>
        /// Lock for changes of the content
        /// </summary>
        public readonly Object Lock = new Object();

        /// <summary>
        /// Mark the entry as used now
        /// </summary>
        public void Touch()
            => Interlocked.Exchange(ref LastUsedTicks, DateTime.UtcNow.Ticks);

        /// <summary>
        /// The bytes of the content (a document as UTF-8), null for a disc file or a folder
        /// </summary>
        /// <returns>The bytes</returns>
        public Byte[] GetMemoryBytes()
        {
            lock (Lock)
            {
                if (Location == AiFileLocations.Memory)
                    return Data;
                if (Location == AiFileLocations.Document)
                    return Encoding.UTF8.GetBytes(Text);
            }
            return null;
        }
    }
}
