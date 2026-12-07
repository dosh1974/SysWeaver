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
                    PassKeyProof = r.PassKeyProof == null ? null : Masked,
                }
                : obj;

        /// <summary>
        /// RemovePassword: without the proof of the current password (or the passkey proof)
        /// </summary>
        static Object AuditInputFilter_Authenticated(long id, Object obj)
            => obj is AutheticatedRequest r
                ? new AutheticatedRequest
                {
                    ClientProof = r.ClientProof == null ? null : Masked,
                    OneTimePad = r.OneTimePad == null ? null : Masked,
                    ClientNonce = r.ClientNonce,
                    PassKeyProof = r.PassKeyProof == null ? null : Masked,
                }
                : obj;

        /// <summary>
        /// SendAddEmailRequest / SendChangeEmailRequest: the last characters of the new address (it is a protected value), without the proofs
        /// </summary>
        static Object AuditInputFilter_SetEmail(long id, Object obj)
            => obj is SetEmailRequest r
                ? new SetEmailRequest
                {
                    Email = r.Email.SecureStart(4),
                    ClientProof = r.ClientProof == null ? null : Masked,
                    OneTimePad = r.OneTimePad == null ? null : Masked,
                    ClientNonce = r.ClientNonce,
                    PassKeyProof = r.PassKeyProof == null ? null : Masked,
                }
                : obj;

        /// <summary>
        /// SendAddPhoneRequest / SendChangePhoneRequest: the last digits of the new number (it is a protected value), without the proofs
        /// </summary>
        static Object AuditInputFilter_SetPhone(long id, Object obj)
            => obj is SetPhoneRequest r
                ? new SetPhoneRequest
                {
                    Phone = r.Phone.SecureStart(4),
                    ClientProof = r.ClientProof == null ? null : Masked,
                    OneTimePad = r.OneTimePad == null ? null : Masked,
                    ClientNonce = r.ClientNonce,
                    PassKeyProof = r.PassKeyProof == null ? null : Masked,
                }
                : obj;
    }
}
