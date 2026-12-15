using System;

namespace SysWeaver.Security
{
    /// <summary>
    /// Parameters for <see cref="AcmeCertificateProvider"/>.
    /// The inherited <see cref="CertificateBaseParams.Email"/> (the ACME account contact, required) and the subject fields C, ST, L, O and OU are used for the account and the certificate request,
    /// the common name is always <see cref="DomainName"/>.
    /// </summary>
    /// <remarks>
    /// <see cref="CertificateBaseParams.Filename"/>, <see cref="AccountFilename"/> and <see cref="ChallengeFolder"/> can also use the variables $(AuthApi), $(Email) and $(DomainName) (made valid file names using PathExt.SafeFilename)
    /// and $(Hash) (hex MD5 of "[AuthApi]|[DomainName]|[Email]", UTF-16 encoded).
    /// </remarks>
    public sealed class AcmeCertificateParams : CertificateBaseParams
    {
        /// <summary>
        /// Create parameters with the defaults, the certificate is cached as "$(CommonApplicationData)/SysWeaver_AcmeCertificates/$(AuthApi)_$(Email)_$(DomainName)_$(Hash).pfx".
        /// </summary>
        public AcmeCertificateParams()
        {
            Filename = @"$(CommonApplicationData)/SysWeaver_AcmeCertificates/$(AuthApi)_$(Email)_$(DomainName)_$(Hash).pfx";
        }

        /// <summary>
        /// The base url for the ACME service (directory), default is the Let's Encrypt production directory.
        /// Must be an absolute uri (the provider constructor throws a UriFormatException otherwise).
        /// </summary>
//        public String AuthApi = "https://acme-staging-v02.api.letsencrypt.org/directory";
        //public String AuthApi = "https://acme-v02.api.letsencrypt.org/directory";
        //public String AuthApi = "https://api.buypass.com/acme/directory"";
        public String AuthApi = "https://acme-v02.api.letsencrypt.org/directory";

        /// <summary>
        /// Filename for the account key (PEM, not encrypted: protect it using file system permissions), variables:
        ///             $(AuthApi) = Base url of the certificated authority API.
        ///             $(Email) = Email.
        ///             $(DomainName) = Domain name.
        ///             $(Hash) = Hash of the above
        /// Can use path variables, ex:
        ///             $(CommonApplicationData) = The directory that serves as a common repository for application-specific data that is used by all users.
        ///             $(LocalApplicationData) = The directory that serves as a common repository for application-specific data that is used by the current, non-roaming user.
        ///             $(ApplicationData) = The directory that serves as a common repository for application-specific data for the current roaming user (typically settings that should be shared between systems).
        ///             $(MyPictures) = The My Pictures folder.
        ///             $(Executable) = Full path to the executable, ex: "C:\MyServices\MyService.exe"
        ///             $(ExeAppName) = Name of the executable, ex: "MyService" (this can be different from AppName)
        ///             $(ExecutableDir) = ExecutableDir, ex: "C:\MyServices"
        ///             $(ExecutableBase) = Full path to the executable, excluding it's extensions, ex: "C:\MyServices\MyService"
        ///             $(AppName) = Application name (defaults to exe app name, can be changed in config), ex: "MyService".
        ///             $(AppGuid) = A "unique" id for this process
        ///             $(AppDisplayName) = Friendly application name (defaults to de-camel cased exe app name, can be changed in config), ex: "My service".
        ///             $(MachineName) = Machine name, ex: "DESKTOP-324VHA".
        ///             $(KeyFolder) = The folder where keys are stored. ex: "C:\Keys".
        /// </summary>
        public String AccountFilename = @"$(CommonApplicationData)/SysWeaver_AcmeAccounts/$(AuthApi)_$(Email)_$(DomainName)_$(Hash).key";


        /// <summary>
        /// For certificates to be issued, files must be served using HTTP on port 80.
        /// If this is non-empty, this is a folder that is serving it's files at http://domainname/.well-known/acme-challenge/ .
        /// Otherwise this service will open a http server on port 80 (during the challenge phase only).
        /// Can use path variables, ex:
        ///             $(CommonApplicationData) = The directory that serves as a common repository for application-specific data that is used by all users.
        ///             $(LocalApplicationData) = The directory that serves as a common repository for application-specific data that is used by the current, non-roaming user.
        ///             $(ApplicationData) = The directory that serves as a common repository for application-specific data for the current roaming user (typically settings that should be shared between systems).
        ///             $(MyPictures) = The My Pictures folder.
        ///             $(Executable) = Full path to the executable, ex: "C:\MyServices\MyService.exe"
        ///             $(ExeAppName) = Name of the executable, ex: "MyService" (this can be different from AppName)
        ///             $(ExecutableDir) = ExecutableDir, ex: "C:\MyServices"
        ///             $(ExecutableBase) = Full path to the executable, excluding it's extensions, ex: "C:\MyServices\MyService"
        ///             $(AppName) = Application name (defaults to exe app name, can be changed in config), ex: "MyService".
        ///             $(AppGuid) = A "unique" id for this process
        ///             $(AppDisplayName) = Friendly application name (defaults to de-camel cased exe app name, can be changed in config), ex: "My service".
        ///             $(MachineName) = Machine name, ex: "DESKTOP-324VHA".
        ///             $(KeyFolder) = The folder where keys are stored. ex: "C:\Keys".
        /// </summary>
        public String ChallengeFolder;

