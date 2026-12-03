using System;

namespace SysWeaver.Data
{
    /// <summary>
    /// What a table row action does to its row's item, declared by the server (see <see cref="TableDataActionsFullAttribute"/>).
    /// The web client never guesses this from the words of the action's text or tool tip, so rewording or translating them never
    /// changes the behaviour (G47).
    /// </summary>
    [Flags]
    public enum TableDataActionFlags
    {
        /// <summary>
        /// The row's item stays: after the action succeeded the row is re-read and offers its actions again (ex: Force password reset, Disable, Enable, Reset).
        /// </summary>
        None = 0,
        /// <summary>
        /// The action ends or removes the row's item (ex: Delete, Kill, End session, Withdraw invitation): after it succeeded the web table keeps the row
        /// in its place, muted and without actions, until the user refreshes, and does not offer the action again.
        /// </summary>
        Final = 1,
        /// <summary>
        /// A main action of the row (ex: Stop and Start of a service): when a row has two or more actions the web table shows the first main action that can
        /// be used on the row (its link is not empty on that row), else the first main action (disabled), as the button next to the row menu, even when it
        /// looks destructive, and the row menu then lists all the row's actions (the button is a shortcut, the menu is the same on every row).
        /// Give several actions this flag to let the row's state pick the button, ex: Stop on a running service, Start on a stopped one.
        /// </summary>
        Main = 2,
    }


}
