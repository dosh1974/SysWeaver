using System;

namespace SysWeaver.Db.Explorer
{
    /// <summary>
    /// The parameters of the <see cref="DbExplorerService"/>.
    /// </summary>
    public sealed class DbExplorerParams
    {
        /// <summary>
        /// The roles that may use the explorer (comma separated tokens): the menu item and every api.
        /// null = anyone, also without signing in: everyone that can reach the server can read the databases (a developer machine only).
        /// "" = any signed in user.
        /// </summary>
        public String Auth = Roles.Admin;

        /// <summary>
        /// The most connections to the database server per explored service (and per other schema that is shown).
        /// </summary>
        public int MaxPoolSize = 4;

        /// <summary>
        /// The time limit of one statement, in seconds.
        /// </summary>
        public int TimeoutSeconds = 10;
    }
}
