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

[assembly: ComVisible(false)]
[assembly: AssemblyTitle("Export")]
[assembly: AssemblyVersion("0.1.0.0")]

namespace RRay.Export
{
    [Guid("1E64973B-2FDF-42A5-9976-1B3E2C715FC4")]
    [ComVisible(true)]
    [ProgId("RRay.Export.Addin")]
    [ClassInterface(ClassInterfaceType.AutoDispatch)]
    public sealed partial class AddIn : ISwAddin
    {
        // Shown in the window. Keep in step with AssemblyVersion above and window/tauri.conf.json.
        public const string Version = "0.1.0";
        private const int GroupId = 681207;
        private const string SharedHostAddinGuid = "{7D4C8E32-4B9A-4D21-9E5F-2A7C1E6B8F41}";
        private const string CommandTabName = "RRay Tools";
        private const string WindowExe = "rray-export.exe";
        private ISldWorks app;
        // The same, for the static export helpers (set and cleared with it).
        private static ISldWorks SolidWorksApp;
        private ICommandManager commands;
        private int addinCookie;
        private readonly int[] menuCommandIds = { -1, -1, -1, -1 };
        // Posts work from the window's reader thread back to SolidWorks' main thread, where API calls must run.
        private System.Windows.Forms.Control dispatcher;
        private Session session;
        // While the window is open, keeps its document list in step with the documents open in SolidWorks.
        private System.Windows.Forms.Timer documentWatcher;
        private string lastDocuments;
        // True while a request from the window is being handled, so the watcher doesn't report the windows and
        // configuration switches an export makes.
        private bool handling;
        // Requests from the window waiting their turn. A request can show a dialog, which keeps SolidWorks' message
        // loop running and would otherwise start the next request in the middle of this one.
        private readonly Queue<KeyValuePair<Session, string>> requests = new Queue<KeyValuePair<Session, string>>();
        private bool draining;

        [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr window);
        [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr window, int command);
        [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr window);

        // Registration and the SolidWorks command

