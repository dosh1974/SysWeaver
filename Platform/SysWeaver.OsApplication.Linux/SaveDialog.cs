using System;
using System.IO;

namespace SysWeaver.OsApplication
{
    /// <summary>
    /// The "Save as" dialog of the desktop (GtkFileChooserNative: the file chooser portal when there is one, else the GTK dialog)
    /// </summary>
    static class SaveDialog
    {
        /// <summary>
        /// Ask where to save a file (modal to the owner window, runs a nested main loop)
        /// </summary>
        /// <param name="owner">The owner window</param>
        /// <param name="name">The suggested file name</param>
        /// <param name="folder">The folder to start in, if null or missing the downloads folder</param>
        /// <returns>The chosen path, or null if the user cancelled</returns>
        public static String Show(IntPtr owner, String name, String folder)
        {
            if (String.IsNullOrEmpty(folder) || !Directory.Exists(folder))
                folder = Native.Str(Native.g_get_user_special_dir(Native.G_USER_DIRECTORY_DOWNLOAD));
            if (String.IsNullOrEmpty(folder) || !Directory.Exists(folder))
                folder = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var d = Native.gtk_file_chooser_native_new(null, owner, Native.GTK_FILE_CHOOSER_ACTION_SAVE, null, null);
            try
            {
                Native.gtk_native_dialog_set_modal(d, 1);
                Native.gtk_file_chooser_set_do_overwrite_confirmation(d, 1);
                var ext = Path.GetExtension(name);
                if (ext.Length > 1)
                {
                    var f = Native.gtk_file_filter_new();
                    Native.gtk_file_filter_set_name(f, GetTypeName(name, ext.Substring(1)) + " (*" + ext + ")");
                    Native.gtk_file_filter_add_pattern(f, "*" + ext);
                    Native.gtk_file_chooser_add_filter(d, f);
                    var all = Native.gtk_file_filter_new();
                    Native.gtk_file_filter_set_name(all, "All files");
                    Native.gtk_file_filter_add_pattern(all, "*");
                    Native.gtk_file_chooser_add_filter(d, all);
                }
                if (!String.IsNullOrEmpty(folder))
                    Native.gtk_file_chooser_set_current_folder(d, folder);
                Native.gtk_file_chooser_set_current_name(d, name);
                if (Native.gtk_native_dialog_run(d) != Native.GTK_RESPONSE_ACCEPT)
                    return null;
                return Native.TakeStr(Native.gtk_file_chooser_get_filename(d));
            }
            finally
            {
                Native.g_object_unref(d);
            }
        }

        /// <summary>
        /// The desktop's name of a file type (ex: "PNG image"), from the name only
        /// </summary>
        static String GetTypeName(String name, String ext)
        {
            try
            {
                var type = Native.g_content_type_guess(name, IntPtr.Zero, 0, out var _);
                if (type != IntPtr.Zero)
                {
                    try
                    {
                        var d = Native.TakeStr(Native.g_content_type_get_description(type))?.Trim();
                        if (!String.IsNullOrEmpty(d))
                            return d;
                    }
                    finally
                    {
                        Native.g_free(type);
                    }
                }
            }
            catch
            {
            }
            return ext.ToUpperInvariant() + " file";
        }
    }
}
