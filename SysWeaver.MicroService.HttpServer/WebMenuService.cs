using SysWeaver.Docs;
using SysWeaver.Net;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using SysWeaver.Translation;
using SysWeaver.Auth;

namespace SysWeaver.MicroService
{
    /// <summary>
    /// Micro service that builds the web menus (Api/application/GetMenu) from the [WebMenu*] attributes on the service classes and on the published API methods
    /// (also of services and APIs added later; items are not removed when a service or API is removed).
    /// Each item is filtered by the session's auth, NoUser and an optional dynamic method. Needs the API module, so it must come after <see cref="ApiHttpServerService"/>.
    /// </summary>
    [IsMicroService]
    [RequiredDep<ApiHttpServerModule>]
    [WebApiUrl("application")]
    public sealed class WebMenuService : IDisposable
    {

        public override string ToString()
        {
            var rs = Menus;
            var r = rs.Count;
            return String.Concat(r, r == 1 ? " menu: " : " menues: ", String.Join(", ", rs.Keys.Select(x => x.ToQuoted())));
        }

        /// <summary>
        /// Add the menu items of the published APIs and of the registered services, and follow later changes.
        /// </summary>
        /// <param name="manager">The service manager</param>
        /// <param name="p">Optional parameters (items to exclude)</param>
        public WebMenuService(ServiceManager manager, WebMenuParams p = null)
        {
            Manager = manager;
            Exclude = (p?.Exclude ?? []).Select(x => x?.Trim()).Where(x => !String.IsNullOrEmpty(x)).ToArray();
            var api = manager.Get<ApiHttpServerModule>();
            Api = api;
            if (api != null)
            {
                foreach (var a in api.Apis)
                    TryAddApi(a);
                api.OnApiAdded += TryAddApi;
                api.OnApiRemoved += TryRemoveApi;
            }
            foreach (var i in manager.OrderedUniqueInstances)
                TryAddInstance(i, null);
            manager.OnServiceAdded += TryAddInstance;
            manager.OnServiceRemoved += TryRemoveInstance;
        }

        public void Dispose()
        {
            Manager.OnServiceRemoved -= TryRemoveInstance;
            Manager.OnServiceAdded -= TryAddInstance;
            var api = Api;
            if (api != null)
            {
                api.OnApiRemoved -= TryRemoveApi;
                api.OnApiAdded -= TryAddApi;
            }
        }

        void TryAddApi(IApiHttpServerEndPoint api)
        {
            var m = api.MethodInfo;
            var a = m.GetCustomAttributes(typeof(WebMenuAttribute), true);
            if (a.Length <= 0)
                return;
            var mid = m.Name;
            var mname = StringTools.RemoveCamelCase(mid);
            var authS = api.Auth;
            var auth = authS == null ? null : String.Join(',', authS);
            foreach (WebMenuAttribute attr in a)
            {
                var type = attr.Type;
                var id = attr.Id;
                if (String.IsNullOrEmpty(id))
                    id = "{0}";
                id = String.Format(id, mid);
                var name = attr.Name;
                if (String.IsNullOrEmpty(name))
                    name = "{0}";
                name = String.Format(name, mname);
                var title = attr.Title;
                if (title != null)
                    title = String.Format(title, mname, mid);
                else
                    title = m.XmlDoc().ToTitle();
                var aa = auth;
                if (attr.Auth == null)
                {
                    if (attr.NoUser)
                        aa = null;
                }else
                {
                    aa = attr.Auth;
                }
                var adata = attr.Data;
                if (adata != null)
                    adata = String.Format(adata, api.Uri);
                switch (type)
                {
                    case WebMenuItemTypes.Table:
                        SetItem(api.Instance, attr.Menu, id, type, name, adata ?? api.Uri, title, attr.IconClass, aa, attr.Order, attr.NoUser, attr.Dynamic, api);
                        break;
                    case WebMenuItemTypes.Chart:
                        SetItem(api.Instance, attr.Menu, id, type, name, adata ?? api.Uri, title, attr.IconClass, aa, attr.Order, attr.NoUser, attr.Dynamic, api);
                        break;
                    default:
                        throw new Exception("Can't add " + type + " types to API's");
                }
            }
        }



        void TryRemoveApi(IApiHttpServerEndPoint api)
        {
            if (api.MethodInfo.IsDefined(typeof(WebMenuAttribute), true))
                RemoveOwner(api);
        }

