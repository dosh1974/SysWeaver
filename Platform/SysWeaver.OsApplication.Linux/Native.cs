using System;
using System.Runtime.InteropServices;

namespace SysWeaver.OsApplication
{
    /// <summary>
    /// The native api's used: GLib, GObject, GIO, GTK 3 and WebKitGTK (the GTK 3 build with libsoup 3, "webkit2gtk-4.1", WebKitGTK 2.40 or later).
    /// A gboolean is an int (0 = false). Strings are UTF-8, a returned "const char*" is an IntPtr owned by the library, a returned "char*" must be freed with <see cref="g_free"/>.
    /// </summary>
    static unsafe partial class Native
    {
        const String GLib = "libglib-2.0.so.0";
        const String GObject = "libgobject-2.0.so.0";
        const String Gio = "libgio-2.0.so.0";
        const String Gtk = "libgtk-3.so.0";
        const String WebKit = "libwebkit2gtk-4.1.so.0";
        const String Jsc = "libjavascriptcoregtk-4.1.so.0";

        /// <summary>
        /// A string owned by the library (null for a null pointer)
        /// </summary>
        public static String Str(IntPtr p) => p == IntPtr.Zero ? null : Marshal.PtrToStringUTF8(p);

        /// <summary>
        /// A string that the caller owns: converted and freed
        /// </summary>
        public static String TakeStr(IntPtr p)
        {
            if (p == IntPtr.Zero)
                return null;
            try
            {
                return Marshal.PtrToStringUTF8(p);
            }
            finally
            {
                g_free(p);
            }
        }

        /// <summary>
        /// The message of a GError, the error is freed
        /// </summary>
        public static String TakeError(IntPtr error)
        {
            if (error == IntPtr.Zero)
                return null;
            try
            {
                //  struct GError { GQuark domain; gint code; gchar* message; }
                return Marshal.PtrToStringUTF8(Marshal.ReadIntPtr(error, 8));
            }
            finally
            {
                g_error_free(error);
            }
        }

        /// <summary>
        /// The code of a GError (not freed)
        /// </summary>
        public static int ErrorCode(IntPtr error) => error == IntPtr.Zero ? 0 : Marshal.ReadInt32(error, 4);

        #region GLib

        [LibraryImport(GLib)]
        public static partial void g_free(IntPtr mem);

        [LibraryImport(GLib)]
        public static partial void g_error_free(IntPtr error);

        [LibraryImport(GLib)]
        public static partial uint g_idle_add_full(int priority, IntPtr function, IntPtr data, IntPtr notify);

        [LibraryImport(GLib)]
        public static partial uint g_timeout_add_full(int priority, uint interval, IntPtr function, IntPtr data, IntPtr notify);

        [LibraryImport(GLib, StringMarshalling = StringMarshalling.Utf8)]
        public static partial void g_set_prgname(String name);

        [LibraryImport(GLib, StringMarshalling = StringMarshalling.Utf8)]
        public static partial void g_set_application_name(String name);

        /// <summary>
        /// G_USER_DIRECTORY_DOWNLOAD
        /// </summary>
        public const int G_USER_DIRECTORY_DOWNLOAD = 2;

        [LibraryImport(GLib)]
        public static partial IntPtr g_get_user_special_dir(int directory);

        [LibraryImport(GLib, StringMarshalling = StringMarshalling.Utf8)]
        public static partial IntPtr g_filename_to_uri(String filename, IntPtr hostname, out IntPtr error);

        [LibraryImport(GLib, StringMarshalling = StringMarshalling.Utf8)]
        public static partial IntPtr g_filename_from_uri(String uri, IntPtr hostname, out IntPtr error);

        [LibraryImport(GLib, StringMarshalling = StringMarshalling.Utf8)]
        public static partial IntPtr g_markup_escape_text(String text, nint length);

        #endregion//GLib

        #region GObject

        [LibraryImport(GObject, StringMarshalling = StringMarshalling.Utf8)]
        public static partial ulong g_signal_connect_data(IntPtr instance, String signal, IntPtr handler, IntPtr data, IntPtr destroy, int flags);

