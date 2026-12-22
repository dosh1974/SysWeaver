using System;
using SysWeaver.Data;

namespace SysWeaver.AI
{
    /// <summary>
    /// A document to create (CreateDocument)
    /// </summary>
    public sealed class AiCreateDocument
    {
        /// <summary>The file name with its extension, ex: "logo.svg", "data.json", "page.html" (a unique suffix is added if it's taken)</summary>
        public String Name;

        /// <summary>The text of the document (may be empty)</summary>
        public String Text;

        /// <summary>True to check the text first (when there is a validator for the extension): nothing is created if it has errors</summary>
        [AiOptional]
        public bool Validate = true;
    }

    /// <summary>
    /// One change of a document (UpdateDocument). Either Find (with Replace) or FromLine (with LineCount and Text).
    /// </summary>
    public sealed class AiDocumentEdit
    {
        /// <summary>The text to replace, it must occur exactly once unless All is true (as it is, else white space and line breaks may differ). Leave it out for a line edit.</summary>
        [AiOptional]
        public String Find;

        /// <summary>The text that replaces Find (empty deletes it)</summary>
        [AiOptional]
        public String Replace;

        /// <summary>True to replace every occurrence of Find</summary>
        [AiOptional]
        public bool All;

        /// <summary>A line edit: the first line to replace (1 is the first line, the line count + 1 appends)</summary>
        [AiOptional]
        public int FromLine;

        /// <summary>A line edit: the number of lines to replace (0 inserts before FromLine)</summary>
        [AiOptional]
        public int LineCount;

        /// <summary>A line edit: the lines to put there (empty deletes the lines)</summary>
        [AiOptional]
        public String Text;

        /// <summary>The url of a document whose text to put in, instead of writing it out as Replace or Text (a json document goes in compact, without comments: ready as a json value)</summary>
        [AiOptional]
        public String TextOf;
    }

    /// <summary>
    /// Changes of a document (UpdateDocument)
    /// </summary>
    public sealed class AiUpdateDocument
    {
        /// <summary>The url of the document</summary>
        public String Url;

        /// <summary>The changes, applied in order (line numbers count the text as the changes before left it), all or none are applied</summary>
        public AiDocumentEdit[] Edits;

        /// <summary>True to check the result (when there is a validator for the extension): nothing is changed if it has errors</summary>
        [AiOptional]
        public bool Validate = true;

        /// <summary>True to answer the changed lines (Changed), only to check an edit you are unsure of: the answer always has their range (ChangedLines)</summary>
        [AiOptional]
        public bool GetChanges;
    }

    /// <summary>
    /// A text file to open as a document (OpenDocument)
    /// </summary>
    public sealed class AiOpenDocument
    {
        /// <summary>The url of the text file (a file of the user, of a message, of a tool)</summary>
        public String Url;

        /// <summary>The file name of the document with its extension, null for the name of the file (a unique suffix is added if it's taken)</summary>
        [AiOptional]
        public String Name;
    }

    /// <summary>
    /// A copy of a document to make (CopyDocument)
    /// </summary>
    public sealed class AiCopyDocument
    {
        /// <summary>The url of the document to copy</summary>
        public String Url;

        /// <summary>The file name of the copy with its extension, null for the name of the document (a unique suffix is added if it's taken)</summary>
        [AiOptional]
        public String Name;
    }

    /// <summary>
    /// What to read of a document (GetDocument)
    /// </summary>
    public sealed class AiGetDocument
    {
        /// <summary>The url of the document</summary>
        public String Url;

        /// <summary>The first line to read (1 is the first line)</summary>
        [AiOptional]
        public int FromLine = 1;

        /// <summary>The number of lines to read, 0 for the rest of the document</summary>
        [AiOptional]
        public int LineCount;

        /// <summary>True to put the line number and a tab in front of each line (they aren't part of the text)</summary>
        [AiOptional]
        public bool LineNumbers = true;

        /// <summary>An earlier version to read, 0 for the current one</summary>
        [AiOptional]
        public int Version;
    }

    /// <summary>
    /// The version of a document to go back to (RevertDocument)
    /// </summary>
    public sealed class AiRevertDocument
    {
        /// <summary>The url of the document</summary>
        public String Url;

        /// <summary>The version to go back to (UpdateDocument answers the version of each change)</summary>
        public int Version;
    }

    /// <summary>
    /// A document after a change (CreateDocument, UpdateDocument, BeautifyDocument, RevertDocument)
    /// </summary>
    public sealed class AiDocumentResult
    {
        /// <summary>The url of the document</summary>
        public String Url;

        /// <summary>True if the change was made, false if it was refused (see Problems)</summary>
        public bool Applied;

        /// <summary>The version of the document (incremented by every change)</summary>
        public int Version;

        /// <summary>The number of lines</summary>
        public int Lines;

        /// <summary>The size in bytes (UTF-8)</summary>
        public long Bytes;

        /// <summary>False if there is no validator for the file type (the text wasn't checked)</summary>
        public bool Checked;

