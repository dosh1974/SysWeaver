using System;

// https://github.com/SimpleStack/simplestack.orm



namespace SysWeaver
{
    /// <summary>
    /// Application wide settings (name, description, language and thread pool sizes), typically loaded from the application config file
    /// and applied once at startup (see <see cref="AppInfo"/>).
    /// </summary>
    public sealed class AppInfoParams
    {
        /// <summary>
        /// The name of the application (can be used for file names etc)
        /// </summary>
        public String AppName;

        /// <summary>
        /// The display name of the application (can be used for texts etc, displayed to end users)
        /// </summary>
        public String AppDisplayName;

        /// <summary>
        /// The description of the application
        /// </summary>
        public String AppDescription;

        /// <summary>
        /// The version of the application (build / deployment), shown to users (ex: on the home page) and stored in <see cref="EnvInfo.AppVersion"/>.
        /// Optional: null or empty uses the version of the executable (<see cref="EnvInfo.ExeAppVersion"/>, the informational version of the entry assembly).
        /// Supports <see cref="PathTemplate"/> variables, so a deployment can set it, ex: "2.4.1 (2026-10-19)".
        /// </summary>
        public String AppVersion;

        /// <summary>
        /// A seed (changes the automatically generated logo), stored in <see cref="EnvInfo.AppSeed"/>
        /// </summary>
        public int AppSeed;

        /// <summary>
        /// The default language to use, system should try to localize according to this.
        /// The two letter ISO 639-1 language code of the language, ex: "en", "es", "de".
        /// Can optionally have an ISO 3166 Alpha 2 country code appended, ex: "en-GB", "en-US", "es-MX", "es-ES".
        /// </summary>
        public String AppLanguage = "en-US";

        /// <summary>
        /// Optional: the name of the data protection secret (SysWeaver.Security.DataProtection.GetConfigured) that protects shared data, ex: the user names, e-mail addresses and phone numbers of a user database.
        /// This is NOT the secret, only a name: the secret is always random, created on first use and stored sealed (machine bound, see SealedValue) in the shared key value store of this computer (KeyValueStore.AllShared)
        /// as "SysWeaver.DataProtection.Secret.[name]", so applications on this computer that use the same name share the secret.
        /// To share data with another computer, export the secret (ex: the user manager's GetDataProtectionSecret) and import it there with the same name (SwUpgradeSecret).
        /// Only letters, digits, '.', '_' and '-' are allowed.
        /// null (the default) uses the secret of the application on this computer (KeyValueStore.AllApp).
        /// Ignored if <see cref="DataProtectionSecretFile"/> is set.
        /// IMPORTANT: without the secret the protected values can't be read or found, keep a backup.
        /// </summary>
        public String DataProtectionSecret;

        /// <summary>
        /// Optional: a file that holds the NAME of the data protection secret (see <see cref="DataProtectionSecret"/>, the first non comment line), ex: "$(KeyFolder)\HypnosUsers_DataProtection.txt".
        /// The file is created with a new random name if it doesn't exist. Takes precedence over <see cref="DataProtectionSecret"/>.
        /// A file that contains a secret instead of a name is refused, "SwUpgradeSecret [file] [name]" stores such a secret under the name and writes the name to the file.
        /// IMPORTANT: without the secret the protected values can't be read or found, keep a backup.
        /// </summary>
        public String DataProtectionSecretFile;



        /// <summary>
        /// Specify the minimum number of thread pool worker threads (see <see cref="System.Threading.ThreadPool.SetMinThreads(int, int)"/>).
        /// 0 = Use default.
        /// greater than 0 = Use the maximum of the default and this value (the minimum is never lowered below the default).
        /// less than  0 = Use the maximum of the default and the number of CPU cores multiplied by the absolute value of this number as a percentage.
        /// Ex: -200 = Max(default, (coreCount * 200) / 100)
        /// </summary>
        public int ThreadPoolWorkerThreads = -200;


        /// <summary>
        /// Specify the minimum number of thread pool IO completion threads (see <see cref="System.Threading.ThreadPool.SetMinThreads(int, int)"/>).
        /// 0 = Use default.
        /// greater than 0 = Use the maximum of the default and this value (the minimum is never lowered below the default).
        /// less than  0 = Use the maximum of the default and the number of CPU cores multiplied by the absolute value of this number as a percentage.
        /// Ex: -200 = Max(default, (coreCount * 200) / 100)
        /// </summary>
        public int ThreadPoolIoThreads = -50;
    }


}