        /// <summary>
        /// Connect a signal handler (an unmanaged function pointer)
        /// </summary>
        public static ulong Connect(IntPtr instance, String signal, IntPtr handler, IntPtr data) => g_signal_connect_data(instance, signal, handler, data, IntPtr.Zero, 0);

        [LibraryImport(GObject)]
        public static partial void g_signal_handlers_disconnect_matched(IntPtr instance, int mask, uint signalId, uint detail, IntPtr closure, IntPtr func, IntPtr data);

        /// <summary>
        /// Disconnect all handlers that have this user data
        /// </summary>
        public static void DisconnectAll(IntPtr instance, IntPtr data) => g_signal_handlers_disconnect_matched(instance, 16 /* G_SIGNAL_MATCH_DATA */, 0, 0, IntPtr.Zero, IntPtr.Zero, data);

        [LibraryImport(GObject)]
        public static partial IntPtr g_type_name(IntPtr type);

        /// <summary>
        /// The type name of an object instance (G_OBJECT_TYPE_NAME: the instance starts with its class, the class with its type)
        /// </summary>
        public static String TypeName(IntPtr instance) => instance == IntPtr.Zero ? null : Str(g_type_name(Marshal.ReadIntPtr(Marshal.ReadIntPtr(instance))));

        [LibraryImport(GObject)]
        public static partial IntPtr g_object_ref(IntPtr obj);

        [LibraryImport(GObject)]
        public static partial IntPtr g_object_ref_sink(IntPtr obj);

        [LibraryImport(GObject)]
        public static partial void g_object_unref(IntPtr obj);

        /// <summary>
        /// A GValue (24 bytes: the type and two words of data)
        /// </summary>
        [StructLayout(LayoutKind.Sequential)]
        public struct GValue
        {
            public IntPtr Type;
            public long Data0;
            public long Data1;
        }

        public static readonly IntPtr G_TYPE_BOOLEAN = new IntPtr(5 << 2);
        public static readonly IntPtr G_TYPE_STRING = new IntPtr(16 << 2);

        [LibraryImport(GObject)]
        public static partial IntPtr g_value_init(ref GValue value, IntPtr type);

        [LibraryImport(GObject)]
        public static partial void g_value_unset(ref GValue value);

        [LibraryImport(GObject, StringMarshalling = StringMarshalling.Utf8)]
        public static partial void g_value_set_string(ref GValue value, String s);

        [LibraryImport(GObject)]
        public static partial IntPtr g_value_get_string(ref GValue value);

        [LibraryImport(GObject)]
        public static partial void g_value_set_boolean(ref GValue value, int b);

        [LibraryImport(GObject, StringMarshalling = StringMarshalling.Utf8)]
        public static partial void g_object_set_property(IntPtr obj, String name, ref GValue value);

        [LibraryImport(GObject, StringMarshalling = StringMarshalling.Utf8)]
        public static partial void g_object_get_property(IntPtr obj, String name, ref GValue value);

        [LibraryImport(GObject)]
        public static partial IntPtr g_object_new_with_properties(IntPtr type, uint nProperties, IntPtr* names, GValue* values);

        /// <summary>
        /// Set a boolean property
        /// </summary>
        public static void SetBool(IntPtr obj, String name, bool value)
        {
            var v = new GValue();
            g_value_init(ref v, G_TYPE_BOOLEAN);
            g_value_set_boolean(ref v, value ? 1 : 0);
            g_object_set_property(obj, name, ref v);
            g_value_unset(ref v);
        }

        /// <summary>
        /// Get a string property
        /// </summary>
        public static String GetString(IntPtr obj, String name)
        {
            var v = new GValue();
            g_value_init(ref v, G_TYPE_STRING);
            g_object_get_property(obj, name, ref v);
            var s = Str(g_value_get_string(ref v));
            g_value_unset(ref v);
            return s;
        }

        /// <summary>
        /// Create an object with string properties (g_object_new_with_properties, not the variadic g_object_new)
        /// </summary>
        public static IntPtr NewWithStrings(IntPtr type, params (String Name, String Value)[] props)
        {
            var n = props.Length;
            var names = stackalloc IntPtr[n];
            var values = stackalloc GValue[n];
            try
            {
                for (int i = 0; i < n; ++i)
                {
                    names[i] = Marshal.StringToCoTaskMemUTF8(props[i].Name);
                    values[i] = new GValue();
                    g_value_init(ref values[i], G_TYPE_STRING);
                    g_value_set_string(ref values[i], props[i].Value);
                }
                return g_object_new_with_properties(type, (uint)n, names, values);
            }
            finally
            {
                for (int i = 0; i < n; ++i)
                {
                    Marshal.FreeCoTaskMem(names[i]);
                    g_value_unset(ref values[i]);
                }
            }
        }

