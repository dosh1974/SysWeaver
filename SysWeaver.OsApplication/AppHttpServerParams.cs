using System;
using SysWeaver.Net;

namespace SysWeaver.OsApplication
{
    /// <summary>
    /// Parameters of <see cref="AppHttpServer"/> (and <see cref="AppHttpServerService"/>): the server parameters plus the origin it serves.
    /// </summary>
    public sealed class AppHttpServerParams : HttpServerBaseParams
    {
        public override string ToString() =>
            String.Concat(
                base.ToString(), ", ",
                nameof(Origin), ": ", Origin.ToQuoted(), ", ",
                nameof(InstanceName), ": ", InstanceName.ToQuoted());

        /// <summary>
        /// The origin the embedded browser uses for the application, ex: "https://myapp.localhost/".
        /// Never resolved or connected to: the browser hands every request for it to the server (no port is opened).
        /// The browser keeps cookies and local storage per origin, so keep it the same between versions.
        /// If null "https://[name].localhost/" is used, where name is the application name (letters, digits and '-').
        /// </summary>
        public String Origin;

        /// <summary>
        /// The name of the translator service instance to use (null for the default)
        /// </summary>
        public String TranslatorInstance;

        /// <summary>
        /// The name of the api audit service instance to use (null for the default)
        /// </summary>
        public String AuditInstance;

        /// <summary>
        /// An optional name of this instance
        /// </summary>
        public String InstanceName;

        /// <summary>
        /// The default origin of an application: "https://[name].localhost/"
        /// </summary>
        /// <param name="appName">The application name</param>
        /// <returns>The origin</returns>
        public static String DefaultOrigin(String appName)
        {
            var sb = new System.Text.StringBuilder();
            foreach (var c in (appName ?? "").ToLowerInvariant())
            {
                if (((c >= 'a') && (c <= 'z')) || ((c >= '0') && (c <= '9')))
                    sb.Append(c);
                else if ((sb.Length > 0) && (sb[sb.Length - 1] != '-'))
                    sb.Append('-');
            }
            var n = sb.ToString().Trim('-');
            if (n.Length == 0)
                n = "app";
            if (n.Length > 63)
                n = n.Substring(0, 63).Trim('-');
            return "https://" + n + ".localhost/";
        }
    }
}
