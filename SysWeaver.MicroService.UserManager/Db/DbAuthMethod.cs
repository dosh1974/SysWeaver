using System;
using SysWeaver.Db;

namespace SysWeaver.MicroService.Db
{
    /// <summary>
    /// Base class for the ways that a user can sign in (passwords and passkeys)
    /// </summary>
    /// <remarks>No key member here: each derived class has a single key column, so no key order over the hierarchy is needed</remarks>
    public abstract class DbAuthMethod
    {

        /// <summary>
        /// The user id that this auth method belongs to
        /// </summary>
        [DbIndex]
        public long UserId { get; set; }

        /// <summary>
        /// When the auth method was created
        /// </summary>
        // MIGRATION: default(DateTime) is rejected on write now (old: stored 0001-01-01); every insert must set it
        [DbIndex]
        [DbPrecision(0)]   // MIGRATION: the legacy column type of the old DbSimpleStack (no DDL needed on existing tables, new tables get the same type)
        public DateTime Created { get; set; }

        /// <summary>
        /// The time when the auth method was last sucessfully used to login a user
        /// </summary>
        // MIGRATION: default(DateTime) is rejected on write now (old: stored 0001-01-01); every insert / update must set it
        [DbIndex]
        [DbPrecision(0)]   // MIGRATION: the legacy column type of the old DbSimpleStack (no DDL needed on existing tables, new tables get the same type)
        public DateTime LastUsed { get; set; }

    }


}
