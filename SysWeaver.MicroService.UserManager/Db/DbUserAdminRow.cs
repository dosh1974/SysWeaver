using System;
using SysWeaver.Auth;
using SysWeaver.Data;
using SysWeaver.Db;

namespace SysWeaver.MicroService.Db
{
    /// <summary>
    /// A row of the users table of the Users page (<see cref="UserManagerService.UserAdminTable"/>): the user (the same table and columns as
    /// <see cref="DbUser"/>, read only; built in memory from the decrypted <see cref="DbUser"/> rows, never read from the database), the user's phone number
    /// (decrypted from <see cref="DbPhoneNumber"/>) and its row actions.
    /// The plain users table (<see cref="UserManagerService.UserDataTable"/>) stays <see cref="DbUser"/>, without the actions, as before.
    /// </summary>
    /// <remarks>
    /// Not a table of its own: the users table belongs to <see cref="DbUser"/>. Never read from the database (built in memory), so it has no [DbTable]
    /// (nothing can create or alter a table from this type). If it is ever read: through the view Db.Table&lt;DbUser&gt;().As&lt;DbUserAdminRow&gt;().
    /// </remarks>
    //  MIGRATION: was [Alias("Users")] (a second type on the users table); only used in memory, no [DbTable] so it is never bound / ensured as a table
    public sealed class DbUserAdminRow
    {
        /// <summary>
        /// Unqiue user id
        /// </summary>
        [DbKey]
        [DbAutoIncrement]
        public long Id { get; set; }

        /// <summary>
        /// When the user was created
        /// </summary>
        [DbIndex]
        [DbPrecision(0)]   // MIGRATION: the legacy column type of the old DbSimpleStack (no DDL needed on existing tables, new tables get the same type)
        public DateTime Created { get; set; }

        /// <summary>
        /// Icon, this only works if the UserManasger instance is the default "UM"
        /// </summary>
        [DbIgnore]
        [TableDataUserIcon]
        public String Icon => UserManagerService.MakeGuid(Id, "UM").ToHex();

        /// <summary>
        /// The user name (decrypted)
        /// </summary>
        [DbIgnore]
        public string UserName { get; set; }

        /// <summary>
        /// The domain that the user belongs to (the meaning may be application specific)
        /// </summary>
        [DbIndex]
        [DbLength(AuhorizationLimits.MaxDomainName)]
        public string Domain { get; set; }

        /// <summary>
        /// The language preference for the user
        /// </summary>
        [DbIndex]
        [DbText(DbTextOptions.Ascii)]
        [DbLength(8)]
        [TableDataIsoLanguage]
        public string Language { get; set; }

        /// <summary>
        /// Nick name (decrypted)
        /// </summary>
        [DbIgnore]
        public string NickName { get; set; }

        /// <summary>
        /// The phone number of the user (decrypted, normalized: "+46 701234567"), null if none
        /// </summary>
        [DbIgnore]
        [TableDataPhone]
        public string Phone { get; set; }

        /// <summary>
        /// See <see cref="DbUser.Rnd"/> (not shown)
        /// </summary>
        [TableDataIgnore]
        [DbBinary]   // stored with a DbBinaryHeader (zstd when smaller); values without one (other code) get it on the first ensure
        [DbLength(16777215)]   // MIGRATION: the legacy column type of the old DbSimpleStack (no DDL needed on existing tables, new tables get the same type)
        public byte[] Rnd { get; set; }

        /// <summary>
        /// See <see cref="DbUser.NameKey"/> (not shown)
        /// </summary>
        [TableDataIgnore]
        public string NameKey { get; set; }

        /// <summary>
        /// See <see cref="DbUser.NameEnc"/> (not shown)
        /// </summary>
        [TableDataIgnore]
        [DbBinary]   // stored with a DbBinaryHeader (zstd when smaller); values without one (other code) get it on the first ensure
        [DbLength(16777215)]   // MIGRATION: the legacy column type of the old DbSimpleStack (no DDL needed on existing tables, new tables get the same type)
        public byte[] NameEnc { get; set; }

        /// <summary>
        /// See <see cref="DbUser.NickEnc"/> (not shown)
        /// </summary>
        [TableDataIgnore]
        [DbBinary]   // stored with a DbBinaryHeader (zstd when smaller); values without one (other code) get it on the first ensure
        [DbLength(16777215)]   // MIGRATION: the legacy column type of the old DbSimpleStack (no DDL needed on existing tables, new tables get the same type)
        public byte[] NickEnc { get; set; }

        /// <summary>
        /// Actions on the user
        /// </summary>
        /// <remarks>The row actions of the users table, not stored. The value is "rowToken,userName,reset,unlock,disable,enable" ({0}, {2} and the visibility
        /// flags {3} to {6} in the action formats); the row token can't be guessed, so a plain link or GET request can't use an action.
        /// <see cref="UserManagerService.UserAdminTable"/> blanks it (no action) for users that may not manage users, and sets the flags by the state of each user:
        /// Force password reset only when it can be done (a password, no reset pending, and a way back in: an address or a passkey), Undo forced reset
        /// when one is pending, Disable / Enable by state. Without the table's flags (this default) only Force password reset is shown.
        /// Each action has a done text (the 7th part, <see cref="TableDataActionsFullAttribute"/>): the web table shows it as the row's result and
        /// announces it, ex: "ann@example.com can sign in again." instead of the generic "Enable (ann@example.com): done" (Admin N8). They are the
        /// sentences of the matching admin APIs (<see cref="AdminUserResult.Text"/>), plain like the other parts of the action formats.
        /// None of the four is final (<see cref="TableDataActionFlags.None"/>, declared, G47 / N53): the user stays, so after each action the row is re-read and
        /// offers the actions of its new state (ex: Undo forced reset right after Force password reset). The tool tips' words ("…their open sessions end")
        /// never decide that.</remarks>
        [DbIgnore]
        [TableDataActionsFull(new[] { TableDataActionFlags.None, TableDataActionFlags.None, TableDataActionFlags.None, TableDataActionFlags.None },
            "Force password reset",
            "Make the user choose a new password at the next sign in: the current password stops working and their open sessions end",
            "../Api/auth/RowForcePasswordReset?\"{0}\"",
            "../icons/user_password.svg",
            "Force a password reset for {2}?\nThey must choose a new password at the next sign in: the current password stops working and their open sessions end. Passkeys keep working.",
            "{3}",
            "{2} must choose a new password at the next sign in. Their open sessions ended.",

            "Undo forced reset",
            "The user's current password works again (ex: a user who can't get the link to choose a new password)",
            "../Api/auth/RowUnlockUser?\"{0}\"",
            "../icons/unlock.svg",
            "Undo the forced password reset of {2}?\nTheir current password works again.",
            "{4}",
            "{2} can sign in with the current password again.",

            "Disable",
            "The user can't sign in in any way until the account is enabled again, nothing is deleted",
            "../Api/auth/RowDisableUser?\"{0}\"",
            "../icons/lock.svg",
            "Disable the account {2}?\nThey can't sign in in any way and their open sessions end, until the account is enabled again. Nothing is deleted.",
            "{5}",
            "{2} is disabled and can't sign in until the account is enabled again.",

            "Enable",
            "The user can sign in again",
            "../Api/auth/RowEnableUser?\"{0}\"",
            "../icons/user_check.svg",
            "Enable the account {2}?\nThey can sign in again.",
            "{6}",
            "{2} can sign in again."
            )]
        [TableDataOrder(100)]
        public String Actions => String.Concat(UserManagerService.UserRowToken(Id), ",", (UserName ?? "").Replace(',', ' '), ",1,0,0,0");
    }

}
