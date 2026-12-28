using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;
using Microsoft.Win32;

using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SolidWorks.Interop.swpublished;

namespace RRay.Export
{
    // Requests from the window, handled on SolidWorks' main thread, and the folder dialog.
    public sealed partial class AddIn
    {
        private sealed class Request
        {
            public string Action { get; set; }
            public int RequestId { get; set; }
            public ExportSettings Settings { get; set; }
            public string DocumentKey { get; set; }
            public string RowKey { get; set; }
            // Preview: the body (cut-list item or solid body) of the row to show, or empty for the whole document.
            public string Item { get; set; }
            public Output[] Outputs { get; set; }
            public string Folder { get; set; }
            // What a folder is being chosen for (browse): "library", "batch", or the export folder.
            public string Purpose { get; set; }
            public string PresetsJson { get; set; }
            public string ActivePreset { get; set; }
            public string PresetName { get; set; }
            public string PresetJson { get; set; }
            // Export: how many of the scanned assembly are being built (quantities are multiplied by it), and for the
            // report, the window's details of each output (see ReportColumns).
            public int BuildQuantity { get; set; }
            // Batch: a file to open, a list of files to queue directly for the background worker, and whether a folder's subfolders are listed too.
            public string Path { get; set; }
            public string[] Paths { get; set; }
            public bool Subfolders { get; set; }
            public string[][] Report { get; set; }
            // Export: when to run it ("now", or a local time such as "2026-12-03T17:00:00"); Exports page: a job's id.
            public string When { get; set; }
            // With a later time: "daily", "weekdays" or "weekly", or nothing for once.
            public string Repeat { get; set; }
            // Background export save policy for modified documents: ""/"ask" (confirm), "save", or "skip" (export last saved).
            public string SavePolicy { get; set; }
            public string Id { get; set; }
        }

        // One file to write: a 3D export of a row ("model") or one flat pattern of it ("flat", with its cut-list item).
        private sealed class Output
        {
            public string Row { get; set; }
            public string Kind { get; set; }
            public string Format { get; set; }
            public string Item { get; set; }
            public string File { get; set; }
        }