        #endregion//GObject

        #region GIO

        [LibraryImport(Gio, StringMarshalling = StringMarshalling.Utf8)]
        public static partial IntPtr g_content_type_guess(String filename, IntPtr data, nint size, out int uncertain);

        [LibraryImport(Gio)]
        public static partial IntPtr g_content_type_get_description(IntPtr type);

        [LibraryImport(Gio)]
        public static partial IntPtr g_settings_schema_source_get_default();

        [LibraryImport(Gio, StringMarshalling = StringMarshalling.Utf8)]
        public static partial IntPtr g_settings_schema_source_lookup(IntPtr source, String schemaId, int recursive);

        [LibraryImport(Gio, StringMarshalling = StringMarshalling.Utf8)]
        public static partial int g_settings_schema_has_key(IntPtr schema, String name);

        [LibraryImport(Gio)]
        public static partial void g_settings_schema_unref(IntPtr schema);

        [LibraryImport(Gio, StringMarshalling = StringMarshalling.Utf8)]
        public static partial IntPtr g_settings_new(String schemaId);

        [LibraryImport(Gio, StringMarshalling = StringMarshalling.Utf8)]
        public static partial IntPtr g_settings_get_string(IntPtr settings, String key);

        /// <summary>
        /// Read a string setting, null if the schema or key doesn't exist (g_settings_new aborts the process for a missing schema)
        /// </summary>
        public static String ReadSetting(String schemaId, String key)
        {
            var src = g_settings_schema_source_get_default();
            if (src == IntPtr.Zero)
                return null;
            var schema = g_settings_schema_source_lookup(src, schemaId, 1);
            if (schema == IntPtr.Zero)
                return null;
            var has = g_settings_schema_has_key(schema, key) != 0;
            g_settings_schema_unref(schema);
            if (!has)
                return null;
            var s = g_settings_new(schemaId);
            if (s == IntPtr.Zero)
                return null;
            try
            {
                return TakeStr(g_settings_get_string(s, key));
            }
            finally
            {
                g_object_unref(s);
            }
        }

        #endregion//GIO

        #region GTK

        [LibraryImport(Gtk)]
        public static partial int gtk_init_check(IntPtr argc, IntPtr argv);

        [LibraryImport(Gtk)]
        public static partial void gtk_main();

        [LibraryImport(Gtk)]
        public static partial void gtk_main_quit();

        [LibraryImport(Gtk)]
        public static partial uint gtk_get_minor_version();

        [LibraryImport(Gtk)]
        public static partial IntPtr gtk_settings_get_default();

        [LibraryImport(Gtk)]
        public static partial IntPtr gtk_window_new(int type);

        [LibraryImport(Gtk, StringMarshalling = StringMarshalling.Utf8)]
        public static partial void gtk_window_set_title(IntPtr window, String title);

        [LibraryImport(Gtk)]
        public static partial void gtk_window_set_default_size(IntPtr window, int width, int height);

        [LibraryImport(Gtk)]
        public static partial void gtk_window_get_size(IntPtr window, out int width, out int height);

        [LibraryImport(Gtk)]
        public static partial void gtk_window_maximize(IntPtr window);

        [LibraryImport(Gtk)]
        public static partial void gtk_window_fullscreen(IntPtr window);

        [LibraryImport(Gtk)]
        public static partial void gtk_window_unfullscreen(IntPtr window);

        [LibraryImport(Gtk)]
        public static partial void gtk_window_present(IntPtr window);

        [LibraryImport(Gtk)]
        public static partial void gtk_window_set_transient_for(IntPtr window, IntPtr parent);

        [LibraryImport(Gtk)]
        public static partial void gtk_window_set_destroy_with_parent(IntPtr window, int setting);

        [LibraryImport(Gtk)]
        public static partial void gtk_window_set_titlebar(IntPtr window, IntPtr titlebar);