        /// <summary>
        /// Remove the items that an owner (a service instance or an api end point, see <see cref="SetItem"/>) declared, unless another owner
        /// declared them too. Before 2026-11-28 the items of removed services stayed in the menus (linking to pages and apis that were gone).
        /// Folders added for a missing parent stay, but are hidden when they have no children. A cached menu (GetMenu's request cache) can
        /// still show the item for up to a minute.
        /// </summary>
        /// <param name="owner">The owner</param>
        /// <returns>The number of items removed</returns>
        public int RemoveOwner(Object owner)
        {
            if (owner == null)
                return 0;
            int n = 0;
            Predicate<Object> isOwner = x => ReferenceEquals(x, owner);
            foreach (var m in Menus)
            {
                var items = m.Value.Items;
                foreach (var kv in items)
                {
                    var item = kv.Value;
                    bool remove;
                    lock (item)
                    {
                        var o = item.Owners;
                        if (o.RemoveAll(isOwner) <= 0)
                            continue;
                        remove = o.Count <= 0;
                    }
                    if (remove && items.TryRemove(kv))
                        ++n;
                }
            }
            return n;
        }

        void TryAddInstance(Object inst, ServiceInfo info)
        {
            var t = inst.GetType();
            var a = t.GetCustomAttributes(typeof(WebMenuAttribute), true);
            if (a.Length <= 0)
                return;

            var mid = t.Name;
            var mname = StringTools.RemoveCamelCase(mid);
            foreach (WebMenuAttribute attr in a)
            {
                var type = attr.Type;
                var id = attr.Id;
                if (String.IsNullOrEmpty(id))
                    id = "{0}";
                id = String.Format(id, mid);
                var name = attr.Name;
                if (String.IsNullOrEmpty(name))
                    name = "{0}";
                name = String.Format(name, mname);
                var title = attr.Title;
                if (title != null)
                    title = String.Format(title, mname, mid);
                else
                    title = t.XmlDoc().ToTitle();
                switch (type)
                {
                    case WebMenuItemTypes.Path:
                        SetItem(inst, attr.Menu, id, type, name, null, title, attr.IconClass, null, attr.Order, false, attr.Dynamic);
                        break;
                    case WebMenuItemTypes.Embedded:
                    case WebMenuItemTypes.Link:
                    case WebMenuItemTypes.LinkExternal:
                    case WebMenuItemTypes.Js:
                    case WebMenuItemTypes.Table:
                        SetItem(inst, attr.Menu, id, type, name, attr.Data, title, attr.IconClass, attr.Auth, attr.Order, attr.NoUser, attr.Dynamic);
                        break;
                    default:
                        throw new Exception("Can't add " + type + " types to API's");
                }
            }
        }

        void TryRemoveInstance(Object inst, ServiceInfo info)
        {
            RemoveOwner(inst);
        }


        readonly ServiceManager Manager;
        readonly ApiHttpServerModule Api;
        readonly String DefaultMenu = "Default";

        /// <summary>
        /// The patterns of the items that are never added (<see cref="WebMenuParams.Exclude"/>)
        /// </summary>
        readonly String[] Exclude;

        /// <summary>
        /// True if an item is excluded by <see cref="WebMenuParams.Exclude"/>: a pattern is an item id ("A/B/C"; * and ? are wildcards, case sensitive),
        /// optionally prefixed by the menu and a colon ("Default:AllTasks"); without a menu it applies to every menu.
        /// </summary>
        /// <param name="menu">The menu</param>
        /// <param name="id">The item id</param>
        /// <returns>True to skip the item</returns>
        bool IsExcluded(String menu, String id)
        {
            var ex = Exclude;
            if (ex.Length <= 0 || id == null)
                return false;
            foreach (var p in ex)
            {
                var pat = p;
                var c = pat.IndexOf(':');
                if (c >= 0)
                {
                    if (!String.Equals(pat.Substring(0, c), menu, StringComparison.Ordinal))
                        continue;
                    pat = pat.Substring(c + 1);
                }
                if (Wildcard.Match(id, pat, true))
                    return true;
            }
            return false;
        }

        /// <summary>
        /// The parent path of a menu item id ("A/B/C" -> "A/B")
        /// </summary>
        /// <param name="name">The item id</param>
        /// <returns>The parent id, null for a root item</returns>
        public static String GetParent(String name)
        {
            var i = name.LastIndexOf('/');
            if (i < 0)
                return null;
            return name.Substring(0, i);
        }


        /// <summary>
        /// Split a menu item id into the parent path and the last part ("A/B/C" -> "A/B" and "C")
        /// </summary>
        /// <param name="parent">The parent id, null for a root item</param>
        /// <param name="name">The item id</param>
        /// <returns>The last part of the id</returns>
        public static String GetId(out String parent, String name)
        {
            var i = name.LastIndexOf('/');
            if (i < 0)
            {
                parent = null;
                return name;
            }
            parent = name.Substring(0, i);
            return name.Substring(i + 1);
        }

