using System;
using SysWeaver.MicroService;
using SysWeaver.Net;

namespace SysWeaver.AI
{
    /// <summary>
    /// A kind of document that an application keeps in step with the documents of a file store, ex: the scripts of a page that the AI edits with
    /// the document tools. Registered on a chat with <see cref="IAiChatSession.AddDocumentType"/>: a document that a tool of the chat (or of its
    /// agents) creates with a matching name gets the type, and keeps it for its life.
    /// </summary>
    public sealed class AiDocumentType
    {
        /// <summary>
        /// Checks the documents of the type (with the validators of the chat and of the service manager for the name, unless
        /// <see cref="ReplaceValidators"/>), null for none
        /// </summary>
        public IValidator Validator;

        /// <summary>
        /// True to check the documents of the type with <see cref="Validator"/> only
        /// </summary>
        public bool ReplaceValidators;

        /// <summary>
        /// Makes the text of a new document as it is kept (ex: reformatted), null to keep the text. If it throws the text is kept as it is (the
        /// validators report what is wrong).
        /// </summary>
        public Func<String, String> Prepare;

        /// <summary>
        /// Called after a tool created or changed a document of the type, or when the document is removed from the store. Not called for changes
        /// made with the store's own methods (<see cref="AiFileStore.SetText"/>). Returns a note for the AI that is added to the tool's answer
        /// (ex: what the change made), null for none. Called without any lock of the store held.
        /// </summary>
        public Func<AiDocumentChange, String> Changed;

        /// <summary>
        /// Tells why a document of the type (its store and url) can't be deleted by the AI (ex: "the page shows it"), null when it can. Null for none:
        /// every document can be deleted.
        /// </summary>
        public Func<AiFileStore, String, String> InUse;
    }

    /// <summary>
    /// What happened to a document (<see cref="AiDocumentChange.Kind"/>)
    /// </summary>
    public enum AiDocumentChanges
    {
        /// <summary>
        /// A tool created it (CreateDocument, CopyDocument)
        /// </summary>
        Created,
        /// <summary>
        /// A tool changed its text (UpdateDocument, RevertDocument, BeautifyDocument)
        /// </summary>
        Changed,
        /// <summary>
        /// It was removed from the store (deleted, or the store was cleared)
        /// </summary>
        Removed,
    }

    /// <summary>
    /// A change of a document of an <see cref="AiDocumentType"/>
    /// </summary>
    public sealed class AiDocumentChange
    {
        /// <inheritdoc />
        public override string ToString() => String.Concat(Kind.ToString(), " ", Url, " v", Version.ToString());

        /// <summary>
        /// What happened
        /// </summary>
        public AiDocumentChanges Kind;

        /// <summary>
        /// The url of the document
        /// </summary>
        public String Url;

        /// <summary>
        /// The file name of the document
        /// </summary>
        public String Name;

        /// <summary>
        /// The text after the change (the last text of a removed document)
        /// </summary>
        public String Text;

        /// <summary>
        /// The version after the change
        /// </summary>
        public int Version;

        /// <summary>
        /// The store of the document
        /// </summary>
        public AiFileStore Store;

        /// <summary>
        /// The request of the tool call that made the change, null for a removal
        /// </summary>
        public HttpServerRequest Request;
    }
}