        /// <summary>
        /// GTK_WIN_POS_CENTER, GTK_WIN_POS_CENTER_ON_PARENT
        /// </summary>
        public const int GTK_WIN_POS_CENTER = 1, GTK_WIN_POS_CENTER_ON_PARENT = 4;

        [LibraryImport(Gtk)]
        public static partial void gtk_window_set_position(IntPtr window, int position);

        [LibraryImport(Gtk, StringMarshalling = StringMarshalling.Utf8)]
        public static partial int gtk_window_set_default_icon_from_file(String filename, out IntPtr error);

        [LibraryImport(Gtk)]
        public static partial void gtk_widget_show_all(IntPtr widget);

        [LibraryImport(Gtk)]
        public static partial void gtk_widget_show(IntPtr widget);

        [LibraryImport(Gtk)]
        public static partial void gtk_widget_destroy(IntPtr widget);

        [LibraryImport(Gtk)]
        public static partial void gtk_widget_set_sensitive(IntPtr widget, int sensitive);

        [LibraryImport(Gtk, StringMarshalling = StringMarshalling.Utf8)]
        public static partial void gtk_widget_set_tooltip_text(IntPtr widget, String text);

        [LibraryImport(Gtk)]
        public static partial void gtk_widget_grab_focus(IntPtr widget);

        [LibraryImport(Gtk)]
        public static partial void gtk_widget_set_can_focus(IntPtr widget, int canFocus);

        [LibraryImport(Gtk)]
        public static partial void gtk_widget_set_size_request(IntPtr widget, int width, int height);

        [LibraryImport(Gtk)]
        public static partial void gtk_container_add(IntPtr container, IntPtr widget);

        [LibraryImport(Gtk)]
        public static partial IntPtr gtk_header_bar_new();

        [LibraryImport(Gtk)]
        public static partial void gtk_header_bar_set_show_close_button(IntPtr bar, int setting);

        [LibraryImport(Gtk)]
        public static partial void gtk_header_bar_pack_start(IntPtr bar, IntPtr child);

        /// <summary>
        /// GTK_ICON_SIZE_BUTTON
        /// </summary>
        public const int GTK_ICON_SIZE_BUTTON = 4;

        [LibraryImport(Gtk, StringMarshalling = StringMarshalling.Utf8)]
        public static partial IntPtr gtk_button_new_from_icon_name(String iconName, int size);

        [LibraryImport(Gtk, StringMarshalling = StringMarshalling.Utf8)]
        public static partial IntPtr gtk_image_new_from_icon_name(String iconName, int size);

        [LibraryImport(Gtk)]
        public static partial void gtk_button_set_image(IntPtr button, IntPtr image);

        [LibraryImport(Gtk)]
        public static partial IntPtr gtk_stack_new();

        [LibraryImport(Gtk, StringMarshalling = StringMarshalling.Utf8)]
        public static partial void gtk_stack_add_named(IntPtr stack, IntPtr child, String name);

        [LibraryImport(Gtk)]
        public static partial void gtk_stack_set_visible_child(IntPtr stack, IntPtr child);

        [LibraryImport(Gtk)]
        public static partial void gtk_stack_set_transition_type(IntPtr stack, int type);

        [LibraryImport(Gtk, StringMarshalling = StringMarshalling.Utf8)]
        public static partial int gtk_show_uri_on_window(IntPtr parent, String uri, uint timestamp, out IntPtr error);

        //  Dialogs

        public const int GTK_RESPONSE_ACCEPT = -3, GTK_RESPONSE_OK = -5, GTK_RESPONSE_YES = -8, GTK_RESPONSE_NO = -9;
        public const int GTK_MESSAGE_WARNING = 1, GTK_MESSAGE_ERROR = 3;
        public const int GTK_BUTTONS_OK = 1, GTK_BUTTONS_YES_NO = 4;
        public const int GTK_DIALOG_MODAL = 1, GTK_DIALOG_DESTROY_WITH_PARENT = 2;

        /// <summary>
        /// gtk_message_dialog_new with no format (the text is set with <see cref="gtk_message_dialog_set_markup"/>)
        /// </summary>
        [LibraryImport(Gtk)]
        public static partial IntPtr gtk_message_dialog_new(IntPtr parent, int flags, int type, int buttons, IntPtr format);

