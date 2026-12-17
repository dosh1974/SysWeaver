using Certes;
using Certes.Acme;
using Certes.Acme.Resource;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using SysWeaver.MicroService;
using SysWeaver.Net;

namespace SysWeaver.Security
{


    /// <summary>
    /// Provides a certificate for a public domain from an ACME certificate authority (Let's Encrypt by default, using Certes), validated using HTTP-01 challenges.
    /// </summary>
    /// <remarks>
    /// The certificate (pfx, protected by <see cref="CertificateBaseParams.Password"/>, and a PEM ".crt") and the account key are cached on disc.
    /// <see cref="GetCert"/> uses the cached certificate if it's valid for at least the minimum valid hours, else it logs in to (or creates) the account, orders a new certificate,
    /// and serves the challenges either as files in the challenge folder or using this module (a temporary HTTP server on port 80 is started if no challenge folder is configured).
    /// Terms of service changes are accepted automatically.
    /// When the certificate is about to expire, it's dropped and <see cref="OnChanged"/> is raised (the next <see cref="GetCert"/> orders a new certificate).
    /// A cached certificate that is due for renewal but still valid is returned right away (so a service can start even if the CA can't be reached),
    /// the new certificate is ordered in the background and retried using the back off policy; on success <see cref="OnChanged"/> is raised.
    /// After a failed order it backs off (see <see cref="AcmeCertificateParams.RetryMinMinutes"/>, and the retry time of a CA rate limit), calls made before
    /// <see cref="NextAttempt"/> throw an <see cref="AcmeBackOffException"/> without contacting the CA (when there is no usable cached certificate).
    /// </remarks>
    public sealed class AcmeCertificateProvider : ICertificateProvider, IHttpServerModule, IHaveDefaultInstanceName, IDisposable
    {

        const String Prefix = "[ACME] ";

        async Task<List<Byte[]>> GetImportCerts()
        {
            var msg = Msg;
            List<Byte[]> certs = new List<byte[]>();
            var importCerts = ImportCertFiles;
            if ((importCerts == null) || (importCerts.Length <= 0))
            {
                var bn = AuthApi.OriginalString;
                var niceName = PathExt.SafeFilename(bn);
                var type = typeof(AcmeCertificateProvider);
                using (var s = type.Assembly.GetManifestResourceStream(type.Namespace + ".Certs." + niceName + ".pem"))
                {
                    if (s != null)
                    {
                        var l = (int)s.Length;
                        var b = GC.AllocateUninitializedArray<Byte>(l);
                        await s.ReadAsync(b, 0, l).ConfigureAwait(false);
                        Byte[] certBytes;
                        try
                        {
                            certBytes = CertificateTools.GetCertBytes(b);
                            certs.Add(certBytes);
                        }
                        catch (Exception ex)
                        {
                            msg?.AddMessage(MessageLevels.Warning, $"{Prefix}Can't import certificate for {bn.ToQuoted()}", ex);
                        }
                    }
                }
            }
            else
            {
                foreach (var cn in importCerts)
                {
                    if (String.IsNullOrEmpty(cn))
                        continue;
                    var f = PathTemplate.Resolve(cn);
                    if (!File.Exists(f))
                    {
                        msg?.AddMessage(MessageLevels.Warning, $"{Prefix}Can't import certificate {f.ToQuoted()} since it doesn't exist!");
                        continue;
                    }
                    var pem = await FileExt.ReadTextAsync(f).ConfigureAwait(false);
                    Byte[] certBytes;
                    try
                    {
                        certBytes = CertificateTools.GetCertBytes(pem);
                    }
                    catch (Exception ex)
                    {
                        msg?.AddMessage(MessageLevels.Warning, $"{Prefix}Can't import certificate {f.ToQuoted()}", ex);
                        continue;
                    }
                    certs.Add(certBytes);
                }
            }
            return certs;
        }

