using System.Threading.Tasks;

namespace SysWeaver.Auth
{
    public sealed partial class SimpleAuthorizer
    {
        static readonly Task<UserProfileFacts> BuiltInFacts = Task.FromResult(new UserProfileFacts { Kind = "Built-in user" });

        /// <summary>
        /// The users of a simple authorizer are users of the server configuration (or stored at run time by an administrator): "Built-in user"
        /// </summary>
        /// <param name="auth">A user of this authorizer</param>
        /// <returns>The facts</returns>
        public override Task<UserProfileFacts> GetProfileFactsAsync(Authorization auth) => BuiltInFacts;
    }
}
