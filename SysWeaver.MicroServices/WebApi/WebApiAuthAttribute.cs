using System;


namespace SysWeaver.MicroService
{
    /// <summary>
    /// Put this attribute on a type or method to specify the auth required
    /// </summary>
    [AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct | AttributeTargets.Method, AllowMultiple = false)]
    public sealed class WebApiAuthAttribute : Attribute
    {

        /// <summary>
        /// Put this attribute on a type or method to specify the auth required
        /// </summary>
        /// <param name="auth">The auth required for API's on this type or for this method.\nnull = No auth required.\n"" or "*" = Auth required, but no specific access token is required (API keys need the "*" token)\nComma separated list of required access tokens (one is needed), "*" in the list means any authenticated user, ex: "Service,*".</param>
        public WebApiAuthAttribute(String auth = "")
        {
            Auth = auth;
        }

        /// <summary>
        /// The auth required (null = none, "" or "*" = any authenticated user (API keys need the "*" token), else comma separated access tokens where "*" is any authenticated user)
        /// </summary>
        public readonly String Auth;
    }

}