        /// <summary>
        /// Add or update a menu item (null values keep the current value); missing parent items are added as folders (Path items, removed from a menu when they get no children).
        /// </summary>
        /// <param name="instance">The instance that declares the item (used to call an instance dynamic method)</param>
        /// <param name="menu">The menu to add the item to, null for "Default"</param>
        /// <param name="id">The item id, the path in the menu ("A/B/C")</param>
        /// <param name="type">The item type</param>
        /// <param name="name">The display name</param>
        /// <param name="data">Type dependent data, typically an url</param>
        /// <param name="title">The tool tip</param>
        /// <param name="iconClass">The icon class name</param>
        /// <param name="auth">The required auth tokens (comma separated), null for no requirement</param>
        /// <param name="order">The sort order among the siblings (then by name)</param>
        /// <param name="noUserRequired">True to only show the item when there is no user</param>
        /// <param name="dynamic">Optional "[Type.]Method" returning Task&lt;bool&gt; that decides per request if the item is shown (and can change it), see DynSigs for the accepted signatures</param>
        /// <param name="owner">What declared the item (removed with <see cref="RemoveOwner"/>), null for <paramref name="instance"/>; an item without an owner stays</param>
        /// <exception cref="Exception">The dynamic type or method isn't found</exception>
        public void SetItem(Object instance, String menu, String id, WebMenuItemTypes? type, String name, String data, String title, String iconClass, String auth, float order, bool noUserRequired, String dynamic, Object owner = null)
        {
            menu = menu ?? DefaultMenu;
            if (IsExcluded(menu, id))
                return;
            var ms = Menus;
            if (!ms.TryGetValue(menu, out var m))
            {
                m = new Menu();
                if (!ms.TryAdd(menu, m))
                    m = ms[menu];
            }
            var items = m.Items;
            if (!items.TryGetValue(id, out var item))
            {
                item = new Item();
                if (!items.TryAdd(id, item))
                    item = items[id];
            }
            lock (item)
            {
                if (type != null)
                    item.Type = type ?? WebMenuItemTypes.Path;
                if (name != null)
                    item.Name = name;
                if (data != null)
                    item.Data = data;
                if (title != null)
                    item.Title = title;
                if (iconClass != null)
                    item.IconClass = iconClass;
                if (auth != null)
                    item.Auth = auth;
                item.Order = order;
                item.NoUser = noUserRequired;
                owner ??= instance;
                if ((owner != null) && !item.Owners.Exists(x => ReferenceEquals(x, owner)))
                    item.Owners.Add(owner);
                if (dynamic != null)
                {
                    var p = dynamic.Split('.');
                    var pl = p.Length - 1;
                    Type dtype;
                    if (pl > 0)
                    {
                        var dtypen = String.Join('.', p, 0, pl);
                        dtype = TypeFinder.Get(dtypen);
                        if (dtype == null)
                            throw new Exception("Can't find type " + dtypen.ToQuoted());
                    }else
                    {
                        dtype = instance.GetType();
                    }
                    var methodName = p[pl];
                    //  The first accepted signature that the type has (see DynSigs), returning Task<bool> (show / hide) or Task<WebMenuItem[]> (replace with any number of items)
                    MethodInfo method = null;
                    Type[] args = null;
                    foreach (var types in DynSigs)
                    {
                        method = dtype.GetMethod(methodName, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance, types);
                        if ((method != null) && ((method.ReturnType == typeof(Task<Boolean>)) || (method.ReturnType == typeof(Task<WebMenuItem[]>))))
                        {
                            args = types;
                            break;
                        }
                    }
                    if (args == null)
                        throw new Exception("No method named " + methodName.ToQuoted() + " with the signature " + DynSigText + " found in the type " + dtype.FullName.ToQuoted());
                    var target = method.IsStatic ? null : instance;
                    if (method.ReturnType == typeof(Task<WebMenuItem[]>))
                    {
                        item.Dynamic = null;
                        item.DynamicItems = GetDynamic<WebMenuItem[]>(method, target, args);
                    }
                    else
                    {
                        item.DynamicItems = null;
                        item.Dynamic = GetDynamic<bool>(method, target, args);
                    }
                }
            }
            for (; ;)
            { 
                id = GetParent(id);
                if (id == null)
                    break;
                if (items.TryGetValue(id, out item))
                    break;
                name = GetId(out var p, id);
                item = new Item
                {
                    Name = StringTools.RemoveCamelCase(name),
                    Order = -1,
                };
                if (!items.TryAdd(id, item))
                    break;
            }
        }