        /// <summary>
        /// The name of the domain to create a certificate for , can use EnvInfo variables:
        ///             $(Executable) = Full path to the executable, ex: "C:\MyServices\MyService.exe"
        ///             $(ExeAppName) = Name of the executable, ex: "MyService" (this can be different from AppName)
        ///             $(ExecutableDir) = ExecutableDir, ex: "C:\MyServices"
        ///             $(ExecutableBase) = Full path to the executable, excluding it's extensions, ex: "C:\MyServices\MyService"
        ///             $(AppName) = Application name (defaults to exe app name, can be changed in config), ex: "MyService".
        ///             $(AppGuid) = A "unique" id for this process
        ///             $(AppDisplayName) = Friendly application name (defaults to de-camel cased exe app name, can be changed in config), ex: "My service".
        ///             $(MachineName) = Machine name, ex: "DESKTOP-324VHA".
        ///             $(KeyFolder) = The folder where keys are stored. ex: "C:\Keys".
        ///             $(AppStart) = Application start time as "yyyy-MM-hh hh:mm:ss".
        ///             $(Is64BitProcess) = "True" if the process is running as a 64-bit process, else "False"
        ///             $(OSVersion) = The version of the OS
        ///             $(Platform) = The platform, ex "WinNT", "Unix".
        /// </summary>
        public String DomainName;


        /// <summary>
        /// To create a full certificate, the intermediate certificates (public parts) must be included.
        /// This is an array of file names that should contain these certificates.
        /// Can use path variables, ex:
        ///             $(CommonApplicationData) = The directory that serves as a common repository for application-specific data that is used by all users.
        ///             $(LocalApplicationData) = The directory that serves as a common repository for application-specific data that is used by the current, non-roaming user.
        ///             $(ApplicationData) = The directory that serves as a common repository for application-specific data for the current roaming user (typically settings that should be shared between systems).
        ///             $(MyPictures) = The My Pictures folder.
        ///             $(Executable) = Full path to the executable, ex: "C:\MyServices\MyService.exe"
        ///             $(ExeAppName) = Name of the executable, ex: "MyService" (this can be different from AppName)
        ///             $(ExecutableDir) = ExecutableDir, ex: "C:\MyServices"
        ///             $(ExecutableBase) = Full path to the executable, excluding it's extensions, ex: "C:\MyServices\MyService"
        ///             $(AppName) = Application name (defaults to exe app name, can be changed in config), ex: "MyService".
        ///             $(AppGuid) = A "unique" id for this process
        ///             $(AppDisplayName) = Friendly application name (defaults to de-camel cased exe app name, can be changed in config), ex: "My service".
        ///             $(MachineName) = Machine name, ex: "DESKTOP-324VHA".
        ///             $(KeyFolder) = The folder where keys are stored. ex: "C:\Keys".
        /// </summary>
        public String[] ImportCertFiles;

        /// <summary>
        /// The minimum valid hours for a cached certificate, the cached certificate is renewed if there is less than this many hours left before expiration.
        /// Values below 2 are clamped to 2, and the effective value is at least the effective <see cref="RenewBeforeExpirationHours"/>.
        /// </summary>
        public int MinValidHours = 3 * 24;

        /// <summary>
        /// Notify that a new certificate will have to be created this many hours before expiration (the certificate is dropped and OnChanged is raised).
        /// The effective value is at least half of <see cref="MinValidHours"/>.
        /// </summary>
        public int RenewBeforeExpirationHours = 48;

        /// <summary>
        /// After a failed attempt to get a new certificate, no new attempt is made for this many minutes (doubled for every failure in a row, up to <see cref="RetryMaxMinutes"/>).
        /// When the certificate authority reports a rate limit, the time it gives is used instead (or at least an hour if no time is given).
        /// Values below 1 are clamped to 1.
        /// </summary>
        public int RetryMinMinutes = 5;

        /// <summary>
        /// The maximum number of minutes between attempts to get a new certificate after failures (not applied to a rate limit time given by the certificate authority).
        /// The effective value is at least <see cref="RetryMinMinutes"/>.
        /// </summary>
        public int RetryMaxMinutes = 6 * 60;
    }
}