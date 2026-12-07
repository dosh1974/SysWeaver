using System;
using System.Collections.Generic;
using System.Threading.Tasks;


namespace SysWeaver.MicroService
{
    /// <summary>
    /// Communicates with users using e-mail (through an <see cref="IEmailSender"/>)
    /// </summary>
    public sealed class EmailComs : IUserManagerComs, IDisposable
    {
        /// <inheritdoc />
        public String Name => "Email";

        /// <inheritdoc />
        public bool AllowSignUp { get; init; }

        /// <summary>
        /// Create the e-mail communication method
        /// </summary>
        /// <param name="manager">The service manager, used to get the <see cref="IEmailSender"/> (and the <see cref="AuthManagerService"/> used to validate addresses)</param>
        /// <param name="p">Parameters, null to use the defaults</param>
        public EmailComs(ServiceManager manager, EmailComsParams p)
        {
            p = p ?? new EmailComsParams();
            Manager = manager;
            AuthMan = manager.TryGet<AuthManagerService>();
            manager.OnServiceAdded += Manager_OnServiceAdded;
            AllowSignUp = p.AllowSignUp;
            var wl = p.WhiteListPrefixes;
            var wll = wl?.Length ?? 0;
            if (wll > 0)
            {
                for (int i = 0; i < wll; ++i)
                    wl[i] = wl[i].FastTrimToLower();
                WhiteListPrefixes = wl;
            }

            Email = manager.Get<IEmailSender>(p.Instance);
            var m = Messages;
            m[(int)UserManagerComOps.Invite] = p.Invite ?? new();
            m[(int)UserManagerComOps.SignUp] = p.SignUp ?? new();
            m[(int)UserManagerComOps.DeleteUser] = p.DeleteUser ?? new();
            m[(int)UserManagerComOps.ResetPassword] = p.ResetPassword ?? new();
            m[(int)UserManagerComOps.AddPassword] = p.AddPassword ?? new();
            m[(int)UserManagerComOps.DeletePassword] = p.DeletePassword ?? new();

            m[(int)UserManagerComOps.AddEmail] = p.AddEmail ?? new();
            m[(int)UserManagerComOps.ChangeEmail] = p.ChangeEmail ?? new();

            m[(int)UserManagerComOps.AddEmailNoCode] = p.AddEmailNoCode ?? new();
            m[(int)UserManagerComOps.ChangeEmailNoCode] = p.ChangeEmailNoCode ?? new();

            m[(int)UserManagerComOps.DeletedEmail] = p.DeletedEmail ?? new();

            m[(int)UserManagerComOps.AddPhone] = p.AddPhone ?? new();
            m[(int)UserManagerComOps.ChangePhone] = p.ChangePhone ?? new();
            m[(int)UserManagerComOps.DeletedPhone] = p.DeletedPhone ?? new();
            m[(int)UserManagerComOps.ForcedResetPassword] = p.ForcedResetPassword ?? new();
            m[(int)UserManagerComOps.ChangedEmail] = p.ChangedEmail ?? new();
            m[(int)UserManagerComOps.AccountExists] = p.AccountExists ?? new();

            Footer = p.Footer ?? new();
            Header = p.Header ?? new();
        }

        /// <inheritdoc />
        public void Dispose()
        {
            Manager.OnServiceAdded -= Manager_OnServiceAdded;

        }

        AuthManagerService AuthMan;
        
        void Manager_OnServiceAdded(object inst, ServiceInfo arg2)
        {
            if (inst is AuthManagerService)
                AuthMan = inst as AuthManagerService;
        }

        readonly ServiceManager Manager;
        readonly String[] WhiteListPrefixes;

        /// <inheritdoc />
        public bool CleanAndValidate(ref String target)
        {
            var am = AuthMan;
            if (am == null)
                return false;
            return am.ValidateEmailAddress(target, false);
        }

        /// <summary>
        /// True if a localized template is missing: not there, or an optional one whose files are not in the folder (it loads with an
        /// empty body / subject)
        /// </summary>
        static bool IsMissing(ManagedMailMessage m)
            => (m == null) || String.IsNullOrEmpty(m.Body) || String.IsNullOrEmpty(m.Subject);

