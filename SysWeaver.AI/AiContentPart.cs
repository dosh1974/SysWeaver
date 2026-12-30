using System;

namespace SysWeaver.AI
{
    /// <summary>
    /// The kind of content of an <see cref="AiContentPart"/>
    /// </summary>
    public enum AiContentPartKinds
    {
        /// <summary>
        /// Some text
        /// </summary>
        Text,
        /// <summary>
        /// An image (bytes or an uri)
        /// </summary>
        Image,
        /// <summary>
        /// A file (bytes or an uri)
        /// </summary>
        File,
    }

    /// <summary>
    /// An API agnostic message content part (typically used for attachments)
    /// </summary>
    public sealed class AiContentPart
    {
        /// <inheritdoc />
        public override string ToString() => String.Concat(Kind, ": ", Text ?? Filename ?? Uri?.ToString() ?? MimeType);

        /// <summary>
        /// The kind of content
        /// </summary>
        public AiContentPartKinds Kind { get; init; }

        /// <summary>
        /// The text (for text parts)
        /// </summary>
        public String Text { get; init; }

        /// <summary>
        /// The binary data (for image and file parts), null if an uri is used
        /// </summary>
        public BinaryData Data { get; init; }

        /// <summary>
        /// The mime type of the data (for image and file parts)
        /// </summary>
        public String MimeType { get; init; }

        /// <summary>
        /// An uri to the data (for image and file parts), null if the data is supplied
        /// </summary>
        public Uri Uri { get; init; }

        /// <summary>
        /// An optional filename (for file parts)
        /// </summary>
        public String Filename { get; init; }

        /// <summary>
        /// For images, true to request high detail processing (if supported by the API)
        /// </summary>
        public bool HighDetail { get; init; } = true;

        /// <summary>
        /// For videos, how many frames of each second the model looks at (if supported by the API), 0 for the API's default (Gemini: 1, at most 24)
        /// </summary>
        public double VideoFps { get; init; }

        /// <summary>
        /// Create a text part
        /// </summary>
        /// <param name="text">The text</param>
        /// <returns>The part</returns>
        public static AiContentPart CreateTextPart(String text)
            => new AiContentPart { Kind = AiContentPartKinds.Text, Text = text };

        /// <summary>
        /// Create an image part from bytes
        /// </summary>
        /// <param name="data">The image data</param>
        /// <param name="mimeType">The mime type of the image</param>
        /// <param name="highDetail">True to request high detail processing (if supported by the API)</param>
        /// <returns>The part</returns>
        public static AiContentPart CreateImagePart(BinaryData data, String mimeType, bool highDetail = true)
            => new AiContentPart { Kind = AiContentPartKinds.Image, Data = data, MimeType = mimeType, HighDetail = highDetail };

        /// <summary>
        /// Create an image part from an uri
        /// </summary>
        /// <param name="uri">The uri of the image</param>
        /// <param name="highDetail">True to request high detail processing (if supported by the API)</param>
        /// <returns>The part</returns>
        public static AiContentPart CreateImagePart(Uri uri, bool highDetail = true)
            => new AiContentPart { Kind = AiContentPartKinds.Image, Uri = uri, HighDetail = highDetail };

        /// <summary>
        /// Create a file part from bytes
        /// </summary>
        /// <param name="data">The file data</param>
        /// <param name="mimeType">The mime type of the file</param>
        /// <param name="filename">The name of the file</param>
        /// <returns>The part</returns>
        public static AiContentPart CreateFilePart(BinaryData data, String mimeType, String filename)
            => new AiContentPart { Kind = AiContentPartKinds.File, Data = data, MimeType = mimeType, Filename = filename };

        /// <summary>
        /// Create a video part from bytes
        /// </summary>
        /// <param name="data">The video data</param>
        /// <param name="mimeType">The mime type of the video, ex: "video/mp4"</param>
        /// <param name="filename">The name of the file</param>
        /// <param name="fps">How many frames of each second the model looks at (if supported by the API), 0 for the API's default. More see fast movements better and cost more</param>
        /// <returns>The part</returns>
        public static AiContentPart CreateVideoPart(BinaryData data, String mimeType, String filename, double fps = 0)
            => new AiContentPart { Kind = AiContentPartKinds.File, Data = data, MimeType = mimeType, Filename = filename, VideoFps = fps };

        /// <summary>
        /// Create a file part from an uri
        /// </summary>
        /// <param name="uri">The uri of the file</param>
        /// <param name="mimeType">The mime type of the file, if known</param>
        /// <returns>The part</returns>
        public static AiContentPart CreateFilePart(Uri uri, String mimeType = null)
            => new AiContentPart { Kind = AiContentPartKinds.File, Uri = uri, MimeType = mimeType };
    }

}
