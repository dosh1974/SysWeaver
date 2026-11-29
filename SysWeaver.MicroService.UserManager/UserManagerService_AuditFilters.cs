using System;

namespace SysWeaver.MicroService
{
    /// <summary>
    /// The audit input filters of the user manager apis that take secrets ([WebApiAuditFilterParams]): the audit store keeps the inputs of audited
    /// calls (also refused ones), and an action token (password reset, invitation, e-mail change, undo, delete) or a password hash must not be
    /// readable there. Before 2026-11-28 they were stored as sent.
    /// </summary>
    public sealed partial class UserManagerService
    {
        const String Masked = "***";

        /// <summary>
        /// An action token: only its last characters (enough to tell calls with the same token apart), like the one time token sign in
        /// </summary>
        static Object AuditInputFilter_Token(long id, Object obj)
            => (obj as String).SecureStart(8);

        /// <summary>
        /// AddUser / ResetPassword: the token (last characters) without the password hashes
        /// </summary>
        static Object AuditInputFilter_AddUser(long id, Object obj)
            => obj is AddUserRequest r
                ? new AddUserRequest
                {
                    Token = r.Token.SecureStart(8),
                    NewHash = r.NewHash == null ? null : Masked,
                    CurrentHash = r.CurrentHash == null ? null : Masked,
                }
                : obj;

        /// <summary>
        /// SetPassword: without the new password hash and the proof of the current password
        /// </summary>
        static Object AuditInputFilter_SetPassword(long id, Object obj)
            => obj is SetPasswordRequest r
                ? new SetPasswordRequest
                {
                    NewHash = r.NewHash == null ? null : Masked,
                    ClientProof = r.ClientProof == null ? null : Masked,
                    OneTimePad = r.OneTimePad == null ? null : Masked,
                    ClientNonce = r.ClientNonce,
                }
                : obj;
    }
}