        /// <inheritdoc />
        public async Task<String> Send(UserManagerComOps ops, ManagedLanguageMessages messages, String target, Dictionary<String, String> vars, String system, bool onlyIfCheap = false)
        {
            //  No cheap e-mail path is known (yet): e-mail is sent by the plain "Email" coms
            if (onlyIfCheap)
                return null;
            bool haveLang = messages != null;
            var m = haveLang ? messages.GetMail(ops) : Messages[(int)ops];
            //  Localized message folders without the forced reset template use the reset template
            if (IsMissing(m) && haveLang && (ops == UserManagerComOps.ForcedResetPassword))
                m = messages.GetMail(UserManagerComOps.ResetPassword);
            //  Localized message folders without the changed e-mail notice use the built in template
            if (IsMissing(m) && haveLang && ((ops == UserManagerComOps.ChangedEmail) || (ops == UserManagerComOps.AccountExists)))
                m = Messages[(int)ops];
            if (m == null)
                throw new Exception("Undefined mail message " + ops);
            var wl = WhiteListPrefixes;
            if (wl != null)
            {
                bool ok = false;
                var wll = wl.Length;
                var tl = target.FastToLower();
                for (int i = 0; i < wll; ++ i)
                {
                    ok = tl.FastEndsWith(wl[i]);
                    if (ok)
                        break;
                }
                if (!ok)
                    throw new Exception("Email address is not part of the whitelist!");
            }
            var isHtml = m.IsHtml;
            var mHeader = (haveLang ? messages.GetMail("Header") : Header);
            var mFooter = (haveLang ? messages.GetMail("Footer") : Footer);
            String header = "";
            if ((mHeader != null) && (isHtml == mHeader.IsHtml))
                mHeader.GetMessage(out var _, out header, vars);
            String footer = "";
            if ((mFooter != null) && (isHtml == mFooter.IsHtml))
                mFooter.GetMessage(out var _, out footer, vars);
            vars["[Header]"] = header;
            vars["[Footer]"] = footer;
            m.GetMessage(out var subject, out var body, vars);
            await Email.SendEmail(new OutgoingEmailMessage { Email = target, Subject = subject, Body = body, IsHtml = m.IsHtml, System = system }).ConfigureAwait(false);
            return UserManagerComKinds.Email;
        }



        /// <inheritdoc />
        public async Task<String> Send(String message, ManagedLanguageMessages messages, String target, Dictionary<String, String> vars, String system, bool onlyIfCheap, params ManagedLanguageMessages[] fallbacks)
        {
            if (onlyIfCheap)
                return null;
            ManagedMailMessage get(String mm)
            {
                var m = messages?.GetMail(mm);
                if (m != null)
                    return m;
                foreach (var x in fallbacks)
                {
                    m = x.GetMail(mm);
                    if (m != null)
                        return m;
                }
                return null;
            }

            var m = get(message);
            if (m == null)
                throw new Exception("Undefined mail message " + message);
            var wl = WhiteListPrefixes;
            if (wl != null)
            {
                bool ok = false;
                var wll = wl.Length;
                var tl = target.FastToLower();
                for (int i = 0; i < wll; ++i)
                {
                    ok = tl.FastEndsWith(wl[i]);
                    if (ok)
                        break;
                }
                if (!ok)
                    throw new Exception("Email address is not part of the whitelist!");
            }
            var isHtml = m.IsHtml;
            var mHeader = get("Header") ?? Header;
            var mFooter = get("Footer") ?? Footer;
            String header = "";
            if ((mHeader != null) && (isHtml == mHeader.IsHtml))
                mHeader.GetMessage(out var _, out header, vars);
            String footer = "";
            if ((mFooter != null) && (isHtml == mFooter.IsHtml))
                mFooter.GetMessage(out var _, out footer, vars);
            vars["[Header]"] = header;
            vars["[Footer]"] = footer;
            m.GetMessage(out var subject, out var body, vars);
            await Email.SendEmail(new OutgoingEmailMessage { Email = target, Subject = subject, Body = body, IsHtml = m.IsHtml, System = system }).ConfigureAwait(false);
            return UserManagerComKinds.Email;
        }


        readonly IEmailSender Email;
        readonly ManagedMailMessage[] Messages = new ManagedMailMessage[(int)UserManagerComOps.Count];
        readonly ManagedMailMessage Header;
        readonly ManagedMailMessage Footer;




    }

}
