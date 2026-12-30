using System;
using System.Collections.Generic;
using System.Threading.Tasks;


namespace SysWeaver.MicroService
{
    /// <summary>
    /// Communicates with users using WhatsApp messages (through an <see cref="ITextMessageSender"/>)
    /// </summary>
    public sealed class WhatsAppComs : IUserManagerComs
    {
        /// <inheritdoc />
        public String Name => "WhatsApp";

        /// <inheritdoc />
        public bool AllowSignUp { get; init; }

        /// <summary>
        /// Create the WhatsApp communication method
        /// </summary>
        /// <param name="manager">The service manager, used to get the <see cref="ITextMessageSender"/></param>
        /// <param name="p">Parameters, null to use the defaults</param>
        public WhatsAppComs(ServiceManager manager, WhatsAppComsParams p)
        {
            p = p ?? new WhatsAppComsParams();
            AllowSignUp = p.AllowSignUp;
            TextSender = manager.Get<ITextMessageSender>(p.Instance);

            //  The defaults are the WhatsApp texts of srcData (*WhatsApp.md); the messages without one (the e-mail ones, header and footer)
            //  use the text message (SMS) texts. (A name that is no file / resource is used as the template text itself, so a wrong
            //  default name was sent as the message.)
            var m = Messages;
            m[(int)UserManagerComOps.Invite] = new (p.Invite ?? "data.InviteWhatsApp.md");
            m[(int)UserManagerComOps.SignUp] = new(p.SignUp ?? "data.SignUpWhatsApp.md");
            m[(int)UserManagerComOps.DeleteUser] = new(p.DeleteUser ?? "data.DeleteUserWhatsApp.md");
            m[(int)UserManagerComOps.ResetPassword] = new(p.ResetPassword ?? "data.ResetPasswordWhatsApp.md");
            m[(int)UserManagerComOps.AddPassword] = new(p.AddPassword ?? "data.AddPasswordWhatsApp.md");
            m[(int)UserManagerComOps.DeletePassword] = new(p.DeletePassword ?? "data.DeletePasswordWhatsApp.md");

            m[(int)UserManagerComOps.AddEmail] = new(p.AddEmail ?? "data.AddEmailText.txt");
            m[(int)UserManagerComOps.ChangeEmail] = new(p.ChangeEmail ?? "data.ChangeEmailText.txt");

            m[(int)UserManagerComOps.AddEmailNoCode] = new(p.AddEmailNoCode ?? "data.AddEmailNoCodeText.txt");
            m[(int)UserManagerComOps.ChangeEmailNoCode] = new(p.ChangeEmailNoCode ?? "data.ChangeEmailNoCodeText.txt");

            m[(int)UserManagerComOps.DeletedEmail] = new(p.DeletedEmail ?? "data.DeletedEmailText.txt");

            m[(int)UserManagerComOps.AddPhone] = new(p.AddWhatsApp ?? "data.AddPhoneWhatsApp.md");
            m[(int)UserManagerComOps.ChangePhone] = new(p.ChangeWhatsApp ?? "data.ChangePhoneWhatsApp.md");
            m[(int)UserManagerComOps.DeletedPhone] = new(p.DeletedWhatsApp ?? "data.DeletedPhoneWhatsApp.md");
            m[(int)UserManagerComOps.ForcedResetPassword] = new(p.ForcedResetPassword ?? "data.ForcedResetPasswordWhatsApp.md");
            m[(int)UserManagerComOps.AccountExists] = new(p.AccountExists ?? "data.AccountExistsWhatsApp.md");


            Footer = new(p.Footer ?? "data.FooterText.txt");
            Header = new(p.Header ?? "data.HeaderText.txt");

        }


        readonly ITextMessageSender TextSender;

        /// <summary>
        /// Send a text and tell how it went: a failed result (not on the channel, not cheap, refused etc) is not sent (null), the channel the
        /// provider used is the kind (a router may use another channel than this coms is named after)
        /// </summary>
        /// <param name="target">The phone number</param>
        /// <param name="body">The text</param>
        /// <param name="system">The system</param>
        /// <param name="onlyIfCheap">Only if it's cheap</param>
        /// <param name="onlyWhatsApp">True to never use another channel: the text is written for WhatsApp, and would be a long (expensive) SMS</param>
        async Task<String> SendText(String target, String body, String system, bool onlyIfCheap, bool onlyWhatsApp = false)
        {
            var m = new OutgoingTextMessage { PhoneNumber = target, Text = body, System = system, OnlyIfCheap = onlyIfCheap };
            if (onlyWhatsApp)
                m.Channels = TextMessageChannels.WhatsApp;
            var res = await TextSender.Send(m).ConfigureAwait(false);
            if ((res == null) || (res.Status == TextMessageStatuses.Failed))
                return null;
            return UserManagerComKinds.FromChannel(res.Channel, UserManagerComKinds.WhatsApp);
        }
        /// <inheritdoc />
        public bool CleanAndValidate(ref String target)
        {
            try
            {
                var ccs = PhonePrefix.GetValidatedPhoneNumber(out var name, out var isoCountry, out var prefix, out var number, target);
                target = String.Join(' ', prefix, number);
                return true;
            }
            catch
            {
            }
            return false;
        }