        // Runs on SolidWorks' main thread for each request from the window, and always answers it.
        private void Handle(Session current, string line)
        {
            if (current.Ended || app == null) return;
            Request message = null;
            string unreadable = null;
            try { message = Serializer().Deserialize<Request>(line); }
            catch (Exception error) { unreadable = error.Message; }
            if (message == null)
            {
                var number = Regex.Match(line ?? "", "\"RequestId\"\\s*:\\s*(\\d+)");
                int id;
                current.RequestId = number.Success && Int32.TryParse(number.Groups[1].Value, out id) ? id : 0;
                current.Warnings.Clear();
                Reply(current, new { type = "error", message = "The add-in couldn't read that request from the window" +
                    (unreadable == null ? "." : " (" + unreadable + ").") + " Nothing was exported." });
                current.RequestId = 0;
                return;
            }
            handling = true;
            current.RequestId = message.RequestId;
            current.Warnings.Clear();
            try
            {
                var settings = message.Settings != null ? message.Settings.Clean() : ExportSettings.Load();
                // Settings are saved only by Save settings, by an export (which keeps the settings it used) and with presets.
                if (message.Settings != null && SavesSettings(message.Action)) settings.Save();
                switch (message.Action)
                {
                    case "save":
                        Reply(current, new { type = "saved" });
                        return;
                    case "presets":
                        PresetStore.Save(message.PresetsJson, message.ActivePreset);
                        Reply(current, new { type = "presets" });
                        return;
                    case "presetExport":
                        Reply(current, ExportPreset(message, current));
                        return;
                    case "presetImport":
                        Reply(current, ImportPreset(current));
                        return;
                    case "teamPresets":
                        Reply(current, new { type = "teamPresets", presets = PresetStore.Load(settings.TeamPresetsFolder) });
                        return;
                    case "diagnostics":
                        Reply(current, SaveDiagnosticsBundle(current, settings));
                        return;
                    case "browse":
                        Reply(current, BrowseFolder(current, message.Folder, message.Purpose));
                        return;
                    case "openFolder":
                        Reply(current, OpenFolder(message.Folder));
                        return;
                    case "listFolder":
                        Reply(current, ListFolder(message.Folder, message.Subfolders));
                        return;
                    case "openFile":
                        Reply(current, OpenBatchFile(current, message.Path, settings));
                        return;
                    case "closeFile":
                        Reply(current, CloseBatchFile(current, message.DocumentKey));
                        return;
                    case "batchQueue":
                        Reply(current, EnqueueBatchFiles(message.Paths, settings, message.BuildQuantity, message.SavePolicy));
                        return;
                    case "selectDocument":
                    {
                        var chosen = FindDocument(message.DocumentKey);
                        if (chosen == null)
                        {
                            Reply(current, EmptyScan(current, "That document is no longer open. The list was updated.", false));
                            return;
                        }
                        Reply(current, Scan(current, chosen, settings));
                        return;
                    }
                    case "refresh":
                    {
                        // With no document (or its document closed), Refresh loads the active part or assembly.
                        var target = IsOpen(current.Document) ? current.Document : null;
                        if (target == null)
                        {
                            var active = app.ActiveDoc as IModelDoc2;
                            target = IsExportable(active) && active.Visible ? active : OpenModels().FirstOrDefault();
                        }
                        if (target == null)
                        {
                            Reply(current, EmptyScan(current, "No parts or assemblies are open. Open one in SolidWorks, then click Refresh.", false));
                            return;
                        }
                        Reply(current, Scan(current, target, settings));
                        return;
                    }
                    case "preview":
                        Reply(current, String.IsNullOrEmpty(message.Item) ? Preview(current, message.RowKey)
                            : BodyPreview(current, message.RowKey, message.Item));
                        return;
                    case "export":
                        // Now or later, in a SolidWorks of its own, out of sight (Queue.cs, Background.cs), or now in
                        // the user's own SolidWorks when they've chosen that.
                        Reply(current, ExportRequested(current, message, settings));
                        return;
                    case "queueList":
                        Reply(current, QueueList(null));
                        return;
                    case "queueRemove":
                        Reply(current, RemoveQueued(message.Id));
                        return;
                    case "queueRetry":
                        Reply(current, RetryFailed(message.Id));
                        return;
                    case "queueRunNow":
                        Reply(current, RunAllNow());
                        return;
                    default:
                        throw new InvalidOperationException("Unknown request from the window: " + message.Action);
                }
            }
            catch (Exception error)
            {
                Reply(current, new { type = "error", message = error.Message });
            }
            finally
            {
                handling = false;
                current.RequestId = 0;
                current.Warnings.Clear();
                lastDocuments = DocumentsSnapshot(current);
            }
        }

        private static bool SavesSettings(string action)
        {
            return action == "save" || action == "export" || action == "presets";
        }

        // Asks for the export folder with Windows' own folder picker (the Explorer-style one, with the address bar,
        // Quick access and search), owned by the Auto Export window. Falls back to the older folder tree if Windows
        // won't show it. An empty path means the user canceled.
        private object BrowseFolder(Session current, string start, string purpose)
        {
            var window = current.Window();
            string title = purpose == "library" ? "Choose a folder of purchased, vendor or library parts"
                : purpose == "drawings" ? "Choose a folder to search for drawings"
                : purpose == "teamPresets" ? "Choose a shared folder of team preset files"
                : purpose == "batch" ? "Choose a folder of parts and assemblies to export" : "Choose the folder to export to";
            string button = purpose == "library" || purpose == "batch" || purpose == "drawings" ? "Add folder"
                : purpose == "teamPresets" ? "Use folder" : "Export here";
            string chosen;
            if (PickFolder(window, start, title, button, out chosen)) return new { type = "folder", path = chosen ?? "" };
            using (var dialog = new System.Windows.Forms.FolderBrowserDialog {
                Description = title, ShowNewFolderButton = purpose != "library" && purpose != "batch" && purpose != "drawings" && purpose != "teamPresets"
            })
            {
                if (!String.IsNullOrEmpty(start) && Directory.Exists(start)) dialog.SelectedPath = start;
                var result = window == IntPtr.Zero ? dialog.ShowDialog() : dialog.ShowDialog(new OwnerWindow(window));
                return new { type = "folder", path = result == System.Windows.Forms.DialogResult.OK ? dialog.SelectedPath : "" };
            }
        }

