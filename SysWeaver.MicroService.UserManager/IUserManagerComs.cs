using System;
using System.Collections.Generic;
using System.Threading.Tasks;


namespace SysWeaver.MicroService
{

    /// <summary>
    /// A way for the user manager to communicate with users (ex: e-mail or text messages)
    /// </summary>
    public interface IUserManagerComs
    {
        /// <summary>
        /// True if users can sign up using this method
        /// </summary>
        bool AllowSignUp { get; }

        /// <summary>
        /// The name of the method (ex: "Email")
        /// </summary>
        String Name { get; }

        /// <summary>
        /// Send one of the standard user manager messages
        /// </summary>
        /// <param name="ops">The message to send</param>
        /// <param name="messages">Localized messages to use, null to use the built in (or configured) messages</param>
        /// <param name="target">The address (ex: e-mail address or phone number) to send it to</param>
        /// <param name="vars">The variables to replace in the message</param>
        /// <param name="system">The name of the system that sends the message</param>
        /// <param name="onlyIfCheap">True to send it only if it is cheap now (ex: a WhatsApp reply inside an open customer service window), see <see cref="OutgoingTextMessage.OnlyIfCheap"/></param>
        /// <returns>The kind of channel that delivered it to the provider (<see cref="UserManagerComKinds"/>: "Email", "Text" or "WhatsApp"),
        /// null if it was not sent (refused by the provider, not cheap, not on the channel etc). Errors (configuration, connection) throw.</returns>
        Task<String> Send(UserManagerComOps ops, ManagedLanguageMessages messages, String target, Dictionary<String, String> vars, String system, bool onlyIfCheap = false);

        /// <summary>
        /// Send a named message
        /// </summary>
        /// <param name="message">The name of the message</param>
        /// <param name="messages">Localized messages to look in first, can be null</param>
        /// <param name="target">The address (ex: e-mail address or phone number) to send it to</param>
        /// <param name="vars">The variables to replace in the message</param>
        /// <param name="system">The name of the system that sends the message</param>
        /// <param name="onlyIfCheap">True to send it only if it is cheap now, see <see cref="OutgoingTextMessage.OnlyIfCheap"/></param>
        /// <param name="fallbacks">Messages to look in (in order) if the message isn't found in <paramref name="messages"/></param>
        /// <returns>The kind of channel used (<see cref="UserManagerComKinds"/>), null if it was not sent. Errors throw.</returns>
        Task<String> Send(String message, ManagedLanguageMessages messages, String target, Dictionary<String, String> vars, String system, bool onlyIfCheap, params ManagedLanguageMessages[] fallbacks);

        /// <summary>
        /// Validate (and normalize) an address
        /// </summary>
        /// <param name="target">The address, replaced by the normalized form if it is valid</param>
        /// <returns>True if the address is valid for this method</returns>
        bool CleanAndValidate(ref String target);

    }

    /// <summary>
    /// The kinds of channel a user manager message was sent with. The user manager apis that send messages return the targets prefixed with the
    /// kind and a colon, ex: "Email:a@b.com", "Text:+46 70 1234567", "WhatsApp:+46 70 1234567".
    /// </summary>
    public static class UserManagerComKinds
    {
        /// <summary>
        /// An e-mail
        /// </summary>
        public const String Email = "Email";

        /// <summary>
        /// A text message (SMS, MMS, RCS)
        /// </summary>
        public const String Text = "Text";

        /// <summary>
        /// A WhatsApp message
        /// </summary>
        public const String WhatsApp = "WhatsApp";

        /// <summary>
        /// The kind of a text message result: "WhatsApp" for the WhatsApp channel, "Text" for SMS / MMS / RCS, the given default when the
        /// provider didn't say (or another channel)
        /// </summary>
        /// <param name="channel">The channel of the result</param>
        /// <param name="defaultKind">The kind to use when the channel is unknown</param>
        /// <returns>The kind</returns>
        public static String FromChannel(TextMessageChannels channel, String defaultKind)
        {
            if ((channel & TextMessageChannels.WhatsApp) != 0)
                return WhatsApp;
            if ((channel & (TextMessageChannels.Sms | TextMessageChannels.Mms | TextMessageChannels.Rcs)) != 0)
                return Text;
            return defaultKind;
        }

        /// <summary>
        /// A target prefixed with its kind, ex: "Email:a@b.com"
        /// </summary>
        /// <param name="kind">The kind</param>
        /// <param name="target">The target</param>
        /// <returns>The prefixed target</returns>
        public static String Prefix(String kind, String target)
            => String.Concat(kind, ":", target);
    }

    /// <summary>
    /// Base class for the parameters of a communication method
    /// </summary>
    public class ComsParams
    {
        /// <summary>
        /// Set to true if you allow users to sign up using this coms method
        /// </summary>
        public bool AllowSignUp = true;
    }


}