        [LibraryImport(Gtk, StringMarshalling = StringMarshalling.Utf8)]
        public static partial void gtk_message_dialog_set_markup(IntPtr dialog, String markup);

        [LibraryImport(Gtk)]
        public static partial int gtk_dialog_run(IntPtr dialog);

        [LibraryImport(Gtk)]
        public static partial void gtk_dialog_set_default_response(IntPtr dialog, int response);

        /// <summary>
        /// GTK_FILE_CHOOSER_ACTION_SAVE
        /// </summary>
        public const int GTK_FILE_CHOOSER_ACTION_SAVE = 1;

        [LibraryImport(Gtk, StringMarshalling = StringMarshalling.Utf8)]
        public static partial IntPtr gtk_file_chooser_native_new(String title, IntPtr parent, int action, String acceptLabel, String cancelLabel);

        [LibraryImport(Gtk)]
        public static partial int gtk_native_dialog_run(IntPtr dialog);

        [LibraryImport(Gtk)]
        public static partial void gtk_native_dialog_set_modal(IntPtr dialog, int modal);

        [LibraryImport(Gtk)]
        public static partial void gtk_file_chooser_set_do_overwrite_confirmation(IntPtr chooser, int confirm);

        [LibraryImport(Gtk, StringMarshalling = StringMarshalling.Utf8)]
        public static partial void gtk_file_chooser_set_current_name(IntPtr chooser, String name);

        [LibraryImport(Gtk, StringMarshalling = StringMarshalling.Utf8)]
        public static partial int gtk_file_chooser_set_current_folder(IntPtr chooser, String folder);

        [LibraryImport(Gtk)]
        public static partial IntPtr gtk_file_chooser_get_filename(IntPtr chooser);

        [LibraryImport(Gtk)]
        public static partial void gtk_file_chooser_add_filter(IntPtr chooser, IntPtr filter);

        [LibraryImport(Gtk)]
        public static partial IntPtr gtk_file_filter_new();

        [LibraryImport(Gtk, StringMarshalling = StringMarshalling.Utf8)]
        public static partial void gtk_file_filter_set_name(IntPtr filter, String name);

        [LibraryImport(Gtk, StringMarshalling = StringMarshalling.Utf8)]
        public static partial void gtk_file_filter_add_pattern(IntPtr filter, String pattern);

        #endregion//GTK

        #region GDK

        [StructLayout(LayoutKind.Sequential)]
        public struct GdkRGBA
        {
            public double Red;
            public double Green;
            public double Blue;
            public double Alpha;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct GdkRectangle
        {
            public int X;
            public int Y;
            public int Width;
            public int Height;
        }

        public const uint GDK_SHIFT_MASK = 1, GDK_CONTROL_MASK = 4, GDK_MOD1_MASK = 8;
        public const uint GDK_WINDOW_STATE_MAXIMIZED = 4, GDK_WINDOW_STATE_FULLSCREEN = 16;

        public const uint GDK_KEY_Left = 0xff51, GDK_KEY_Right = 0xff53, GDK_KEY_Home = 0xff50, GDK_KEY_F5 = 0xffc2, GDK_KEY_F11 = 0xffc8, GDK_KEY_F12 = 0xffc9;
        public const uint GDK_KEY_r = 0x72, GDK_KEY_R = 0x52, GDK_KEY_i = 0x69, GDK_KEY_I = 0x49;
        public const uint GDK_KEY_Back = 0x1008ff26, GDK_KEY_Forward = 0x1008ff27;

        /// <summary>
        /// GdkEventKey: state (offset 24) and keyval (offset 28)
        /// </summary>
        public static void ReadKey(IntPtr ev, out uint state, out uint keyval)
        {
            state = (uint)Marshal.ReadInt32(ev, 24);
            keyval = (uint)Marshal.ReadInt32(ev, 28);
        }

        /// <summary>
        /// GdkEventWindowState: new_window_state (offset 24)
        /// </summary>
        public static uint ReadWindowState(IntPtr ev) => (uint)Marshal.ReadInt32(ev, 24);

        /// <summary>
        /// GdkEventButton: button (offset 52)
        /// </summary>
        public static uint ReadButton(IntPtr ev) => (uint)Marshal.ReadInt32(ev, 52);