        /// <summary>
        /// True if a template is missing: none, or an optional template of a localized folder that has no file (an empty body).
        /// </summary>
        static bool IsMissing(ManagedWhatsAppMessage m)
            => (m == null) || String.IsNullOrEmpty(m.Body);

        /// <inheritdoc />
        public Task<String> Send(UserManagerComOps ops, ManagedLanguageMessages messages, String target, Dictionary<String, String> vars, String system, bool onlyIfCheap = false)
        {
            bool haveLang = messages != null;
            var m = haveLang ? messages.GetWhatsApp(ops.ToString()) : Messages[(int)ops];
            //  Localized message folders without the forced reset template use the reset template (as SmsComs)
            if (IsMissing(m) && haveLang && (ops == UserManagerComOps.ForcedResetPassword))
                m = messages.GetWhatsApp(nameof(UserManagerComOps.ResetPassword));
            //  Localized message folders without the account exists notice use the built in template
            //  (an optional template without a file is in the folder with an empty body)
            if (IsMissing(m) && haveLang && (ops == UserManagerComOps.AccountExists))
                m = Messages[(int)ops];
            if (m == null)
                throw new Exception("Undefined text message " + ops);
            PhonePrefix.GetValidatedPhoneNumber(out var name, out var isoCountry, out var pre, out var num, target);
            target = String.Join(' ', pre, num);
            var header = (haveLang ? messages.GetWhatsApp("Header") : Header)?.GetMessage(vars) ?? "";
            var footer = (haveLang ? messages.GetWhatsApp("Footer") : Footer)?.GetMessage(vars) ?? "";
            vars["[Header]"] = header;
            vars["[Footer]"] = footer;
            var body = m.GetMessage(vars);
            return SendText(target, body, system, onlyIfCheap);
        }

        /// <inheritdoc />
        public Task<String> Send(String message, ManagedLanguageMessages messages, String target, Dictionary<String, String> vars, String system, bool onlyIfCheap, params ManagedLanguageMessages[] fallbacks)
        {
            ManagedWhatsAppMessage get(String mm)
            {
                var m = messages?.GetWhatsApp(mm);
                if (m != null)
                    return m;
                foreach (var x in fallbacks)
                {
                    m = x.GetWhatsApp(mm);
                    if (m != null)
                        return m;
                }
                return null;
            }
            var m = get(message);
            if (m == null)
                throw new Exception("Undefined text message " + message);
            PhonePrefix.GetValidatedPhoneNumber(out var name, out var isoCountry, out var pre, out var num, target);
            target = String.Join(' ', pre, num);
            var header = (get("Header") ?? Header)?.GetMessage(vars) ?? "";
            var footer = (get("Footer") ?? Footer)?.GetMessage(vars) ?? "";
            vars["[Header]"] = header;
            vars["[Footer]"] = footer;
            var body = m.GetMessage(vars);
            return SendText(target, body, system, onlyIfCheap, true);
        }
        //  (Um* types: their built in template names are found among the embedded resources of this assembly, see UmManagedWhatsAppMessage)
        readonly UmManagedWhatsAppMessage[] Messages = new UmManagedWhatsAppMessage[(int)UserManagerComOps.Count];
        readonly UmManagedWhatsAppMessage Header;
        readonly UmManagedWhatsAppMessage Footer;

    }

    /// <summary>
    /// A WhatsApp template whose built in names ("data.*") are embedded resources of this assembly: the template is found by the
    /// type's assembly and namespace (a plain <see cref="ManagedWhatsAppMessage"/> looked in SysWeaver.Auth.Core, did not find it and
    /// sent the resource name as the message).
    /// </summary>
    sealed class UmManagedWhatsAppMessage : ManagedWhatsAppMessage
    {
        public UmManagedWhatsAppMessage(String body, IReadOnlySet<String> vars = null) : base(body, vars)
        {
        }
    }


}