        /// <summary>
        /// Get a function that calls a dynamic menu item method.
        /// </summary>
        /// <param name="method">The method</param>
        /// <param name="target">The instance to call it on, null for a static method</param>
        /// <param name="args">The parameter types of the method, one of <see cref="DynSigs"/></param>
        static Func<HttpServerRequest, WebMenuItem, Task<T>> GetDynamic<T>(MethodInfo method, Object target, Type[] args)
        {
            var isAuth = args[0] == typeof(Authorization);
            if (args.Length > 1)
            {
                if (!isAuth)
                    return method.CreateDelegate<Func<HttpServerRequest, WebMenuItem, Task<T>>>(target);
                var authItem = method.CreateDelegate<Func<Authorization, WebMenuItem, Task<T>>>(target);
                return (req, item) => authItem(req.Session.Auth, item);
            }
            if (isAuth)
            {
                var auth = method.CreateDelegate<Func<Authorization, Task<T>>>(target);
                return (req, item) => auth(req.Session.Auth);
            }
            var request = method.CreateDelegate<Func<HttpServerRequest, Task<T>>>(target);
            return (req, item) => request(req);
        }

        /// <summary>
        /// The accepted signatures (parameter types) of a dynamic menu item method, in the order they are looked for: (HttpServerRequest, WebMenuItem), (Authorization, WebMenuItem), (HttpServerRequest), (Authorization).
        /// The method returns Task&lt;bool&gt; (true to show the item, it may change the item), or Task&lt;WebMenuItem[]&gt; to replace the item
        /// (a template) with any number of items (none to hide it) per request, ex: one item per external login. The returned items are siblings
        /// of the template (the same parent, sorted with the template's order, then by name), their ids must be unique among the siblings
        /// (no '/'), they can't have children (other items can't be added under them).
        /// </summary>
        static readonly Type[][] DynSigs =
        [
            [typeof(HttpServerRequest), typeof(WebMenuItem)],
            [typeof(Authorization), typeof(WebMenuItem)],
            [typeof(HttpServerRequest)],
            [typeof(Authorization)],
        ];
        static String DynSigText => String.Join(" or ", DynSigs.Select(s => String.Concat(typeof(Task<Boolean>), " (or ", typeof(Task<WebMenuItem[]>), ") Method(", String.Join(", ", s.Select(x => x.ToString())), ')')));


        /// <summary>
        /// Get a menu, with the items the session may see
        /// </summary>
        /// <param name="menu">The menu to retrieve, null for "Default"; several comma separated menus are merged</param>
        /// <param name="context">Automatically populated by the request handler, don't use</param>
        /// <returns>The menu, null if a menu isn't found or has no items</returns>
        [WebApi]
        [WebApiClientCache(1)]
        [WebApiRequestCache(60)]
        [WebApiCompression("br:Best, deflate:Best, gzip:Best")]
        public async Task<WebMenu> GetMenu(String menu, HttpServerRequest context)
        {
            menu = menu ?? DefaultMenu;
            var author = context?.Session?.Auth;
            List<KeyValuePair<String, Item>> items = new();
            foreach (var x in menu.Split(','))
            {

                if (!Menus.TryGetValue(x.Trim(), out var m))
                    return null;
                var its = m.Items.ToList();
                its.Sort((a, b) => a.Key.CompareTo(b.Key));
                foreach (var y in its)
                    items.Add(y);
            }
            var itemCount = items.Count;
            if (itemCount == 0) 
                return null;
            BuildItem root = new BuildItem(new WebMenuItem(), 0);
            Dictionary<String, BuildItem> nodes = new (StringComparer.Ordinal);
            for (int i = 0; i < itemCount; ++ i)
            {
                var item = items[i];
                var val = item.Value;
            //  Make sure auth is there
                var auth = val.Auth;
                if (auth != null)
                {
                    if (author == null)
                        continue;
                    if (!author.IsValid(RequiredTokensCache.Get(ref val.AuthTokens, auth)))
                        continue;
                }
            //  May not return item if there is no user
                if (val.NoUser)
                {
                    if (author != null)
                        continue;
                }
            //  Get name and parent
                var id = GetId(out var parentId, item.Key);
                var parentNode = root;
                if ((parentId != null) && !nodes.TryGetValue(parentId, out parentNode))
                    continue;
                //  A template that is replaced by any number of items (siblings, they can't have children)
                if (val.DynamicItems != null)
                {
                    var dits = await val.GetItems(id, context).ConfigureAwait(false);
                    if (dits != null)
                        foreach (var x in dits)
                            if (x != null)
                                parentNode.Children.Add(new BuildItem(x, val.Order));
                    continue;
                }
                var dit = await val.Get(id, context).ConfigureAwait(false);
                if (dit == null)
                    continue;
                var newItem = new BuildItem(dit, val.Order);
                nodes[item.Key] = newItem;
                parentNode.Children.Add(newItem);
            }
            root.Keep();
            var ritems = root.Item.Children;
            return new WebMenu
            {
                RootUri = context?.Prefix,
                Items = ritems,
            };
        }