        [ComRegisterFunction]
        public static void Register(Type type)
        {
            using (var key = Registry.LocalMachine.CreateSubKey(@"SOFTWARE\SOLIDWORKS\AddIns\" + type.GUID.ToString("B")))
            {
                key.SetValue("", 0, RegistryValueKind.DWord);
                key.SetValue("Title", "Export");
                key.SetValue("Description", "Export parts and assemblies to STEP and other 3D formats, and sheet metal to DXF or DWG flat patterns.");
                string icon = Path.Combine(Path.GetDirectoryName(type.Assembly.Location), "icons", "export_16.png");
                if (File.Exists(icon)) key.SetValue("Icon Path", icon);
            }
        }

        [ComUnregisterFunction]
        public static void Unregister(Type type)
        {
            Registry.LocalMachine.DeleteSubKeyTree(@"SOFTWARE\SOLIDWORKS\AddIns\" + type.GUID.ToString("B"), false);
            Registry.CurrentUser.DeleteSubKeyTree(@"SOFTWARE\SOLIDWORKS\AddInsStartup\" + type.GUID.ToString("B"), false);
        }

        public bool ConnectToSW(object solidWorks, int cookie)
        {
            app = (ISldWorks)solidWorks;
            SolidWorksApp = app;
            addinCookie = cookie;
            try
            {
                string workerPipe = System.Environment.GetEnvironmentVariable(InProcessPipeEnv);
                if (!String.IsNullOrEmpty(workerPipe))
                {
                    string logSuffix = System.Environment.GetEnvironmentVariable(InProcessLogSuffixEnv);
                    if (!String.IsNullOrEmpty(logSuffix)) ExportLog.SetSuffix(logSuffix);
                    dispatcher = new System.Windows.Forms.Control();
                    if (dispatcher.Handle == IntPtr.Zero)
                        throw new InvalidOperationException("Could not create the add-in's message window.");
                    try { MathUtility = LateCall(app, "GetMathUtility"); } catch (Exception) { MathUtility = null; }
                    StartInProcessPipeServer(workerPipe);
                    return true;
                }
                if (!app.SetAddinCallbackInfo2(0, this, cookie))
                    throw new InvalidOperationException("SolidWorks could not register the add-in callbacks.");
                dispatcher = new System.Windows.Forms.Control();
                if (dispatcher.Handle == IntPtr.Zero)
                    throw new InvalidOperationException("Could not create the add-in's message window.");
                commands = app.GetCommandManager(cookie);
                try { MathUtility = LateCall(app, "GetMathUtility"); } catch (Exception) { MathUtility = null; }
                if (IsRRayToolsHostActive())
                {
                    try { commands.RemoveCommandGroup(GroupId); } catch (Exception) { }
                }
                else
                {
                    int error = 0;
                    // Built fresh on every start, icon included (see CutList for why).
                    var group = commands.CreateCommandGroup2(GroupId, "Export",
                        "Export parts, assemblies and flat patterns", "Export", -1, true, ref error);
                    if (group == null)
                        throw new InvalidOperationException("Could not create the command group (" + error + ").");

                    string iconFolder = Path.Combine(Path.GetDirectoryName(typeof(AddIn).Assembly.Location), "icons");
                    var icons = new[] { 20, 32, 40, 64, 96, 128 }.Select(size =>
                        Path.Combine(iconFolder, "export_" + size + ".png")).ToArray();
                    bool hasIcons = icons.All(File.Exists);
                    if (hasIcons)
                    {
                        group.IconList = icons;
                        group.MainIconList = icons;
                    }

                    // SolidWorks only draws a command's icon in its menu when the command group also has a toolbar.
                    var index = group.AddCommandItem2("Export Files", -1,
                        "Export the active part or assembly to STEP and other formats, and its sheet metal to flat patterns",
                        "Export Files", hasIcons ? 0 : -1, "OpenExport", "CanOpen", 1,
                        (int)(swCommandItemType_e.swMenuItem | swCommandItemType_e.swToolbarItem));
                    group.HasMenu = true;
                    group.HasToolbar = true;
                    if (index < 0 || !group.Activate())
                        throw new InvalidOperationException("Could not activate the export command.");
                }
                return true;
            }
            catch (Exception error)
            {
                Show(error.Message, swMessageBoxIcon_e.swMbStop);
                DisconnectFromSW();
                return false;
            }
        }

        public bool DisconnectFromSW()
        {
            StopInProcessPipeServer();
            if (session != null)
            {
                RestoreLightweight(session);
                try { if (!session.Process.HasExited) session.Process.Kill(); } catch (Exception) { }
                session = null;
            }
            StopDocumentWatcher();
            if (dispatcher != null) { dispatcher.Dispose(); dispatcher = null; }
            RemoveToolsMenuItems();
            if (commands != null) commands.RemoveCommandGroup(GroupId);
            commands = null;
            app = null;
            SolidWorksApp = null;
            return true;
        }

        public int CanOpen()
        {
            return app != null ? 1 : 0;
        }

        private bool IsRRayToolsHostActive()
        {
            try
            {
                if (app != null && app.GetAddInObject(SharedHostAddinGuid) != null)
                    return true;
                using (var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\SolidWorks\AddIns\" + SharedHostAddinGuid))
                {
                    if (key == null) return false;
                }
                using (var startup = Registry.CurrentUser.OpenSubKey(@"SOFTWARE\SolidWorks\AddInsStartup\" + SharedHostAddinGuid))
                {
                    return startup != null && Convert.ToInt32(startup.GetValue("", 0)) == 1;
                }
            }
            catch { return false; }
        }

        private void RemoveOwnTab(int documentType, string tabName)
        {
            try
            {
                var tab = commands != null ? commands.GetCommandTab(documentType, tabName) : null;
                if (tab != null) commands.RemoveCommandTab(tab);
            }
            catch { }
        }

        private void AddToSharedTab(int documentType, int commandId)
        {
            if (commandId == 0) return;
            var tab = GetOrCreateSharedTab(documentType);
            if (tab == null) return;
            var boxes = tab.CommandTabBoxes() as object[];
            if (boxes != null)
            {
                foreach (object boxObj in boxes)
                {
                    var box = boxObj as CommandTabBox;
                    if (box == null) continue;
                    object idsObj, textObj;
                    box.GetCommands(out idsObj, out textObj);
                    var ids = idsObj as int[];
                    if (ids != null && ids.Contains(commandId)) return;
                }
            }
            tab.AddCommandTabBox().AddCommands(
                new[] { commandId },
                new[] { (int)swCommandTabButtonTextDisplay_e.swCommandTabButton_TextBelow });
        }

        private CommandTab GetOrCreateSharedTab(int documentType)
        {
            CommandTab primary = null;
            var tabs = commands.CommandTabs(documentType) as object[];
            if (tabs != null)
            {
                foreach (object tabObj in tabs)
                {
                    var existing = tabObj as CommandTab;
                    if (existing == null) continue;
                    if (string.Equals(existing.Name, CommandTabName, StringComparison.OrdinalIgnoreCase))
                    {
                        if (primary == null) primary = existing;
                        else { try { commands.RemoveCommandTab(existing); } catch { } }
                    }
                }
            }
            return primary ?? commands.AddCommandTab(documentType, CommandTabName);
        }

        private void AddToolsMenuItems(string iconPath)
        {
            int[] documentTypes =
            {
                (int)swDocumentTypes_e.swDocNONE,
                (int)swDocumentTypes_e.swDocPART,
                (int)swDocumentTypes_e.swDocASSEMBLY,
                (int)swDocumentTypes_e.swDocDRAWING
            };
            string icon = File.Exists(iconPath) ? iconPath : "";
            for (int i = 0; i < documentTypes.Length; i++)
            {
                int id = app.AddMenuItem4(
                    documentTypes[i],
                    addinCookie,
                    "Export@RRay Tools@&Tools",
                    -1,
                    "OpenExport",
                    "CanOpen",
                    "Export the active part or assembly to STEP and other formats, and its sheet metal to flat patterns",
                    icon);
                if (id <= 0)
                {
                    app.AddMenu(documentTypes[i], "RRay Tools@&Tools", -1);
                    id = app.AddMenuItem4(
                        documentTypes[i],
                        addinCookie,
                        "Export@RRay Tools@&Tools",
                        -1,
                        "OpenExport",
                        "CanOpen",
                        "Export the active part or assembly to STEP and other formats, and its sheet metal to flat patterns",
                        icon);
                }
                menuCommandIds[i] = id;
            }
        }

        private void RemoveToolsMenuItems()
        {
            if (app == null) return;
            int[] documentTypes =
            {
                (int)swDocumentTypes_e.swDocNONE,
                (int)swDocumentTypes_e.swDocPART,
                (int)swDocumentTypes_e.swDocASSEMBLY,
                (int)swDocumentTypes_e.swDocDRAWING
            };
            for (int i = 0; i < menuCommandIds.Length; i++)
            {
                if (menuCommandIds[i] <= 0) continue;
                try { app.RemoveFromMenu(menuCommandIds[i], documentTypes[i], 0, false); } catch { }
                menuCommandIds[i] = -1;
            }
        }

        // Opens the window on the active part or assembly (or empty, when neither is active).
        public void OpenExport()
        {
            try
            {
                var active = app.ActiveDoc as IModelDoc2;
                if (!IsExportable(active)) active = null;
                if (session != null && !session.Ended)
                {
                    session.Focus();
                    if (active != null && !ReferenceEquals(active, session.Document))
                        Push(session, new {
                            type = "documents", push = true, documents = OpenDocuments(), document = DocumentKey(session.Document),
                            suggest = DocumentKey(active), suggestTitle = active.GetTitle()
                        });
                    return;
                }
                StartSession(active);
            }
            catch (Exception error)
            {
                Show(error.Message, swMessageBoxIcon_e.swMbStop);
            }
        }

        private static bool IsExportable(IModelDoc2 model)
        {
            return model != null && (model is IPartDoc || model is IAssemblyDoc);
        }

        // Configurations

        private static string ActiveConfiguration(IModelDoc2 model)
        {
            if (model == null) return "";
            try
            {
                var configuration = model.GetActiveConfiguration() as IConfiguration;
                return configuration == null ? "" : configuration.Name ?? "";
            }
            catch (COMException) { return ""; }
        }

        private static List<string> ConfigurationNames(IModelDoc2 model)
        {
            var names = new List<string>();
            if (model == null) return names;
            try
            {
                var raw = model.GetConfigurationNames() as Array;
                if (raw != null) foreach (var name in raw) if (name != null) names.Add(name.ToString());
            }
            catch (COMException) { }
            return names;
        }

        private static bool Activate(IModelDoc2 model, string configuration)
        {
            if (String.IsNullOrEmpty(configuration) || configuration == ActiveConfiguration(model)) return true;
            try { return model.ShowConfiguration2(configuration) && ActiveConfiguration(model) == configuration; }
            catch (COMException) { return false; }
        }

        // Switches `model` back to the configuration it was on. If SolidWorks refuses (twice), the reply says so.
        private static void SwitchBack(Session current, IModelDoc2 model, string configuration)
        {
            if (String.IsNullOrEmpty(configuration) || Activate(model, configuration) || Activate(model, configuration)) return;
            string title;
            try { title = model.GetTitle(); } catch (COMException) { title = "A document"; }
            current.Warnings.Add(title + " was left on configuration " + ActiveConfiguration(model) + " because SolidWorks wouldn't switch it back to " +
                configuration + ". Switch it back in SolidWorks.");
        }

        private void Show(string message, swMessageBoxIcon_e icon)
        {
            if (app != null) app.SendMsgToUser2(message, (int)icon, (int)swMessageBoxBtn_e.swMbOk);
        }
    }
}
