using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace SysWeaver.OsApplication
{
    /// <summary>
    /// The native signal handlers (unmanaged function pointers): the user data is the id of the window, the handlers call the window or the host.
    /// An exception must never reach native code, so every handler catches.
    /// </summary>
    static unsafe class Signals
    {
        static AppHostLinux Host => AppHostLinux.Current;

        static AppWindow Win(IntPtr data) => Host?.GetWindow((int)data.ToInt64());

        static void Error(Exception ex)
        {
            try
            {
                Host?.OnUiError(ex);
            }
            catch
            {
            }
        }

        #region Window

        public static readonly IntPtr DeleteEvent = (IntPtr)(delegate* unmanaged[Cdecl]<IntPtr, IntPtr, IntPtr, int>)&OnDeleteEvent;
        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        static int OnDeleteEvent(IntPtr widget, IntPtr ev, IntPtr data)
        {
            try
            {
                var w = Win(data);
                if (w == null)
                    return 0;
                //  The host decides (and destroys the window)
                Host.OnCloseRequested(w);
                return 1;
            }
            catch (Exception ex)
            {
                Error(ex);
                return 0;
            }
        }

        public static readonly IntPtr Destroy = (IntPtr)(delegate* unmanaged[Cdecl]<IntPtr, IntPtr, void>)&OnDestroy;
        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        static void OnDestroy(IntPtr widget, IntPtr data)
        {
            try
            {
                Win(data)?.OnDestroyed();
            }
            catch (Exception ex)
            {
                Error(ex);
            }
        }

        public static readonly IntPtr KeyPress = (IntPtr)(delegate* unmanaged[Cdecl]<IntPtr, IntPtr, IntPtr, int>)&OnKeyPress;
        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        static int OnKeyPress(IntPtr widget, IntPtr ev, IntPtr data)
        {
            try
            {
                Native.ReadKey(ev, out var state, out var key);
                return (Win(data)?.OnKeyPress(state, key) ?? false) ? 1 : 0;
            }
            catch (Exception ex)
            {
                Error(ex);
                return 0;
            }
        }

        public static readonly IntPtr WindowState = (IntPtr)(delegate* unmanaged[Cdecl]<IntPtr, IntPtr, IntPtr, int>)&OnWindowState;
        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        static int OnWindowState(IntPtr widget, IntPtr ev, IntPtr data)
        {
            try
            {
                Win(data)?.OnWindowState(Native.ReadWindowState(ev));
            }
            catch (Exception ex)
            {
                Error(ex);
            }
            return 0;
        }

        public static readonly IntPtr Configure = (IntPtr)(delegate* unmanaged[Cdecl]<IntPtr, IntPtr, IntPtr, int>)&OnConfigure;
        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        static int OnConfigure(IntPtr widget, IntPtr ev, IntPtr data)
        {
            try
            {
                Win(data)?.OnConfigure();
            }
            catch (Exception ex)
            {
                Error(ex);
            }
            return 0;
        }

        public static readonly IntPtr BackClicked = (IntPtr)(delegate* unmanaged[Cdecl]<IntPtr, IntPtr, void>)&OnBack;
        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        static void OnBack(IntPtr button, IntPtr data)
        {
            try
            {
                Win(data)?.GoBack();
            }
            catch (Exception ex)
            {
                Error(ex);
            }
        }

        public static readonly IntPtr ForwardClicked = (IntPtr)(delegate* unmanaged[Cdecl]<IntPtr, IntPtr, void>)&OnForward;
        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        static void OnForward(IntPtr button, IntPtr data)
        {
            try
            {
                Win(data)?.GoForward();
            }
            catch (Exception ex)
            {
                Error(ex);
            }
        }

        public static readonly IntPtr ReloadClicked = (IntPtr)(delegate* unmanaged[Cdecl]<IntPtr, IntPtr, void>)&OnReload;
        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        static void OnReload(IntPtr button, IntPtr data)
        {
            try
            {
                Win(data)?.ReloadOrStop();
            }
            catch (Exception ex)
            {
                Error(ex);
            }
        }

        public static readonly IntPtr HomeClicked = (IntPtr)(delegate* unmanaged[Cdecl]<IntPtr, IntPtr, void>)&OnHome;
        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        static void OnHome(IntPtr button, IntPtr data)
        {
            try
            {
                Win(data)?.GoHome();
            }
            catch (Exception ex)
            {
                Error(ex);
            }
        }

        #endregion//Window

        #region Web view

        public static readonly IntPtr TitleChanged = (IntPtr)(delegate* unmanaged[Cdecl]<IntPtr, IntPtr, IntPtr, void>)&OnTitleChanged;
        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        static void OnTitleChanged(IntPtr view, IntPtr pspec, IntPtr data)
        {
            try
            {
                var w = Win(data);
                if ((w != null) && (view == w.View))
                    w.SetTitle(Native.Str(Native.webkit_web_view_get_title(view)));
            }
            catch (Exception ex)
            {
                Error(ex);
            }
        }

        public static readonly IntPtr NavigationChanged = (IntPtr)(delegate* unmanaged[Cdecl]<IntPtr, IntPtr, IntPtr, void>)&OnNavigationChanged;
        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        static void OnNavigationChanged(IntPtr obj, IntPtr pspec, IntPtr data)
        {
            try
            {
                Win(data)?.UpdateNavigation();
            }
            catch (Exception ex)
            {
                Error(ex);
            }
        }

        public static readonly IntPtr HistoryChanged = (IntPtr)(delegate* unmanaged[Cdecl]<IntPtr, IntPtr, IntPtr, IntPtr, void>)&OnHistoryChanged;
        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        static void OnHistoryChanged(IntPtr list, IntPtr added, IntPtr removed, IntPtr data)
        {
            try
            {
                Win(data)?.UpdateNavigation();
            }
            catch (Exception ex)
            {
                Error(ex);
            }
        }

        public static readonly IntPtr LoadChanged = (IntPtr)(delegate* unmanaged[Cdecl]<IntPtr, int, IntPtr, void>)&OnLoadChanged;
        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        static void OnLoadChanged(IntPtr view, int ev, IntPtr data)
        {
            try
            {
                var w = Win(data);
                if (w != null)
                    Host.OnLoadChanged(w, view, ev);
            }
            catch (Exception ex)
            {
                Error(ex);
            }
        }

        public static readonly IntPtr DecidePolicy = (IntPtr)(delegate* unmanaged[Cdecl]<IntPtr, IntPtr, int, IntPtr, int>)&OnDecidePolicy;
        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        static int OnDecidePolicy(IntPtr view, IntPtr decision, int type, IntPtr data)
        {
            try
            {
                var w = Win(data);
                return ((w != null) && Host.OnDecidePolicy(w, view, decision, type)) ? 1 : 0;
            }
            catch (Exception ex)
            {
                Error(ex);
                return 0;
            }
        }

        public static readonly IntPtr Create = (IntPtr)(delegate* unmanaged[Cdecl]<IntPtr, IntPtr, IntPtr, IntPtr>)&OnCreate;
        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        static IntPtr OnCreate(IntPtr view, IntPtr action, IntPtr data)
        {
            try
            {
                var w = Win(data);
                return w == null ? IntPtr.Zero : Host.OnCreate(w, view, action);
            }
            catch (Exception ex)
            {
                Error(ex);
                return IntPtr.Zero;
            }
        }

        public static readonly IntPtr ReadyToShow = (IntPtr)(delegate* unmanaged[Cdecl]<IntPtr, IntPtr, void>)&OnReadyToShow;
        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        static void OnReadyToShow(IntPtr view, IntPtr data)
        {
            try
            {
                Host?.OnReadyToShow(view);
            }
            catch (Exception ex)
            {
                Error(ex);
            }
        }

        public static readonly IntPtr CloseView = (IntPtr)(delegate* unmanaged[Cdecl]<IntPtr, IntPtr, void>)&OnCloseView;
        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        static void OnCloseView(IntPtr view, IntPtr data)
        {
            try
            {
                var w = Win(data);
                if (w != null)
                    Host.OnViewClose(w);
            }
            catch (Exception ex)
            {
                Error(ex);
            }
        }

        public static readonly IntPtr ProcessTerminated = (IntPtr)(delegate* unmanaged[Cdecl]<IntPtr, int, IntPtr, void>)&OnProcessTerminated;
        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        static void OnProcessTerminated(IntPtr view, int reason, IntPtr data)
        {
            try
            {
                var w = Win(data);
                if (w != null)
                    Host.OnProcessTerminated(w, view, reason);
            }
            catch (Exception ex)
            {
                Error(ex);
            }
        }

        public static readonly IntPtr PermissionRequest = (IntPtr)(delegate* unmanaged[Cdecl]<IntPtr, IntPtr, IntPtr, int>)&OnPermissionRequest;
        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        static int OnPermissionRequest(IntPtr view, IntPtr request, IntPtr data)
        {
            try
            {
                return Host.OnPermissionRequest(view, request) ? 1 : 0;
            }
            catch (Exception ex)
            {
                Error(ex);
                return 0;
            }
        }

        public static readonly IntPtr ButtonPress = (IntPtr)(delegate* unmanaged[Cdecl]<IntPtr, IntPtr, IntPtr, int>)&OnButtonPress;
        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        static int OnButtonPress(IntPtr widget, IntPtr ev, IntPtr data)
        {
            try
            {
                var w = Win(data);
                if (w == null)
                    return 0;
                //  The back and forward buttons of a mouse
                switch (Native.ReadButton(ev))
                {
                    case 8:
                        w.GoBack();
                        return 1;
                    case 9:
                        w.GoForward();
                        return 1;
                }
            }
            catch (Exception ex)
            {
                Error(ex);
            }
            return 0;
        }

        #endregion//Web view

        #region Downloads

        public static readonly IntPtr DownloadStarted = (IntPtr)(delegate* unmanaged[Cdecl]<IntPtr, IntPtr, IntPtr, void>)&OnDownloadStarted;
        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        static void OnDownloadStarted(IntPtr context, IntPtr download, IntPtr data)
        {
            try
            {
                Host?.OnDownloadStarted(download);
            }
            catch (Exception ex)
            {
                Error(ex);
            }
        }

        public static readonly IntPtr DecideDestination = (IntPtr)(delegate* unmanaged[Cdecl]<IntPtr, IntPtr, IntPtr, int>)&OnDecideDestination;
        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        static int OnDecideDestination(IntPtr download, IntPtr suggested, IntPtr data)
        {
            try
            {
                return (Host?.OnDecideDestination(download, Native.Str(suggested)) ?? false) ? 1 : 0;
            }
            catch (Exception ex)
            {
                Error(ex);
                return 0;
            }
        }

        public static readonly IntPtr DownloadFailed = (IntPtr)(delegate* unmanaged[Cdecl]<IntPtr, IntPtr, IntPtr, void>)&OnDownloadFailed;
        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        static void OnDownloadFailed(IntPtr download, IntPtr error, IntPtr data)
        {
            try
            {
                Host?.OnDownloadFailed(download, Native.ErrorCode(error), error == IntPtr.Zero ? null : Marshal.PtrToStringUTF8(Marshal.ReadIntPtr(error, 8)));
            }
            catch (Exception ex)
            {
                Error(ex);
            }
        }

        #endregion//Downloads

        #region Scripts

        public static readonly IntPtr ScriptDone = (IntPtr)(delegate* unmanaged[Cdecl]<IntPtr, IntPtr, IntPtr, void>)&OnScriptDone;
        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        static void OnScriptDone(IntPtr view, IntPtr result, IntPtr data)
        {
            var h = GCHandle.FromIntPtr(data);
            var tcs = (System.Threading.Tasks.TaskCompletionSource<String>)h.Target;
            h.Free();
            try
            {
                var v = Native.webkit_web_view_evaluate_javascript_finish(view, result, out var error);
                if (v == IntPtr.Zero)
                {
                    tcs.TrySetException(new Exception(Native.TakeError(error) ?? "The script failed"));
                    return;
                }
                try
                {
                    tcs.TrySetResult(Native.TakeStr(Native.jsc_value_to_json(v, 0)));
                }
                finally
                {
                    Native.g_object_unref(v);
                }
            }
            catch (Exception ex)
            {
                tcs.TrySetException(ex);
            }
        }

        #endregion//Scripts
    }
}
