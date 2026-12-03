using System;
using System.Text;
using SysWeaver.Auth;
using SysWeaver.Db;

namespace SysWeaver.Chat.MySql
{
    //  No [DbTable]: only used with the runtime room table names ("Room_" + room name, Database.Table<DbChatMessage>(name))
    class DbChatMessage
    {
        /// <summary>
        /// Unqiue user id
        /// </summary>
        [DbKey]
        [DbAutoIncrement]
        public long Id { get; set; }

        /// <summary>
        /// The user/entity who posted this message.
        /// </summary>
        [DbNotNull]
        [DbLength(AuhorizationLimits.MaxNickNameLength)]
        public String From { get; set; }

        /// <summary>
        /// Url to an image that represents the user/entity that posted this message
        /// </summary>
        [DbLength(AuhorizationLimits.MaxGuidLength + 64)]
        [DbText(DbTextOptions.Ascii)]
        public String FromImage { get; set; }

        /// <summary>
        /// The time when this message was created
        /// </summary>
        [DbIndex]
        [DbPrecision(0)]   // MIGRATION: the legacy column type of the old DbSimpleStack (no DDL needed on existing tables, new tables get the same type)
        public DateTime Time { get; set; }

        /// <summary>
        /// The text
        /// </summary>
        [DbLength(4096)]
        public String Text { get; set; }

        /// <summary>
        /// A link to an url with some data (typically images), can use have multiple data entries using semicolon as a separator
        /// </summary>
        [DbLength(2048)]
        public String Data { get; set; }

        /// <summary>
        /// The format of the supplied text
        /// </summary>
        [DbType(DbTypeKind.Int8)]   // MIGRATION: the legacy column type of the old DbSimpleStack (no DDL needed on existing tables, new tables get the same type)
        public Byte Format { get; set; }

        /// <summary>
        /// The language used in this message.
        /// A two letter ISO 639-1 language code or a three letter ISO 639-2 language code, optionally combined with a two letter ISO 3166-A2 country code using a hyphen.
        /// </summary>
        [DbNotNull]
        [DbLength(8)]
        [DbText(DbTextOptions.Ascii)]
        [DbDefaultValue("en")]
        public String Lang { get; set; }

        /// <summary>
        /// The guid of the signed in user who posted this message, null for an anonymous user, the server, or a message from before 2026-11-28
        /// (the column was added then: existing room tables get it when they are validated). Used to let users remove their own messages
        /// (<see cref="ChatSessionParams.RemoveOwn"/>); for older messages the guid is read from <see cref="FromImage"/> (the user image url holds it).
        /// </summary>
        [DbLength(AuhorizationLimits.MaxGuidLength)]
        [DbText(DbTextOptions.Ascii)]
        [DbIndex]
        public String UserGuid { get; set; }



    }


}