        /// <summary>
        /// Create an ACME certificate provider, nothing is requested until <see cref="GetCert"/> is called.
        /// Resolves the file names and creates the folders of the certificate, account key and challenge files (failures are only reported to <paramref name="msg"/>).
        /// </summary>
        /// <param name="msg">Optional message host for progress and failures.</param>
        /// <param name="p">Parameters, null uses the defaults (which throws, since an email and a domain name are required).</param>
        /// <exception cref="ArgumentException">The email or domain name is missing, or a subject field is invalid (see <see cref="SignedCertificateCreator.ValidateString(string, string)"/>).</exception>
        /// <exception cref="UriFormatException"><see cref="AcmeCertificateParams.AuthApi"/> isn't a valid absolute uri.</exception>
        public AcmeCertificateProvider(IMessageHost msg = null, AcmeCertificateParams p = null)
        {
            Msg = msg;
            p = p ?? new AcmeCertificateParams();
            var email = SignedCertificateCreator.ValidateString(EnvInfo.ResolveText(p.Email?.Trim()), nameof(p.Email));
            if (String.IsNullOrEmpty(email))
                throw new ArgumentException("Must provide a valid email to create an account!", nameof(p.Email));
            var domainName = SignedCertificateCreator.ValidateString(EnvInfo.ResolveText(p.DomainName), nameof(p.DomainName));
            if (String.IsNullOrEmpty(domainName))
                throw new ArgumentException("Must provide a valid domain name!", nameof(p.DomainName));
            Names = [domainName];
            Info = new CsrInfo
            {
                CountryName = SignedCertificateCreator.GetValidatedCountry(p.Country, nameof(p.Country)),
                State = SignedCertificateCreator.ValidateString(EnvInfo.ResolveText(p.State), nameof(p.State)),
                Locality = SignedCertificateCreator.ValidateString(EnvInfo.ResolveText(p.Locality), nameof(p.Locality)),
                Organization = SignedCertificateCreator.ValidateString(EnvInfo.ResolveText(p.Organization), nameof(p.Organization)),
                OrganizationUnit = SignedCertificateCreator.ValidateString(EnvInfo.ResolveText(p.Unit), nameof(p.Unit)),
                CommonName = domainName,
            };
            var authApi = p.AuthApi;
            var hash = MD5.HashData(Encoding.Unicode.GetBytes(String.Join('|', authApi, domainName, email))).ToHex();
            var extra = new Dictionary<String, String>(StringComparer.OrdinalIgnoreCase)
            {
                { "authapi", PathExt.SafeFilename(authApi ) },
                { "domainname", PathExt.SafeFilename(domainName) },
                { "email", PathExt.SafeFilename(email) },
                { "hash", hash },
            };
            var certFilename = String.IsNullOrEmpty(p.Filename) ? null : EnvInfo.MakeAbsoulte(PathTemplate.Resolve(p.Filename, extra));
            var cex = certFilename == null ? null : PathExt.EnsureCanWriteFile(certFilename);
            if (cex != null)
                msg?.AddMessage(MessageLevels.Warning, $"{Prefix}Failed to create the folder required to store {certFilename.ToFilename()}", cex);
            Filename = certFilename;
            Password = SealedValue.UnsealText(EnvInfo.ResolveText(p.Password));
            MinValidHours = Math.Max(p.MinValidHours, 2);
            RenewBeforeExpirationHours = -Math.Max(p.RenewBeforeExpirationHours, (MinValidHours + 1) >> 1);
            //  A loaded certificate that is due for renewal must be replaced, else the renewal is re-scheduled in the past (immediately, in a loop) (security-cov-2)
            MinValidHours = Math.Max(MinValidHours, -RenewBeforeExpirationHours);
            ImportCertFiles = p.ImportCertFiles;
            RetryMinMinutes = Math.Max(p.RetryMinMinutes, 1);
            RetryMaxMinutes = Math.Max(p.RetryMaxMinutes, RetryMinMinutes);

            //  Setup challenge folder
            var challengeFolder = EnvInfo.MakeAbsoulte(PathTemplate.Resolve(p.ChallengeFolder, extra));
            if (String.IsNullOrEmpty(challengeFolder))
                challengeFolder = null;
            if (challengeFolder != null)
            {
                var ex = PathExt.EnsureFolderExist(challengeFolder);
                if (ex != null)
                    msg?.AddMessage(MessageLevels.Warning, $"{Prefix}Failed to create the challenge folder {challengeFolder.ToFolder()}", ex);
            }
            ChallengeFolder = challengeFolder;
            var accountFile = EnvInfo.MakeAbsoulte(PathTemplate.Resolve(p.AccountFilename, extra));
            KeyFilename = accountFile;
            var aex = PathExt.EnsureCanWriteFile(accountFile);
            if (aex != null)
                msg?.AddMessage(MessageLevels.Warning, $"{Prefix}Failed to create the folder required to store {accountFile.ToFilename()}", aex);
            var authUrl = new Uri(authApi);
            AuthApi = authUrl;
            Mail = email;
            msg?.AddMessage(MessageLevels.Info, $"{Prefix}Using API at {authUrl.ToString().ToQuoted()}");
        }

        /// <summary>
        /// The domain name.
        /// </summary>
        public string DefaultInstanceName => Names[0];


        readonly String[] ImportCertFiles;
        readonly String Mail;
        readonly Uri AuthApi;
        readonly String KeyFilename;
        readonly String[] Names;
        readonly CsrInfo Info;
        readonly String ChallengeFolder;
        readonly int MinValidHours;
        readonly int RenewBeforeExpirationHours;
        /// <summary>
        /// The resolved full name of the cached certificate (pfx) file, null if caching is disabled (no file name).
        /// </summary>
        public readonly string Filename;
        readonly string Password;
        readonly IMessageHost Msg;

