using System;

namespace SysWeaver.Db
{
    /// <summary>
    /// The statements that collect the results (affected rows, generated id) of several writes of one batch in a session variable and return them
    /// as one text "mark,affected,id,affected,id,...": a result set per write costs the connector several packets and an async read each, a SET is
    /// one OK packet it skips. Immutable, one instance per dialect kind (compared by reference).
    /// </summary>
    internal sealed class DbBatchCollect
    {
        /// <summary>
        /// After the first write of a group: start with the mark (one parameter) and its result
        /// </summary>
        public String First { get; init; }

        /// <summary>
        /// After a write in the middle of a group: append its result
        /// </summary>
        public String Next { get; init; }

        /// <summary>
        /// After the last write of a group: a select of the collected results and its result
        /// </summary>
        public String Last { get; init; }

        /// <summary>
        /// After the only write of a group: a select of the mark (one parameter) and its result
        /// </summary>
        public String Only { get; init; }

        /// <summary>
        /// A select of what is collected (after a failure: the results of the writes before the one that failed)
        /// </summary>
        public String Read { get; init; }

#if DEBUG
        /// <summary>
        /// Debug only: the first statement
        /// </summary>
        public override String ToString() => First;
#endif//DEBUG
    }
}
