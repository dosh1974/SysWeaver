using System;

namespace SysWeaver.MicroService
{
    /// <summary>
    /// Optional parameters of the <see cref="WebMenuService"/>
    /// </summary>
    public sealed class WebMenuParams
    {
        /// <summary>
        /// Menu items that are never added, ex: the items of a shared service that don't belong in this server's menu.
        /// A pattern is an item id ("A/B/C"; * and ? are wildcards, case sensitive), optionally prefixed by the menu name and a colon
        /// ("Default:AllTasks"); without a menu it applies to every menu. Excluding a folder ("Debug") doesn't exclude its children ("Debug/*").
        /// </summary>
        public String[] Exclude;
    }
}