        #endregion//GDK

        #region WebKit

        [LibraryImport(WebKit)]
        public static partial uint webkit_get_major_version();

        [LibraryImport(WebKit)]
        public static partial uint webkit_get_minor_version();

        [LibraryImport(WebKit)]
        public static partial IntPtr webkit_website_data_manager_get_type();

        [LibraryImport(WebKit)]
        public static partial IntPtr webkit_web_context_new_with_website_data_manager(IntPtr manager);

        [LibraryImport(WebKit)]
        public static partial IntPtr webkit_web_context_get_cookie_manager(IntPtr context);

        /// <summary>
        /// WEBKIT_COOKIE_PERSISTENT_STORAGE_SQLITE
        /// </summary>
        public const int WEBKIT_COOKIE_PERSISTENT_STORAGE_SQLITE = 1;

        [LibraryImport(WebKit, StringMarshalling = StringMarshalling.Utf8)]
        public static partial void webkit_cookie_manager_set_persistent_storage(IntPtr manager, String filename, int storage);

        [LibraryImport(WebKit)]
        public static partial IntPtr webkit_user_content_manager_new();

        /// <summary>
        /// WEBKIT_USER_CONTENT_INJECT_TOP_FRAME, WEBKIT_USER_SCRIPT_INJECT_AT_DOCUMENT_START
        /// </summary>
        public const int WEBKIT_USER_CONTENT_INJECT_TOP_FRAME = 1, WEBKIT_USER_SCRIPT_INJECT_AT_DOCUMENT_START = 0;

        [LibraryImport(WebKit, StringMarshalling = StringMarshalling.Utf8)]
        public static partial IntPtr webkit_user_script_new(String source, int injectedFrames, int injectionTime, IntPtr allowList, IntPtr blockList);

        [LibraryImport(WebKit)]
        public static partial void webkit_user_script_unref(IntPtr script);

        [LibraryImport(WebKit)]
        public static partial void webkit_user_content_manager_add_script(IntPtr manager, IntPtr script);

        [LibraryImport(WebKit)]
        public static partial IntPtr webkit_web_view_get_type();

        [LibraryImport(WebKit)]
        public static partial IntPtr webkit_web_view_new_with_related_view(IntPtr view);

        [LibraryImport(WebKit)]
        public static partial IntPtr webkit_web_view_new_with_context(IntPtr context);

        [LibraryImport(WebKit)]
        public static partial IntPtr webkit_web_view_get_user_content_manager(IntPtr view);

        [LibraryImport(WebKit)]
        public static partial void webkit_permission_request_allow(IntPtr request);

        [LibraryImport(WebKit)]
        public static partial IntPtr webkit_web_view_get_settings(IntPtr view);

        [LibraryImport(WebKit)]
        public static partial void webkit_settings_set_enable_developer_extras(IntPtr settings, int enabled);

        [LibraryImport(WebKit)]
        public static partial void webkit_settings_set_javascript_can_open_windows_automatically(IntPtr settings, int enabled);

        [LibraryImport(WebKit)]
        public static partial void webkit_settings_set_javascript_can_access_clipboard(IntPtr settings, int enabled);

        [LibraryImport(WebKit)]
        public static partial void webkit_settings_set_enable_back_forward_navigation_gestures(IntPtr settings, int enabled);

        [LibraryImport(WebKit)]
        public static partial void webkit_web_view_set_background_color(IntPtr view, ref GdkRGBA rgba);

        [LibraryImport(WebKit, StringMarshalling = StringMarshalling.Utf8)]
        public static partial void webkit_web_view_load_uri(IntPtr view, String uri);

        [LibraryImport(WebKit, StringMarshalling = StringMarshalling.Utf8)]
        public static partial void webkit_web_view_load_html(IntPtr view, String content, String baseUri);

        [LibraryImport(WebKit)]
        public static partial void webkit_web_view_go_back(IntPtr view);

        [LibraryImport(WebKit)]
        public static partial void webkit_web_view_go_forward(IntPtr view);

        [LibraryImport(WebKit)]
        public static partial void webkit_web_view_reload(IntPtr view);

