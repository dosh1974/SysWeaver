using System;
using SysWeaver.Auth;
using SysWeaver.Db.MySql;


namespace SysWeaver.MicroService
{

    /// <summary>
    /// Parameters for the <see cref="UserManagerService"/>
    /// </summary>
    public class UserManagerParams : MySqlDbParams
    {

        /// <summary>
        /// Create the parameters, the database schema defaults to "UserManager"
        /// </summary>
        public UserManagerParams()
        {
            Schema = "UserManager";
        }

        /// <summary>
        /// The requirements for passwords.
        /// If null, the default <see cref="Auth.PasswordPolicy"/> is used.
        /// </summary>
        public PasswordPolicy PasswordPolicy;

        /// <summary>
        /// The folder where localized messages resides.
        /// Can use a "*" to define a subfolder pattern, ex: "C:\locale\*\UserManager".
        /// </summary>
        public string LocalizedMessages;

        /// <summary>
        /// If true, users can't sign in using this user manager.
        /// Defaults to false.
        /// </summary>
        public bool DisableLogin;

        /// <summary>
        /// The system to use for text messages, if it's an existing filename, the system is read from the first line of text
        /// </summary>
        public String System;

        /// <summary>
        /// If true nick name may be changed
        /// </summary>
        public bool CanSetNickName = true;

        /// <summary>
        /// [3, 16] Number of digits to use in short codes (values outside the range are clamped).
        /// Defaults to 6.
        /// </summary>
        public int ShortCodeDigits = 6;

        /// <summary>
        /// [1, 720] How many hours the undo link of the notice to the old e-mail address works after an e-mail address change (values outside the range are clamped).
        /// A trade off: the owner of a taken account must notice the change in time, but whoever controls the old mailbox later (a recycled address, a former employer)
        /// can take the account back with the link while it works. The owner can end the links sooner (KeepEmailChange) from a device the account used long before the
        /// change (see <see cref="KeepEmailDeviceDays"/>), or by signing in with a passkey that existed before the change (passkeys are optional).
        /// Defaults to 72 (3 days). The default notice (srcData/ChangedEmailMail.html) says "3 days": a deployment that changes this also changes the text of its template.
        /// </summary>
        public int UndoEmailHours = 72;

        /// <summary>
        /// [0, 365] The owner may end the undo links of an e-mail address change ("Keep the change", KeepEmailChange) without a passkey, from a device (the device
        /// cookie, remembered by the recent devices of the auth manager) whose first sign in to the account was at least this many days before the change: whoever
        /// only knows the password (and changed the address) signs in from a new device, and would have to keep the account this long, unnoticed, before the change.
        /// 0 turns it off (then only a passkey that existed before the change ends the links). Defaults to 14.
        /// </summary>
        public int KeepEmailDeviceDays = 14;

        /// <summary>
        /// The wrong short code tries allowed per account, from all browsers together (every limit must allow a try; a right code is never counted).
        /// The codes without an account (sign up and invitation codes) count the same way per e-mail address or phone number.
        /// Kept in memory only (a restart forgets them). Null or empty for no limit per account (each code still allows 10 tries).
        /// Default: 3 per 5 minutes and 50 per day
        /// </summary>
        public RateLimiterParams[] CodeTriesPerUser =
        [
            new RateLimiterParams { Count = 3, Duration = 5 * 60 },
            new RateLimiterParams { Count = 50, Duration = 24 * 60 * 60 },
        ];

        /// <summary>
        /// The sign up messages sent per e-mail address or phone number, from all browsers together (every limit must allow a message). Above them a sign up answers
        /// the same, but nothing is sent (no account enumeration). Limits how often someone can mail an address through the sign up page, and how many sign up
        /// codes one address gets. The wrong tries of sign up and invitation codes also count per address with <see cref="CodeTriesPerUser"/>.
        /// Kept in memory only. Null or empty for no limit per address.
        /// Default: 3 per hour and 10 per day
        /// </summary>
        public RateLimiterParams[] SignUpsPerTarget =
        [
            new RateLimiterParams { Count = 3, Duration = 60 * 60 },
            new RateLimiterParams { Count = 10, Duration = 24 * 60 * 60 },
        ];

        /// <summary>
        /// The string that binds the stored password verifiers to this application (part of the PBKDF2 input, see <see cref="SysWeaver.Auth.ScramInfo"/>).
        /// null (the default) uses the entry assembly name. Applications that share a user database must use the same value.
        /// Changing it makes all stored passwords invalid (users must reset their passwords).
        /// </summary>
        public String PasswordHashString;

        /// <summary>
        /// The PBKDF2 iteration count of new password verifiers, 0 or less uses <see cref="SysWeaver.Auth.ScramTools.DefaultIterations"/>.
        /// Existing verifiers keep their iteration count (until the password is changed).
        /// </summary>
        public int ScramIterations;

        /// <summary>
        /// MOVED: use <see cref="AppInfoParams.DataProtectionSecret"/> (now the name of a random secret, not the secret) or <see cref="AppInfoParams.DataProtectionSecretFile"/>.
        /// The service refuses to start if this is set.
        /// The user names, nick names, e-mail addresses and phone numbers in the database are protected by <see cref="SysWeaver.Security.DataProtection.GetConfigured"/>.
        /// </summary>
        [Obsolete("Moved to AppInfoParams.DataProtectionSecret / AppInfoParams.DataProtectionSecretFile")]
        public String DataProtectionSecret;

        /// <summary>
        /// MOVED: use <see cref="AppInfoParams.DataProtectionSecretFile"/>.
        /// The service refuses to start if this is set.
        /// </summary>
        [Obsolete("Moved to AppInfoParams.DataProtectionSecretFile")]
        public String DataProtectionSecretFile;


        /// <summary>
        /// The prefered order of communication with a user, comma separated: the first one that sends the message is used (one that fails or
        /// can't be used tries the next).
        /// Corresponding coms service must be available and the user must have the corresponding info (email or phone number) for an communication attempt to be made.
        /// If null or empty, the messages are sent to all communication channels.
        /// Valid strings:
        /// - Email
        /// - WhatsApp
        /// - Sms
        /// A name followed by + (ex: "WhatsApp+") uses that coms only if it is cheap now (onlyIfCheap, ex: a WhatsApp reply inside an open
        /// customer service window, which is free); the same coms may come again later without + as a paid fallback.
        /// Ex: "WhatsApp+, Email, WhatsApp, Sms": a free WhatsApp reply, else e-mail, else a WhatsApp (template) message, else SMS.
        /// </summary>
        public String ComsOrder = "Email, WhatsApp, Sms";

        /// <summary>
        /// Optionally specify a specific email coms instance (a coms instance with a matching name must exist).
        /// </summary>
        public String EmailInstance;

        /// <summary>
        /// Optionally specify a specific whats app coms instance (a coms instance with a matching name must exist).
        /// </summary>
        public String WhatsAppInstance;

        /// <summary>
        /// Optionally specify a specific text coms instance (a coms instance with a matching name must exist).
        /// </summary>
        public String SmsInstance;


    }


}