        /// <summary>The problems that the validators found (errors refuse a change), null if none</summary>
        public String[] Problems;

        /// <summary>The range of the changed lines (ex: "12-15", "12"), null if nothing changed</summary>
        public String ChangedLines;

        /// <summary>The changed lines with their numbers and a few lines around them (asked for with GetChanges), null if not asked for or nothing changed</summary>
        public String Changed;

        /// <summary>Something to know about the result, null if nothing</summary>
        public String Notice;
    }

    /// <summary>
    /// The text of a document (GetDocument)
    /// </summary>
    public sealed class AiDocumentText
    {
        /// <summary>The url of the document</summary>
        public String Url;

        /// <summary>The version that was read</summary>
        public int Version;

        /// <summary>The number of lines of the document</summary>
        public int Lines;

        /// <summary>The first line that was read</summary>
        public int FromLine;

        /// <summary>The number of lines that were read</summary>
        public int LineCount;

        /// <summary>The text (with line numbers if they were asked for)</summary>
        public String Text;

        /// <summary>Something to know about the result (ex: the text was cut), null if nothing</summary>
        public String Notice;
    }

    /// <summary>
    /// What to delete from the file store (DeleteFiles)
    /// </summary>
    public sealed class AiDeleteFiles
    {
        /// <summary>The urls of the files (or folders) to delete</summary>
        [AiOptional]
        public String[] Urls;

        /// <summary>A wild card pattern of names to delete, * any text, ? one char, case is ignored, ex: "draft_*.png"</summary>
        [AiOptional]
        public String Pattern;
    }

    /// <summary>
    /// What DeleteFiles deleted
    /// </summary>
    public sealed class AiDeleteFilesResult
    {
        /// <summary>The urls of the deleted files</summary>
        public String[] Deleted;

        /// <summary>The urls that weren't found (already deleted, or not files of the store)</summary>
        public String[] NotFound;

        /// <summary>The files that are in use and weren't deleted, with the reason, null if none</summary>
        public String[] Kept;
    }

    /// <summary>
    /// A file to save to the user's storage (SaveFile)
    /// </summary>
    public sealed class AiSaveFile
    {
        /// <summary>The url of the file</summary>
        public String Url;

        /// <summary>The name to save it as, empty for its own name</summary>
        [AiOptional]
        public String Name;
    }

    /// <summary>
    /// A file of the temporary file store of a chat (ListFiles)
    /// </summary>
    public sealed class AiStoredFileInfo
    {
        /// <summary>The url of the file</summary>
        [TableDataUrl("{0}", "{0}")]
        public String Url;

        /// <summary>The name (a file of a folder: "folder/path")</summary>
        public String Name;

        /// <summary>Where it's kept: Document (editable text), Memory, Disc or Folder</summary>
        public AiFileLocations Location;

        /// <summary>The mime type</summary>
        public String Mime;

        /// <summary>The size</summary>
        [TableDataByteSize]
        public long Size;

        /// <summary>The version of a document (1 for other files)</summary>
        public int Version;

        /// <summary>What made it</summary>
        public String CreatedBy;

        /// <summary>When it was added</summary>
        public DateTime Created;

        /// <summary>When it was last changed</summary>
        public DateTime Modified;

        /// <summary>True for an intermediate file that may be removed first when the store is full</summary>
        public bool Temporary;
    }

    /// <summary>
    /// A file of a list for the model (ListFiles): what it needs to use it
    /// </summary>
    public sealed class AiListedFile
    {
        /// <summary>The url</summary>
        public String Url;

        /// <summary>The size in bytes</summary>
        public long Size;

        /// <summary>The version of a document, left out for 1</summary>
        [AiOptional]
        public int? Version;

        /// <summary>What made it</summary>
        public String CreatedBy;
    }

    /// <summary>
    /// The answer of ListFiles
    /// </summary>
    public sealed class AiListedFiles
    {
        /// <summary>The files</summary>
        public AiListedFile[] Files;

        /// <summary>How many there are when not all are listed</summary>
        [AiOptional]
        public String Notice;
    }

    /// <summary>
    /// A file to convert to another format (ConvertDocument)
    /// </summary>
    public sealed class AiConvertDocument
    {
        /// <summary>The url of the document or file to convert</summary>
        public String Url;

        /// <summary>The extension of the format to convert to, ex: "png", "html"</summary>
        public String To;

        /// <summary>The converter's options as json, ex: {"width":512,"height":512} for images, null for the defaults</summary>
        [AiOptional]
        public String Options;

        /// <summary>The file name of the result (its extension is set to the format), null for the name of the source</summary>
        [AiOptional]
        public String Name;
    }

    /// <summary>
    /// A converted file (ConvertDocument)
    /// </summary>
    public sealed class AiConvertResult
    {
        /// <summary>The url of the new file</summary>
        public String Url;

        /// <summary>The size of the new file in bytes</summary>
        public long Bytes;

        /// <summary>The note of the conversion, null if none</summary>
        public String Notice;
    }
}