        readonly ConcurrentDictionary<String, Byte[]> Tokens = new ConcurrentDictionary<string, Byte[]>(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// Get the name of the file that a HTTP-01 challenge key authorization is written to when a challenge folder is used.
        /// The token comes from the CA, every char that is invalid in a file name (including directory and volume separators) is replaced with a '_' (see <see cref="PathExt.SafeFilename(string)"/>),
        /// so a malicious token (ex: "..\..\x.aspx") can't write outside of the challenge folder.
        /// Valid RFC 8555 tokens (base64url chars) are never changed; for a changed token the file has the changed name, so the CA can't fetch it (that challenge fails validation).
        /// </summary>
        /// <param name="challengeFolder">The challenge folder.</param>
        /// <param name="token">The challenge token from the CA.</param>
        /// <returns>The full name of the challenge file (inside the challenge folder).</returns>
        public static String GetChallengeFilename(String challengeFolder, String token)
            => Path.Combine(challengeFolder, PathExt.SafeFilename(token));

        IDisposable StartHttpServer()
        {
            var msg = Msg;
            msg?.AddMessage(MessageLevels.Debug, $"{Prefix}Starting a http server at port 80");
            NetHttpServer server;
            try
            {
                server = new NetHttpServer(Msg, null, null, null, null, FirewallHandler.Instance, new NetHttpServerParams
                {
                    ListenOn =
                    [
                        new HttpServerPrefix
                        {
                            Prefix = "http://*:80/",
                            AddToFirewall = true,
                            FirewallName = HttpServerPrefix.DefaultFirewallName + " ACME",
                        }
                    ],
                });
            }
            catch (Exception ex)
            {
                msg?.AddMessage(Prefix + "Failed to start a http server at port 80", ex, MessageLevels.Warning);
                msg?.AddMessage(Prefix + "Assuming that this process already have a http server at port 80 (or if some other process have it, this is a mis-configuration and challanges will fail)");
                return null;
            }
            server.AddModule(this);
            server.Start();
            msg?.AddMessage(Prefix + "Started a http server at port 80");
            return new AsDisposable(() =>
            {
                msg?.AddMessage(MessageLevels.Debug, $"{Prefix}Stopping the http server at port 80");
                server.Dispose();
                msg?.AddMessage(Prefix + "Stopped the http server at port 80");
            });
        }

        async Task<X509Certificate2> RequestNewCertificate(AcmeContext context, IAccountContext account)
        {
            var msg = Msg;
            //  Create an order
            msg?.AddMessage(MessageLevels.Debug, $"{Prefix}Creating a new order for: {String.Join(", ", Names.Select(x => x.ToQuoted()))}");
            IOrderContext orderContext;
            try
            {
                orderContext = await context.NewOrder(Names).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                msg?.AddMessage(MessageLevels.Warning, $"{Prefix}Failed to create new certificate order context for: {String.Join(", ", Names.Select(x => x.ToQuoted()))}", ex);
                throw;
            }
            //  Authorize
            msg?.AddMessage(Prefix + "Getting auhorizations");
            var authContext = await orderContext.Authorizations().ConfigureAwait(false);
            var cfolder = ChallengeFolder;
            var tokens = Tokens;
            var challenges = new List<Tuple<IChallengeContext, string, string>>();
            foreach (var a in authContext)
            {
                IChallengeContext challangeContext;
                try
                {
                    challangeContext = await a.Http().ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    msg?.AddMessage(MessageLevels.Warning, $"{Prefix}Failed to create a HTTP challenge for new certificate order context for: {String.Join(", ", Names.Select(x => x.ToQuoted()))}", ex);
                    throw;
                }
                var key = challangeContext.Token;
                var value = challangeContext.KeyAuthz;
                String cfile = null;
                if (cfolder != null)
                {
                    cfile = GetChallengeFilename(cfolder, key);
                    if (!String.Equals(Path.GetFileName(cfile), key, StringComparison.Ordinal))
                        msg?.AddMessage(MessageLevels.Warning, $"{Prefix}The challenge token {key.ToQuoted()} contains invalid file name chars, using the file {cfile.ToFilename()} (the challenge validation will probably fail)");
                    try
                    {
                        await Retry.OpAsync(() => File.WriteAllTextAsync(cfile, value)).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        msg?.AddMessage(MessageLevels.Warning, $"{Prefix}Failed to save challenge file to {cfile.ToFilename()}", ex);
                        throw;
                    }
                }
                else
                {
                    tokens[key] = Encoding.UTF8.GetBytes(value);
                }
                challenges.Add(Tuple.Create(challangeContext, key, cfile));
                msg?.AddMessage(MessageLevels.Debug, $"{Prefix}Created a http challenge using: {key.ToQuoted()} = {value.ToQuoted()}");
            }
            //  Start http server if none is running
            IDisposable server = null;
            if (cfolder == null)
                server = StartHttpServer();
            using (server)
            {
                msg?.AddMessage(Prefix + "Waiting for http challanges to be completed");
                foreach (var c in challenges)
                {
                    var challangeContext = c.Item1;
                    try
                    {
                        var giveUpAt = DateTime.UtcNow.AddMinutes(PollTimeoutMinutes);
                        for (bool first = true; ; first = false)
                        {
                            if (DateTime.UtcNow > giveUpAt)
                                throw new TimeoutException($"The challenge {c.Item2.ToQuoted()} wasn't validated within {PollTimeoutMinutes} minutes");
                            Challenge res;
                            try
                            {
                                res = first ? (await challangeContext.Validate().ConfigureAwait(false)) : (await challangeContext.Resource().ConfigureAwait(false));
                            }
                            catch
                            {
                                if (!first)
                                    throw;
                                res = await challangeContext.Resource().ConfigureAwait(false);
                            }
                            if ((res.Status == ChallengeStatus.Pending) || (res.Status == ChallengeStatus.Processing))
                            {
                                await Task.Delay(1000).ConfigureAwait(false);
                                continue;
                            }
                            if (res.Status == ChallengeStatus.Valid)
                                break;
                            throw new Exception("Failed to validate challange " + c.Item2.ToQuoted() + ", error: " + res.Error);
                        }
                    }
                    catch (Exception ex)
                    {
                        msg?.AddMessage(MessageLevels.Warning, $"{Prefix}Failed to validate challenge {c.Item2.ToQuoted()}", ex);
                        throw;
                    }
                    var file = c.Item3;
                    if (file != null)
                    {
                        var ex = PathExt.TryDeleteFile(file);
                        if (ex != null)
                            msg?.AddMessage(MessageLevels.Warning, $"{Prefix}Failed to delete challenge file {file.ToQuoted()}, ignoring!", ex);
                    }
                    else
                    {
                        tokens.TryRemove(c.Item2, out var _);
                    }
                }
            }
            msg?.AddMessage(Prefix + "Waiting for the order finalizing to complete");
            //  Finalize order
            var certKey = KeyFactory.NewKey(KeyAlgorithm.RS256);
            Order inst;
            try
            {
                inst = await orderContext.Finalize(Info, certKey).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                msg?.AddMessage(MessageLevels.Warning, $"{Prefix}Failed to finalize new certificate order for: {String.Join(", ", Names.Select(x => x.ToQuoted()))}", ex);
                throw;
            }
            try
            {
                var giveUpAt = DateTime.UtcNow.AddMinutes(PollTimeoutMinutes);
                for (; ; )
                {
                    if (DateTime.UtcNow > giveUpAt)
                        throw new TimeoutException($"The order wasn't finalized within {PollTimeoutMinutes} minutes");
                    await Task.Delay(1000).ConfigureAwait(false);
                    var res = await orderContext.Resource().ConfigureAwait(false);
                    if ((res.Status == OrderStatus.Pending) || (res.Status == OrderStatus.Processing))
                    {
                        continue;
                    }
                    if (res.Status == OrderStatus.Valid)
                        break;
                    throw new Exception("Failed to finalize order, error: " + res.Error);
                }
            }
            catch (Exception ex)
            {
                msg?.AddMessage(Prefix + "Failed to finalize order", ex, MessageLevels.Warning);
                throw;
            }
            msg?.AddMessage(MessageLevels.Debug, $"{Prefix}Download the certificate");
            CertificateChain certChain;
            try
            {
                certChain = await orderContext.Download().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                msg?.AddMessage(MessageLevels.Warning, $"{Prefix}Failed to download new certificate chain for: {String.Join(", ", Names.Select(x => x.ToQuoted()))}", ex);
                throw;
            }
            msg?.AddMessage(MessageLevels.Debug, $"{Prefix}Building certificate from downloaded data");
            try
            {
                var pfxBuilder = certChain.ToPfx(certKey);
                pfxBuilder.FullChain = false;
                foreach (var importCert in await GetImportCerts().ConfigureAwait(false))
                    pfxBuilder.AddIssuer(importCert);
                var pwd = Password;
                var cert = pfxBuilder.Build("SysWeaver ACME " + Info.CommonName, pwd);
                var fs = X509CertificateLoader.LoadPkcs12(cert, pwd, CertificateTools.InMemoryKeyStorageFlags);
                //var fs = new X509Certificate2(cert, pwd, X509KeyStorageFlags.PersistKeySet | X509KeyStorageFlags.MachineKeySet | X509KeyStorageFlags.Exportable);
                msg?.AddMessage(MessageLevels.Debug, $"{Prefix}Certificate is built successfully");
                return fs;
            }
            catch (Exception ex)
            {
                msg?.AddMessage(MessageLevels.Warning, $"{Prefix}Failed to create certificate from data for: {String.Join(", ", Names.Select(x => x.ToQuoted()))}", ex);
                throw;
            }
        }

        async Task<Tuple<AcmeContext, IAccountContext>> GetContext()
        {
            var msg = Msg;
            var baseUrl = AuthApi;
            var accountFile = KeyFilename;
            var mail = Mail;
            AcmeContext context = null;
            IAccountContext account = null;
            IKey accountKey = null;
            if (File.Exists(accountFile))
            {
                //  Load exisitng key
                try
                {
                    accountKey = KeyFactory.FromPem(await FileExt.ReadTextAsync(accountFile).ConfigureAwait(false));
                }
                catch (Exception ex)
                {
                    msg?.AddMessage(MessageLevels.Warning, $"{Prefix}Failed to load account key from {accountFile.ToFilename()}, creating a new account!", ex);
                }
                //  Log in to account
                if (accountKey != null)
                {
                    msg?.AddMessage(Prefix + "Logging in to account");
                    context = new AcmeContext(baseUrl, accountKey);
                    try
                    {
                        account = await context.Account().ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        msg?.AddMessage(Prefix + "Failed to get account information, creating a new account!", ex, MessageLevels.Warning);
                    }
                }
                //  Get account resources
                if (account != null)
                {
                    try
                    {
                        var info = await account.Resource().ConfigureAwait(false);
                        switch (info.Status)
                        {
                            case AccountStatus.Valid:
                                //  Check for any update requirements
                                bool mustAgree = !(info.TermsOfServiceAgreed ?? true);
                                if (mustAgree)
                                    msg?.AddMessage(Prefix + "Terms of service changed, accepting new terms automatically!", MessageLevels.Warning);
                                bool newMail;
                                if ((info.Contact == null) || (info.Contact.Count != 1))
                                {
                                    newMail = true;
                                }
                                else
                                {
                                    newMail = !String.Equals(mail, info.Contact[0].Replace("mailto:", "", StringComparison.OrdinalIgnoreCase).Trim(), StringComparison.OrdinalIgnoreCase);
                                }
                                if (newMail)
                                    msg?.AddMessage(Prefix + "Mail address changed, updating!", MessageLevels.Warning);
                            //  Update resources
                                if (newMail || mustAgree)
                                {
                                    try
                                    {
                                        await account.Update(
                                            [
                                                "mailto:" + mail
                                            ],
                                            true).ConfigureAwait(false);
                                    }
                                    catch (Exception ex)
                                    {
                                        msg?.AddMessage(Prefix + "Failed to update account information, trying to continue anyway!", ex, MessageLevels.Warning);
                                    }
                                }
                                break;
                            default:
                                msg?.AddMessage(MessageLevels.Warning, $"{Prefix}Account status is {info.Status}, creating a new account!");
                                break;
                        }
                    }
                    catch (Exception ex)
                    {
                        msg?.AddMessage(Prefix + "Failed to get account resources, trying to continue anyway!", ex, MessageLevels.Warning);
                    }
                    return Tuple.Create(context, account);
                }
            }
        //  Create new account
            msg?.AddMessage(MessageLevels.Debug, $"{Prefix}Creating a new account using mail {mail.ToMail()}");
            context = new AcmeContext(baseUrl);
            try
            {
                account = await context.NewAccount(mail, true).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                msg?.AddMessage(MessageLevels.Warning, $"{Prefix}Failed to create a new account using {mail.ToMail()}", ex);
                throw;
            }
            //  Make sure destination folder exists
            msg?.AddMessage(MessageLevels.Debug, $"{Prefix}Saving account key to {accountFile.ToFilename()}");
            accountKey = context.AccountKey;
            var pex = PathExt.EnsureCanWriteFile(accountFile);
            if (pex != null)
                msg?.AddMessage(MessageLevels.Warning, $"{Prefix}Failed to create the folder required to store {accountFile.ToFilename()}", pex);
        //  Save account key
            try
            {
                await Retry.OpAsync(() => File.WriteAllTextAsync(accountFile, accountKey.ToPem())).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                msg?.AddMessage(MessageLevels.Warning, $"{Prefix}Failed to save account key to {accountFile.ToFilename()}", ex);
                throw;
            }
            msg?.AddMessage(MessageLevels.Info, $"{Prefix}Created new account using mail {mail.ToMail()}");
            return Tuple.Create(context, account);
        }

        X509Certificate2 C;

        readonly SemaphoreSlim Lock = new SemaphoreSlim(1, 1);

        readonly int RetryMinMinutes;
        readonly int RetryMaxMinutes;

        /// <summary>
        /// A cached certificate is only used as a fallback (when a new one can't be ordered) if it's valid for at least this many minutes.
        /// </summary>
        const int FallbackMinMinutes = 10;

        /// <summary>
        /// Give up waiting for a challenge validation or an order finalization after this many minutes (the attempt fails and is retried using the back off policy).
        /// </summary>
        const int PollTimeoutMinutes = 10;

        /// <summary>
        /// The delay before a background renewal is attempted, when a cached certificate that is due for renewal is loaded.
        /// </summary>
        const int BackgroundStartDelaySeconds = 30;

        /// <summary>
        /// The number of failed attempts to get a new certificate in a row (reset on success).
        /// </summary>
        public int FailedAttempts { get; private set; }

        /// <summary>
        /// No new certificate is ordered before this time (UTC), <see cref="GetCert"/> throws an <see cref="AcmeBackOffException"/> until then.
        /// <see cref="DateTime.MinValue"/> if the last attempt succeeded (or there have been none).
        /// </summary>
        public DateTime NextAttempt { get; private set; } = DateTime.MinValue;

        String LastFailure;

        static readonly Regex RetryAfterRegex = new Regex(@"retry after (\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}) UTC", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        /// <summary>
        /// Find the ACME rate limit error (if any) in an exception (or its inner exceptions).
        /// </summary>
        /// <param name="ex">The exception.</param>
        /// <param name="retryAfter">The time (UTC) the CA says it's ok to retry at, null if it's not stated.</param>
        /// <returns>True if the exception is (or contains) an ACME rate limit error.</returns>
        public static bool IsRateLimited(Exception ex, out DateTime? retryAfter)
        {
            retryAfter = null;
            for (var depth = 0; (ex != null) && (depth < 16); ++depth)
            {
                if (ex is AggregateException ae && (ae.InnerExceptions.Count == 1))
                {
                    ex = ae.InnerExceptions[0];
                    continue;
                }
                var err = (ex as AcmeRequestException)?.Error;
                if ((err != null) && (err.Type?.EndsWith(":rateLimited", StringComparison.OrdinalIgnoreCase) ?? false))
                {
                    var m = RetryAfterRegex.Match(err.Detail ?? "");
                    if (m.Success && DateTime.TryParseExact(m.Groups[1].Value, "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var t))
                        retryAfter = t;
                    return true;
                }
                ex = ex.InnerException;
            }
            return false;
        }

        /// <summary>
        /// Called after a failed attempt (under the lock): exponential back off, and when rate limited, never before the time stated by the CA (or at least an hour).
        /// </summary>
        DateTime GetNextAttempt(Exception ex, DateTime now)
        {
            var n = ++FailedAttempts;
            var minutes = Math.Min(RetryMinMinutes * Math.Pow(2, Math.Min(n - 1, 20)), RetryMaxMinutes);
            var next = now.AddMinutes(minutes);
            if (IsRateLimited(ex, out var retryAfter))
            {
                //  Add a minute of margin to the time given by the CA
                var rl = retryAfter.HasValue ? retryAfter.Value.AddMinutes(1) : now.AddHours(1);
                if (rl > next)
                    next = rl;
            }
            return next;
        }

        IDisposable ExpireAction;

        void InvokeExpireSoon()
        {
            Interlocked.Exchange(ref C, null)?.Dispose();
            OnChanged?.Invoke(null);
        }

        /// <summary>
        /// Get the certificate: the cached one if it's valid long enough, else a new certificate is ordered from the certificate authority (this can take a while).
        /// </summary>
        /// <returns>The certificate (owned by the provider, do not dispose it).</returns>
        /// <exception cref="Exception">The account couldn't be created, or ordering / validating / downloading the certificate failed.</exception>
        public async Task<X509Certificate2> GetCert()
        {
            var c = C;
            if (c != null)
                return c;
            var msg = Msg;
            var l = Lock;
            await l.WaitAsync().ConfigureAwait(false);
            try
            {
                c = C;
                if (c != null)
                    return c;
                //  A pending background renewal is obsolete (it gives up waiting for the lock, so disposing it can't dead lock)
                Interlocked.Increment(ref Generation);
                Interlocked.Exchange(ref ExpireAction, null)?.Dispose();
            //  Use existing file if present and valid
                var f = Filename;
                var pw = Password;
                var haveFile = !String.IsNullOrEmpty(f);
                if (haveFile && File.Exists(f))
                {
                    try
                    {
                        c = await CertificateTools.Load(f, pw, false).ConfigureAwait(false);
                        if (!CertificateTools.IsSoonExpired(c, out var expiresX, MinValidHours))
                        {
                            Interlocked.Exchange(ref C, c)?.Dispose();
                            var renewAtX = expiresX.AddHours(RenewBeforeExpirationHours);
                            ExpireAction = Scheduler.Add(renewAtX, InvokeExpireSoon, "ACME cert renewal");
//                            if (TestCount == 1)
//                                ExpireAction = TaskScheduler.Add(DateTime.UtcNow.AddSeconds(30), InvokeExpireSoon, true); C = null; PathExt.TryDeleteFile(f); // HACK: Used to test renewal
                            msg?.AddMessage(MessageLevels.Info, $"{Prefix}Loaded certificate, expires at {expiresX.ToString("o")}, renewal is scheduled at {renewAtX.ToString("o")}");
                            return c;
                        }
                        if (expiresX.ToUniversalTime() > DateTime.UtcNow.AddMinutes(FallbackMinMinutes))
                        {
                            //  Due for renewal but still valid: serve it right away (the service can start even if the CA can't be reached),
                            //  the new certificate is ordered in the background (retried using the back off policy until it succeeds or the cached one is about to expire)
                            Interlocked.Exchange(ref C, c)?.Dispose();
                            FallbackExpires = expiresX.ToUniversalTime();
                            //  Not right away: let the services start first (a http server that serves the challenges at port 80 may not be listening yet)
                            var renewAt = DateTime.UtcNow.AddSeconds(BackgroundStartDelaySeconds);
                            if (renewAt < NextAttempt)
                                renewAt = NextAttempt;
                            ScheduleRenewInBackground(renewAt);
                            msg?.AddMessage(MessageLevels.Info, $"{Prefix}Loaded certificate expires at {expiresX.ToString("o")}, using it while a new certificate is requested in the background (at {renewAt.ToString("o")})");
                            return c;
                        }
                        else
                        {
                            c.Dispose();
                            msg?.AddMessage(MessageLevels.Warning, $"{Prefix}Loaded certificate from {f.ToFilename()} expired at {expiresX.ToString("o")} (or expires within {FallbackMinMinutes} minutes), will request a new certificate");
                        }
                    }
                    catch (Exception ex)
                    {
                        msg?.AddMessage(MessageLevels.Warning, $"{Prefix}Failed to load certificate from {f.ToFilename()}, will request a new certificate", ex);
                    }
                }
            //  Back off after failures (don't hammer the CA, it rate limits us even harder)
                var now = DateTime.UtcNow;
                var nextAttempt = NextAttempt;
                if (now < nextAttempt)
                    throw new AcmeBackOffException(Names[0], nextAttempt, LastFailure);
            //  Create a new certificate (no usable cached certificate, so a failure is thrown)
                try
                {
                    c = await OrderNewCertificate().ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    OnOrderFailed(ex, now);
                    throw;
                }
                await UseNewCertificate(c).ConfigureAwait(false);
                return c;
            }
            finally
            {
                l.Release();
            }
        }

        /// <summary>
        /// When the cached certificate that is served while a new one is ordered in the background expires (UTC).
        /// </summary>
        DateTime FallbackExpires;

        volatile bool IsDisposed;

        /// <summary>
        /// Incremented when a scheduled background renewal becomes obsolete (a new <see cref="GetCert"/> run, or disposal).
        /// </summary>
        int Generation;

        void ScheduleRenewInBackground(DateTime when)
        {
            var gen = Volatile.Read(ref Generation);
            Interlocked.Exchange(ref ExpireAction, Scheduler.AddTask(when, () => RenewInBackground(gen), "ACME cert renewal (background)"))?.Dispose();
        }

        async Task<X509Certificate2> OrderNewCertificate()
        {
            var contexts = await GetContext().ConfigureAwait(false);
            return await RequestNewCertificate(contexts.Item1, contexts.Item2).ConfigureAwait(false);
        }

        /// <summary>
        /// Called (under the lock) when ordering a new certificate failed, updates the back off state.
        /// </summary>
        /// <returns>The time of the next attempt (UTC).</returns>
        DateTime OnOrderFailed(Exception ex, DateTime now)
        {
            var nextAttempt = GetNextAttempt(ex, now);
            NextAttempt = nextAttempt;
            LastFailure = ex.Message;
            Msg?.AddMessage(MessageLevels.Warning, $"{Prefix}Failed to get a new certificate for {Names[0].ToQuoted()} ({FailedAttempts} failed attempt(s) in a row), the next attempt is at {nextAttempt.ToString("o")}");
            return nextAttempt;
        }

        /// <summary>
        /// Called (under the lock) with a newly ordered certificate: resets the back off state, saves the certificate, makes it the current one and schedules its renewal.
        /// </summary>
        async Task UseNewCertificate(X509Certificate2 c)
        {
            var msg = Msg;
            FailedAttempts = 0;
            NextAttempt = DateTime.MinValue;
            LastFailure = null;
            var f = Filename;
            if (!String.IsNullOrEmpty(f))
            {
                msg?.AddMessage(MessageLevels.Debug, $"{Prefix}Saving certificate file {f.ToFilename()}");
                var pex = PathExt.EnsureCanWriteFile(f);
                if (pex != null)
                    msg?.AddMessage(MessageLevels.Warning, $"{Prefix}Failed to create folder required to save {f.ToFilename()}", pex);
                try
                {
                    await Retry.OpAsync(() => File.WriteAllBytesAsync(f, c.Export(X509ContentType.Pfx, Password))).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    msg?.AddMessage(MessageLevels.Error, $"{Prefix}Failed to save certificate file {f.ToFilename()}, a new certificate will be ordered on every start (check the file permissions)!", ex);
                }
                var crtFile = Path.ChangeExtension(f, "crt");
                msg?.AddMessage(MessageLevels.Debug, $"{Prefix}Saving public certificate file {crtFile.ToFilename()}");
                try
                {
                    await Retry.OpAsync(() => File.WriteAllTextAsync(crtFile, c.ExportCertificatePem())).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    msg?.AddMessage(MessageLevels.Warning, $"{Prefix}Failed to save public certificate file {crtFile.ToFilename()}", ex);
                }
            }
            Interlocked.Exchange(ref C, c)?.Dispose();
            var expires = c.GetExpiration();
            var renewAt = expires.AddHours(RenewBeforeExpirationHours);
            Interlocked.Exchange(ref ExpireAction, Scheduler.Add(renewAt, InvokeExpireSoon, "ACME cert renewal"))?.Dispose();
            msg?.AddMessage(MessageLevels.Info, $"{Prefix}Created certificate, expires at {expires.ToString("o")}, renewal is scheduled at {renewAt.ToString("o")}");
        }

        /// <summary>
        /// Order a new certificate while a cached (still valid, but due for renewal) certificate is served.
        /// On success the new certificate replaces the cached one and <see cref="OnChanged"/> is raised.
        /// On failure a new attempt is scheduled using the back off policy, if the cached certificate is about to expire before that it's dropped
        /// (<see cref="OnChanged"/> is raised, the next <see cref="GetCert"/> tries again and throws if it fails).
        /// </summary>
        async Task RenewInBackground(int gen)
        {
            var msg = Msg;
            var l = Lock;
            bool changed = false;
            //  The lock holder may be waiting for this task to complete (disposing it), so stop waiting when it's obsolete
            for (; ; )
            {
                if (IsDisposed || (gen != Volatile.Read(ref Generation)))
                    return;
                if (await l.WaitAsync(1000).ConfigureAwait(false))
                    break;
            }
            try
            {
                //  Disposed, obsolete, or the certificate was dropped (the next GetCert handles it)
                if (IsDisposed || (gen != Volatile.Read(ref Generation)) || (C == null))
                    return;
                var now = DateTime.UtcNow;
                var fallbackUntil = FallbackExpires.AddMinutes(-FallbackMinMinutes);
                var nextAttempt = NextAttempt;
                if (now >= nextAttempt)
                {
                    try
                    {
                        var c = await OrderNewCertificate().ConfigureAwait(false);
                        if (IsDisposed)
                        {
                            c.Dispose();
                            return;
                        }
                        await UseNewCertificate(c).ConfigureAwait(false);
                        changed = true;
                        return;
                    }
                    catch (Exception ex)
                    {
                        nextAttempt = OnOrderFailed(ex, now);
                    }
                }
                if (IsDisposed)
                    return;
                if (nextAttempt < fallbackUntil)
                {
                    ScheduleRenewInBackground(nextAttempt);
                    msg?.AddMessage(MessageLevels.Warning, $"{Prefix}Using the cached certificate for {Names[0].ToQuoted()} that expires at {FallbackExpires.ToString("o")}, a new certificate will be requested at {nextAttempt.ToString("o")}");
                }
                else
                {
                    Interlocked.Exchange(ref ExpireAction, Scheduler.Add(fallbackUntil, InvokeExpireSoon, "ACME cert expires"))?.Dispose();
                    msg?.AddMessage(MessageLevels.Warning, $"{Prefix}The cached certificate for {Names[0].ToQuoted()} expires at {FallbackExpires.ToString("o")} before the next attempt, it's dropped at {fallbackUntil.ToString("o")}");
                }
            }
            finally
            {
                l.Release();
                //  Outside of the lock: handlers call GetCert
                if (changed)
                    OnChanged?.Invoke(null);
            }
        }

        const String ChallengeDir = ".well-known/acme-challenge/";

        static readonly int CdLength = ChallengeDir.Length;

        /// <summary>
        /// The module only handles requests below ".well-known/acme-challenge/".
        /// </summary>
        public String[] OnlyForPrefixes { get; } = [ChallengeDir];


        /// <summary>
        /// Serve the key authorization of a pending HTTP-01 challenge (only http requests, and only while challenges are served by this module, i.e. no challenge folder is used).
        /// </summary>
        /// <param name="context">The request.</param>
        /// <returns><see cref="HttpServerTools.AlreadyHandled"/> if the token is known (the response is set), else null.</returns>
        public IHttpRequestHandler Handler(HttpServerRequest context)
        {
            var l = context.LocalUrl;
            if (!context.Url.FastStartsWith("http://"))
                return null;
            var key = l.Substring(CdLength);
            if (!Tokens.TryGetValue(key, out var token))
                return null;
            context.SetResMime(HttpServerTools.TextMime);
            context.SetResStatusCode(200);
            context.SetResBody(token, 0, token.Length);
            return HttpServerTools.AlreadyHandled;
        }

        /// <summary>
        /// No end points are listed (challenges are temporary).
        /// </summary>
        public IEnumerable<IHttpServerEndPoint> EnumEndPoints(string root = null) => HttpServerTools.NoEndPoints;

        /// <summary>
        /// An event that is fired when the certificate is about to expire.
        /// The argument is always null and the old certificate has already been disposed, call <see cref="GetCert"/> again to get a renewed certificate.
        /// </summary>
        public event Action<X509Certificate2> OnChanged;

        /// <summary>
        /// Cancel the scheduled renewal notification and release the certificate (a provider owned by another service, ex: one per
        /// domain of the LAN certificate manager, must not keep firing after its owner is gone).
        /// </summary>
        public void Dispose()
        {
            IsDisposed = true;
            Interlocked.Increment(ref Generation);
            Interlocked.Exchange(ref ExpireAction, null)?.Dispose();
            Interlocked.Exchange(ref C, null)?.Dispose();
        }

    }
}