        // The Windows Vista-and-later file dialog in folder mode (IFileOpenDialog with FOS_PICKFOLDERS). True when it
        // was shown, with `chosen` null if the user canceled; false if it couldn't be shown at all.
        private static bool PickFolder(IntPtr owner, string start, string title, string button, out string chosen)
        {
            chosen = null;
            IFileDialog dialog = null;
            try { dialog = (IFileDialog)new FileOpenDialog(); }
            catch (Exception) { return false; }
            try
            {
                uint options;
                dialog.GetOptions(out options);
                // Pick folders, real file-system folders only, and they must exist.
                dialog.SetOptions(options | 0x20 | 0x40 | 0x800);
                dialog.SetTitle(title);
                dialog.SetOkButtonLabel(button);
                if (!String.IsNullOrEmpty(start) && Directory.Exists(start))
                {
                    try
                    {
                        IShellItem folder;
                        SHCreateItemFromParsingName(start, IntPtr.Zero, typeof(IShellItem).GUID, out folder);
                        if (folder != null) dialog.SetFolder(folder);
                    }
                    catch (Exception) { }
                }
                int shown = dialog.Show(owner);
                // ERROR_CANCELLED as an HRESULT.
                if (shown == unchecked((int)0x800704C7)) return true;
                if (shown != 0) return false;
                IShellItem result;
                dialog.GetResult(out result);
                string path;
                // SIGDN_FILESYSPATH
                result.GetDisplayName(0x80058000, out path);
                chosen = path;
                return true;
            }
            catch (Exception) { return false; }
            finally { Marshal.ReleaseComObject(dialog); }
        }

        [ComImport, Guid("DC1C5A9C-E88A-4dde-A5A1-60F82A20AEF7")]
        private class FileOpenDialog { }

        // IFileDialog (with IModalWindow's Show first), in vtable order; only the members used are called.
        [ComImport, Guid("42f85136-db7e-439c-85f1-e4075d135fc8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IFileDialog
        {
            [PreserveSig] int Show(IntPtr parent);
            void SetFileTypes(uint count, IntPtr filters);
            void SetFileTypeIndex(uint index);
            void GetFileTypeIndex(out uint index);
            void Advise(IntPtr events, out uint cookie);
            void Unadvise(uint cookie);
            void SetOptions(uint options);
            void GetOptions(out uint options);
            void SetDefaultFolder(IShellItem folder);
            void SetFolder(IShellItem folder);
            void GetFolder(out IShellItem folder);
            void GetCurrentSelection(out IShellItem item);
            void SetFileName([MarshalAs(UnmanagedType.LPWStr)] string name);
            void GetFileName([MarshalAs(UnmanagedType.LPWStr)] out string name);
            void SetTitle([MarshalAs(UnmanagedType.LPWStr)] string title);
            void SetOkButtonLabel([MarshalAs(UnmanagedType.LPWStr)] string text);
            void SetFileNameLabel([MarshalAs(UnmanagedType.LPWStr)] string label);
            void GetResult(out IShellItem item);
            void AddPlace(IShellItem item, int placement);
            void SetDefaultExtension([MarshalAs(UnmanagedType.LPWStr)] string extension);
            void Close(int result);
            void SetClientGuid(ref Guid guid);
            void ClearClientData();
            void SetFilter(IntPtr filter);
        }

        [ComImport, Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IShellItem
        {
            void BindToHandler(IntPtr context, ref Guid handler, ref Guid interfaceId, out IntPtr result);
            void GetParent(out IShellItem parent);
            void GetDisplayName(uint form, [MarshalAs(UnmanagedType.LPWStr)] out string name);
            void GetAttributes(uint mask, out uint attributes);
            void Compare(IShellItem other, uint hint, out int order);
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = false)]
        private static extern void SHCreateItemFromParsingName(string path, IntPtr context,
            [MarshalAs(UnmanagedType.LPStruct)] Guid interfaceId, out IShellItem item);

        private static object OpenFolder(string folder)
        {
            if (String.IsNullOrEmpty(folder) || !Directory.Exists(folder))
                throw new InvalidOperationException("The folder " + folder + " doesn't exist.");
            Process.Start(new ProcessStartInfo("explorer.exe", "\"" + folder + "\"") { UseShellExecute = true });
            return new { type = "done", message = "" };
        }
    }
}
