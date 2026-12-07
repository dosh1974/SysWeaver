using System;
using System.Collections.Generic;
using System.Threading.Tasks;


namespace SysWeaver.MicroService
{
    /// <summary>
    /// Communicates with users using text messages (through an <see cref="ITextMessageSender"/>)
    /// </summary>
    public sealed class SmsComs : IUserManagerComs
    {
        /// <inheritdoc />
        public String Name => "Sms";

        /// <inheritdoc />
        public bool AllowSignUp { get; init; }

        /// <summary>
        /// Create the text message communication method
        /// </summary>
        /// <param name="manager">The service manager, used to get the <see cref="ITextMessageSender"/></param>
        /// <param name="p">Parameters, null to use the defaults</param>
        public SmsComs(ServiceManager manager, SmsComsParams p)
        {
            p = p ?? new SmsComsParams();
            AllowSignUp = p.AllowSignUp;
            TextSender = manager.Get<ITextMessageSender>(p.Instance);

            var m = Messages;
            m[(int)UserManagerComOps.Invite] = new(p.Invite ?? "data.InviteText.txt");
            m[(int)UserManagerComOps.SignUp] = new(p.SignUp ?? "data.SignUpText.txt");
            m[(int)UserManagerComOps.DeleteUser] = new(p.DeleteUser ?? "data.DeleteUserText.txt");
            m[(int)UserManagerComOps.ResetPassword] = new(p.ResetPassword ?? "data.ResetPasswordText.txt");
            m[(int)UserManagerComOps.AddPassword] = new(p.AddPassword ?? "data.AddPasswordText.txt");
            m[(int)UserManagerComOps.DeletePassword] = new(p.DeletePassword ?? "data.DeletePasswordText.txt");

            m[(int)UserManagerComOps.AddEmail] = new(p.AddEmail ?? "data.AddEmailText.txt");
            m[(int)UserManagerComOps.ChangeEmail] = new(p.ChangeEmail ?? "data.ChangeEmailText.txt");

            m[(int)UserManagerComOps.AddEmailNoCode] = new(p.AddEmailNoCode ?? "data.AddEmailNoCodeText.txt");
            m[(int)UserManagerComOps.ChangeEmailNoCode] = new(p.ChangeEmailNoCode ?? "data.ChangeEmailNoCodeText.txt");

            m[(int)UserManagerComOps.DeletedEmail] = new(p.DeletedEmail ?? "data.DeletedEmailText.txt");

            m[(int)UserManagerComOps.AddPhone] = new(p.AddPhone ?? "data.AddPhoneText.txt");
            m[(int)UserManagerComOps.ChangePhone] = new(p.ChangePhone ?? "data.ChangePhoneText.txt");
            m[(int)UserManagerComOps.DeletedPhone] = new(p.DeletedPhone ?? "data.DeletedPhoneText.txt");
            m[(int)UserManagerComOps.ForcedResetPassword] = new(p.ForcedResetPassword ?? "data.ForcedResetPasswordText.txt");
            m[(int)UserManagerComOps.AccountExists] = new(p.AccountExists ?? "data.AccountExistsText.txt");


            Footer = new(p.Footer ?? "data.FooterText.txt");
            Header = new(p.Header ?? "data.HeaderText.txt");

        }


        readonly ITextMessageSender TextSender;

        /// <summary>
        /// Send a text and tell how it went: a failed result (not on the channel, not cheap, refused etc) is not sent (null), the channel the
        /// provider used is the kind (a router may use another channel than this coms is named after)
        /// </summary>
        async Task<String> SendText(String target, String body, String system, bool onlyIfCheap)
        {
            var res = await TextSender.Send(new OutgoingTextMessage { PhoneNumber = target, Text = body, System = system, OnlyIfCheap = onlyIfCheap }).ConfigureAwait(false);
            if ((res == null) || (res.Status == TextMessageStatuses.Failed))
                return null;
            return UserManagerComKinds.FromChannel(res.Channel, UserManagerComKinds.Text);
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
        static bool IsMissing(ManagedTextMessage m)
            => (m == null) || String.IsNullOrEmpty(m.Body);

        /// <inheritdoc />
        public Task<String> Send(UserManagerComOps ops, ManagedLanguageMessages messages, String target, Dictionary<String, String> vars, String system, bool onlyIfCheap = false)
        {
            bool haveLang = messages != null;
            var m = haveLang ? messages.GetText(ops) : Messages[(int)ops];
            //  Localized message folders without the forced reset template use the reset template
            if (IsMissing(m) && haveLang && (ops == UserManagerComOps.ForcedResetPassword))
                m = messages.GetText(UserManagerComOps.ResetPassword);
            //  Localized message folders without the account exists notice use the built in template
            //  (an optional template without a file is in the folder with an empty body)
            if (IsMissing(m) && haveLang && (ops == UserManagerComOps.AccountExists))
                m = Messages[(int)ops];
            if (m == null)
                throw new Exception("Undefined text message " + ops);
            PhonePrefix.GetValidatedPhoneNumber(out var name, out var isoCountry, out var pre, out var num, target);
            target = String.Join(' ', pre, num);
            var header = (haveLang ? messages.GetText("Header") : Header)?.GetMessage(vars) ?? "";
            var footer = (haveLang ? messages.GetText("Footer") : Footer)?.GetMessage(vars) ?? "";
            vars["[Header]"] = header;
            vars["[Footer]"] = footer;
            var body = m.GetMessage(vars);
            return SendText(target, body, system, onlyIfCheap);
        }

        /// <inheritdoc />
        public Task<String> Send(String message, ManagedLanguageMessages messages, String target, Dictionary<String, String> vars, String system, bool onlyIfCheap, params ManagedLanguageMessages[] fallbacks)
        {
            ManagedTextMessage get(String mm)
            {
                var m = messages?.GetText(mm);
                if (m != null)
                    return m;
                foreach (var x in fallbacks)
                {
                    m = x.GetText(mm);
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
            return SendText(target, body, system, onlyIfCheap);
        }

        readonly UmManagedTextMessage[] Messages = new UmManagedTextMessage[(int)UserManagerComOps.Count];
        readonly UmManagedTextMessage Header;
        readonly UmManagedTextMessage Footer;

    }

    /// <summary>
    /// Need the type to be located in this assembly in order to get the embedded resources
    /// </summary>
    sealed class UmManagedTextMessage : ManagedTextMessage
    {
        public UmManagedTextMessage(String body, IReadOnlySet<String> vars = null) : base(body, vars)
        {
        }
    }


}