        readonly ConcurrentDictionary<String, Menu> Menus = new (StringComparer.Ordinal);
        sealed class Menu
        {
            public readonly ConcurrentDictionary<String, Item> Items = new (StringComparer.Ordinal);
        }


        sealed class BuildItem
        {
#if DEBUG
            public override string ToString() => Item?.ToString();
#endif//DEBUG
            public BuildItem(WebMenuItem i, float order)
            {
                Item = i;
                Order = order;
            }
            public readonly WebMenuItem Item;
            public readonly List<BuildItem> Children = new ();
            public readonly float Order;

            public bool Keep()
            {
                var items = Children;
                var il = items.Count;
                int o = 0;
                for (int i = 0; i < il; ++ i)
                {
                    var item = items[i];
                    if (!items[i].Keep())
                        continue;
                    items[o] = item;
                    ++o;
                }
                if (o != il)
                    items.RemoveRange(o, il - o);
                if (o <= 0)
                    return Item.Type != WebMenuItemTypes.Path;
                if (o > 1)
                    items.Sort((a, b) =>
                    {
                        var ci = a.Order.CompareTo(b.Order);
                        if (ci != 0)
                            return ci;
                        return a.Item.Name.CompareTo(b.Item.Name);
                    });
                Item.Children = items.Select(x => x.Item).ToArray();
                return true;
            }


        }

        sealed class Item
        {
#if DEBUG
            public override string ToString() => String.Concat('"', Name, "\" ", Type, " \"", Data, '"', String.IsNullOrEmpty(IconClass) ? "" : String.Join(IconClass, " (Icon: ", ')'), String.IsNullOrEmpty(Title) ? "" : String.Join(Title, " (Title: ", ')'));
#endif//DEBUG
            /// <summary>
            /// The type of the item
            /// </summary>
            public WebMenuItemTypes Type;
            /// <summary>
            /// Title (tool tip)
            /// </summary>
            public String Title;
            /// <summary>
            /// Class name for an icon
            /// </summary>
            public String IconClass;
            /// <summary>
            /// Data (type dependent, typically an url).
            /// </summary>
            public String Data;

            public String Name;

            public float Order;

            public String Auth;

            /// <summary>
            /// The parsed Auth (cached per reference of the requirement string)
            /// </summary>
            public RequiredTokensCache AuthTokens;

            /// <summary>
            /// If true, only return if there is no user
            /// </summary>
            public bool NoUser;

            public Func<HttpServerRequest, WebMenuItem, Task<bool>> Dynamic;

            /// <summary>
            /// If set, the item is a template that is replaced with the returned items (see DynSigs)
            /// </summary>
            public Func<HttpServerRequest, WebMenuItem, Task<WebMenuItem[]>> DynamicItems;

            /// <summary>
            /// What declared the item (a service instance or an api end point, by reference; lock the item): the item is removed when
            /// the last one is removed (<see cref="RemoveOwner"/>). Empty for folders added for a missing parent (they are hidden when empty).
            /// </summary>
            public readonly List<Object> Owners = new();

            public async Task<WebMenuItem> Get(String id, HttpServerRequest req)
            {
                var t = new WebMenuItem
                {
                    Id = id,
                    Name = Name,
                    Data = Data,
                    IconClass = IconClass,
                    Title = Title,  
                    Type = Type,   
                };
                var d = Dynamic;
                if (d == null)
                    return t;
                return (await d(req, t).ConfigureAwait(false)) ? t : null;
            }

            public Task<WebMenuItem[]> GetItems(String id, HttpServerRequest req)
            {
                var t = new WebMenuItem
                {
                    Id = id,
                    Name = Name,
                    Data = Data,
                    IconClass = IconClass,
                    Title = Title,
                    Type = Type,
                };
                return DynamicItems(req, t);
            }

        }


    }


}