        [LibraryImport(WebKit)]
        public static partial void webkit_web_view_stop_loading(IntPtr view);

        [LibraryImport(WebKit)]
        public static partial int webkit_web_view_can_go_back(IntPtr view);

        [LibraryImport(WebKit)]
        public static partial int webkit_web_view_can_go_forward(IntPtr view);

        [LibraryImport(WebKit)]
        public static partial int webkit_web_view_is_loading(IntPtr view);

        [LibraryImport(WebKit)]
        public static partial IntPtr webkit_web_view_get_uri(IntPtr view);

        [LibraryImport(WebKit)]
        public static partial IntPtr webkit_web_view_get_title(IntPtr view);

        [LibraryImport(WebKit)]
        public static partial IntPtr webkit_web_view_get_back_forward_list(IntPtr view);

        [LibraryImport(WebKit, StringMarshalling = StringMarshalling.Utf8)]
        public static partial void webkit_web_view_evaluate_javascript(IntPtr view, String script, nint length, IntPtr worldName, IntPtr sourceUri, IntPtr cancellable, IntPtr callback, IntPtr userData);

        [LibraryImport(WebKit)]
        public static partial IntPtr webkit_web_view_evaluate_javascript_finish(IntPtr view, IntPtr result, out IntPtr error);

        [LibraryImport(WebKit)]
        public static partial IntPtr webkit_web_view_get_inspector(IntPtr view);

        [LibraryImport(WebKit)]
        public static partial void webkit_web_inspector_show(IntPtr inspector);

        [LibraryImport(WebKit)]
        public static partial IntPtr webkit_web_view_get_window_properties(IntPtr view);

        [LibraryImport(WebKit)]
        public static partial void webkit_window_properties_get_geometry(IntPtr properties, out GdkRectangle geometry);

        [LibraryImport(WebKit)]
        public static partial int webkit_window_properties_get_locationbar_visible(IntPtr properties);

        [LibraryImport(WebKit)]
        public static partial int webkit_window_properties_get_toolbar_visible(IntPtr properties);

        public const int WEBKIT_POLICY_DECISION_TYPE_NAVIGATION_ACTION = 0, WEBKIT_POLICY_DECISION_TYPE_NEW_WINDOW_ACTION = 1;
        public const int WEBKIT_NAVIGATION_TYPE_LINK_CLICKED = 0;
        public const int WEBKIT_LOAD_STARTED = 0, WEBKIT_LOAD_COMMITTED = 2, WEBKIT_LOAD_FINISHED = 3;

        [LibraryImport(WebKit)]
        public static partial IntPtr webkit_navigation_policy_decision_get_navigation_action(IntPtr decision);

        [LibraryImport(WebKit)]
        public static partial IntPtr webkit_navigation_action_get_request(IntPtr action);

        [LibraryImport(WebKit)]
        public static partial int webkit_navigation_action_is_user_gesture(IntPtr action);

        [LibraryImport(WebKit)]
        public static partial int webkit_navigation_action_get_navigation_type(IntPtr action);

        [LibraryImport(WebKit)]
        public static partial IntPtr webkit_uri_request_get_uri(IntPtr request);

        [LibraryImport(WebKit)]
        public static partial void webkit_policy_decision_ignore(IntPtr decision);

        [LibraryImport(WebKit)]
        public static partial void webkit_policy_decision_use(IntPtr decision);

        [LibraryImport(WebKit)]
        public static partial IntPtr webkit_download_get_web_view(IntPtr download);

        [LibraryImport(WebKit, StringMarshalling = StringMarshalling.Utf8)]
        public static partial void webkit_download_set_destination(IntPtr download, String destinationUri);

        [LibraryImport(WebKit)]
        public static partial void webkit_download_set_allow_overwrite(IntPtr download, int allowed);

        [LibraryImport(WebKit)]
        public static partial void webkit_download_cancel(IntPtr download);

        /// <summary>
        /// WEBKIT_DOWNLOAD_ERROR_CANCELLED_BY_USER
        /// </summary>
        public const int WEBKIT_DOWNLOAD_ERROR_CANCELLED_BY_USER = 400;

        [LibraryImport(Jsc)]
        public static partial IntPtr jsc_value_to_json(IntPtr value, uint indent);

        #endregion//WebKit
    }
}
