using System;

namespace SysWeaver.ExchangeRate
{
    /// <summary>
    /// Parameters for the <see cref="ExchangeRateService"/>
    /// </summary>
    public sealed class ExchangeRateParams
    {
        /// <summary>
        /// Optionally specify where to store exchange rates on disc.
        /// Can use variables.
        /// Some common folder variables:
        ///             $(CommonApplicationData) = The directory that serves as a common repository for application-specific data that is used by all users.
        ///             $(LocalApplicationData) = The directory that serves as a common repository for application-specific data that is used by the current, non-roaming user.
        ///             $(ApplicationData) = The directory that serves as a common repository for application-specific data for the current roaming user (typically settings that should be shared between systems).
        ///             $(MyPictures) = The My Pictures folder.
        /// Env info variables:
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
        public String CacheFolder;


        /// <summary>
        /// Auth required to use the API's
        /// </summary>
        public String Auth = "Service, Admin, Ops";

        /// <summary>
        /// Can contain a map for some fictive symbol to a real symbol.
        /// Ex: "NLE=SLL".
        /// Defaults to "NLE=SLL".
        /// </summary>
        public String[] OldToNewRateMap = [
            "NLE=SLL"
            ];
    }

}
