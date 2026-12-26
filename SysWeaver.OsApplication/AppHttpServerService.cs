using System;
using System.Collections.Generic;
using SysWeaver.Auth;
using SysWeaver.MicroService;
using SysWeaver.Net;
using SysWeaver.Security;
using SysWeaver.Translation;

namespace SysWeaver.OsApplication
{
    /// <summary>
    /// Micro service that runs an <see cref="AppHttpServer"/> (no listener, the embedded browser of the application is the only client) wired to the service manager
    /// (see <see cref="HttpServerServiceBase{S, P}"/>).
    /// <see cref="AppLoader"/> creates it when the manifest has no http server, it can also be put in the manifest (to set its parameters).
    /// </summary>
    [IsMicroService]
    [OptionalDep<AuthManager>]
    public sealed class AppHttpServerService : HttpServerServiceBase<AppHttpServer, AppHttpServerParams>
    {
        /// <summary>
        /// Create the server
        /// </summary>
        /// <param name="manager">The service manager</param>
        /// <param name="p">The parameters, null for the defaults</param>
        public AppHttpServerService(ServiceManager manager, AppHttpServerParams p = null)
            : base(manager, p)
        {
        }

        /// <summary>
        /// The server
        /// </summary>
        public AppHttpServer AppServer => Server;

        protected override AppHttpServer Create(out Type paramType, out String instanceName, out Func<bool> start, Dictionary<String, ICertificateProvider> certs, AuthManager auth, IFirewallHandler firewallHandler)
        {
            var p = Params;
            var m = Manager;
            paramType = typeof(AppHttpServerParams);
            instanceName = p.InstanceName;
            start = null;
            return new AppHttpServer(m, m.TryGet<ITranslator>(p.TranslatorInstance), m.TryGet<IApiAuditService>(p.AuditInstance), auth, p);
        }
    }
}
