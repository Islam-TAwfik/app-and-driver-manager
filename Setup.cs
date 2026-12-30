// Installs App and Driver Manager from its own exe, and removes it again.
// Installing asks Windows for permission once and adds a scheduled task that starts the installer part (--worker) as administrator.
// The window itself keeps normal rights. The task runs only the exe in Program Files, which only administrators can change, and only for this user.
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Markup;
using Microsoft.Win32;

static class Setup
{
    public const string KeyName = "App and Driver Manager";
    const string Name = KeyName, TaskPrefix = "App and Driver Manager S-";
    const string Key = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\App and Driver Manager";
    static string Special(Environment.SpecialFolder f) { return Environment.GetFolderPath(f); }
    public static readonly string Folder = Path.Combine(Special(Environment.SpecialFolder.ProgramFiles), Name), Exe = Path.Combine(Folder, "AppDriverManager.exe");
    static readonly string DesktopLink = Path.Combine(Special(Environment.SpecialFolder.CommonDesktopDirectory), Name + ".lnk"), StartLink = Path.Combine(Special(Environment.SpecialFolder.CommonPrograms), Name + ".lnk");
    public static string Self { get { return Assembly.GetExecutingAssembly().Location; } }
    public static bool IsInstalledCopy { get { return string.Equals(Self, Exe, StringComparison.OrdinalIgnoreCase); } }
    static string UserSid { get { using (var id = WindowsIdentity.GetCurrent()) return id.User.Value; } }

    // ---- As administrator

    public static int Install(string userSid, bool desktop, bool start)
    {
        try
        {
            Directory.CreateDirectory(Folder);
            // Read and write, not copy: a copy keeps the "came from the internet" mark.
            if (!IsInstalledCopy) Put(File.ReadAllBytes(Self), Exe, null);
            Link(DesktopLink, desktop); Link(StartLink, start);
            // A standard user types another account's password. That account cannot start things in this user's session, so Windows keeps asking them.
            if (userSid == UserSid) AddTask(userSid);
            Register(SelfUpdate.Own);
            return 0;
        }
        catch (Exception e) { return e.HResult != 0 ? e.HResult : 1; }
    }

    // Puts a new exe in place. A running exe can be renamed but not overwritten, so the old one moves aside, and back again if anything goes wrong.
    public static void Put(byte[] bytes, string exe, Version expected)
    {
        foreach (string f in Directory.GetFiles(Path.GetDirectoryName(exe), Path.GetFileName(exe) + ".*.old")) try { File.Delete(f); } catch (Exception) { } // still running
        string id = Guid.NewGuid().ToString("N"), fresh = exe + "." + id + ".new", old = exe + "." + id + ".old";
        try
        {
            File.WriteAllBytes(fresh, bytes);
            if (expected != null)
            {
                // A file with another version inside would be downloaded again at every start.
                var n = AssemblyName.GetAssemblyName(fresh);
                if (n.Name != "AppDriverManager" || SelfUpdate.Short(n.Version) != expected) throw new InvalidDataException(L.T("الملف لا يطابق رقم الإصدار", "The file does not match its version number"));
            }
            bool had = File.Exists(exe);
            if (had) File.Move(exe, old);
            try { File.Move(fresh, exe); } catch (Exception) { if (had) File.Move(old, exe); throw; }
            if (had) try { File.Delete(old); } catch (Exception) { }
        }
        finally { File.Delete(fresh); }
    }

    // The entry in Windows' list of installed programs.
    public static void Register(Version version)
    {
        using (var root = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64))
        using (var k = root.CreateSubKey(Key))
        {
            k.SetValue("DisplayName", Name); k.SetValue("DisplayVersion", version.ToString());
            k.SetValue("Publisher", "Islam Tawfik"); k.SetValue("DisplayIcon", Exe); k.SetValue("InstallLocation", Folder);
            k.SetValue("UninstallString", "\"" + Exe + "\" --uninstall"); k.SetValue("QuietUninstallString", "\"" + Exe + "\" --remove");
            k.SetValue("EstimatedSize", (int)(new FileInfo(Exe).Length / 1024), RegistryValueKind.DWord);
            k.SetValue("NoModify", 1, RegistryValueKind.DWord); k.SetValue("NoRepair", 1, RegistryValueKind.DWord);
        }
    }

    public static int Remove()
    {
        try
        {
            dynamic root = Tasks().GetFolder("\\");
            var names = new List<string>();
            foreach (dynamic t in root.GetTasks(1)) if (((string)t.Name).StartsWith(TaskPrefix)) names.Add((string)t.Name);
            foreach (string n in names) root.DeleteTask(n, 0);
            Link(DesktopLink, false); Link(StartLink, false);
            using (var r = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64)) r.DeleteSubKeyTree(Key, false);
            // This exe is running, so a small command waits for it to end. It removes only our files, and the folder if it is then empty.
            string cmd = "/d /c \"for /l %i in (1,1,60) do (del /q \"" + Exe + "\" \"" + Exe + ".*.old\" 2>nul & if not exist \"" + Exe + "\" (rmdir \"" + Folder + "\" & exit) & ping -n 2 127.0.0.1 >nul)\"";
            Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"), cmd) { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Environment.SystemDirectory });
            return 0;
        }
        catch (Exception e) { return e.HResult != 0 ? e.HResult : 1; }
    }

    static void Link(string file, bool wanted)
    {
        if (!wanted) { File.Delete(file); return; }
        dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell"));
        dynamic l = shell.CreateShortcut(file);
        l.TargetPath = Exe; l.WorkingDirectory = Folder; l.Description = L.T("يحدّث التعريفات والبرامج ويزيل البرامج", "Updates drivers and programs, and removes programs"); l.Save();
    }

    public static dynamic Tasks()
    {
        dynamic s = Activator.CreateInstance(Type.GetTypeFromProgID("Schedule.Service"));
        s.Connect(); return s;
    }

    static void AddTask(string sid)
    {
        dynamic service = Tasks(), d = service.NewTask(0);
        d.RegistrationInfo.Description = "Starts the installer part of App and Driver Manager as administrator, when you press Update.";
        d.Principal.UserId = sid; d.Principal.LogonType = 3; d.Principal.RunLevel = 1; // 3 = only while signed in, 1 = highest rights
        var s = d.Settings;
        s.DisallowStartIfOnBatteries = false; s.StopIfGoingOnBatteries = false; s.ExecutionTimeLimit = "PT0S"; s.MultipleInstances = 0; s.Priority = 5;
        dynamic a = d.Actions.Create(0);
        a.Path = Exe; a.Arguments = "--worker $(Arg0)"; a.WorkingDirectory = Folder;
        // Administrators and Windows: everything. This user: read and start.
        service.GetFolder("\\").RegisterTaskDefinition("App and Driver Manager " + sid, d, 6, null, null, 3, "D:P(A;;FA;;;BA)(A;;FA;;;SY)(A;;GRGX;;;" + sid + ")");
    }

    // ---- With normal rights

    // Starts the installer part without a Windows prompt. False when that is not set up.
    public static bool StartTask(string pipe)
    {
        if (!IsInstalledCopy) return false;
        try { Tasks().GetFolder("\\").GetTask("App and Driver Manager " + UserSid).Run(pipe); return true; }
        catch (Exception) { return false; }
    }

    static int Elevated(string args)
    {
        using (var p = Process.Start(new ProcessStartInfo(Self, args) { UseShellExecute = true, Verb = "runas" })) { p.WaitForExit(); return p.ExitCode; }
    }

    public static int Uninstall()
    {
        var opt = L.Ar ? MessageBoxOptions.RtlReading | MessageBoxOptions.RightAlign : MessageBoxOptions.None;
        string title = L.T("مدير البرامج والتعريفات", Name);
        if (MessageBox.Show(L.T("هل تريد إزالة مدير البرامج والتعريفات من هذا الكمبيوتر؟ ستبقى التعريفات والبرامج التي حدّثها كما هي.", "Remove App and Driver Manager from this PC? The drivers and programs it updated stay as they are."),
            title, MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No, opt) != MessageBoxResult.Yes) return 0;
        if (!Signals.QuitInstalled())
        {
            MessageBox.Show(L.T("البرنامج مفتوح ويعمل الآن. انتظر حتى ينتهي أو أغلقه، ثم حاول مرة أخرى.", "The program is open and working. Let it finish or close it, then try again."), title, MessageBoxButton.OK, MessageBoxImage.Warning, MessageBoxResult.OK, opt); return 1;
        }
        int code;
        try { code = Elevated("--remove"); }
        catch (Win32Exception e) { if (e.NativeErrorCode == 1223) return 0; code = e.HResult; }
        if (code != 0) { MessageBox.Show(Marshal.GetExceptionForHR(code) == null ? code.ToString() : Marshal.GetExceptionForHR(code).Message, title, MessageBoxButton.OK, MessageBoxImage.Error, MessageBoxResult.OK, opt); return code; }
        try { AutoStart.On = false; } catch (Exception) { }
        foreach (string f in new[] { MainUi.SettingsFile, CatalogCache.File }) try { File.Delete(f); } catch (Exception) { }
        try { Directory.Delete(Path.GetDirectoryName(MainUi.SettingsFile)); } catch (Exception) { }
        return 0;
    }

    // Keeps the title bar of a window made from Window.xaml and puts other content under it.
    public static Grid Body(Window w, string xaml)
    {
        var root = (Grid)w.FindName("Root");
        var bar = root.Children[0]; root.Children.Clear(); root.RowDefinitions.Clear();
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(44) }); root.RowDefinitions.Add(new RowDefinition());
        root.Children.Add(bar);
        Grid body;
        using (var s = new StreamReader(Assembly.GetExecutingAssembly().GetManifestResourceStream(xaml))) body = (Grid)XamlReader.Parse(s.ReadToEnd());
        Grid.SetRow(body, 1); root.Children.Add(body);
        return body;
    }

    // The setup window. next is what to start once it has closed.
    public static Window Window(bool dark, Action<string> next)
    {
        var w = MainUi.LoadWindow(dark);
        w.Width = 540; w.Height = 400; w.MinWidth = w.MinHeight = 0; w.ResizeMode = ResizeMode.CanMinimize;
        var body = Body(w, "Setup.xaml");
        Func<string, Button> button = delegate(string n) { return (Button)(body.FindName(n) ?? w.FindName(n)); };
        var desktop = (CheckBox)body.FindName("Desktop"); var start = (CheckBox)body.FindName("Start"); var problem = (TextBlock)body.FindName("Problem");
        bool had = File.Exists(Exe), busy = false;
        if (had) { desktop.IsChecked = File.Exists(DesktopLink); start.IsChecked = File.Exists(StartLink); }
        button("Max").Visibility = Visibility.Collapsed;
        Action texts = delegate
        {
            w.FlowDirection = L.Ar ? FlowDirection.RightToLeft : FlowDirection.LeftToRight;
            w.Language = XmlLanguage.GetLanguage(L.Ar ? "ar" : "en-US");
            w.Title = ((TextBlock)w.FindName("AppName")).Text = L.T("مدير البرامج والتعريفات", Name);
            button("Lang").Content = L.Ar ? "English" : "العربية";
            ((TextBlock)body.FindName("Title")).Text = had ? L.T("تحديث مدير البرامج والتعريفات", "Update App and Driver Manager") : L.T("تثبيت مدير البرامج والتعريفات", "Install App and Driver Manager");
            ((TextBlock)body.FindName("About")).Text = L.T("سيطلب ويندوز إذنك مرة واحدة الآن. بعدها يعمل البرنامج بصلاحية المدير عند التحديث دون أن يسألك.",
                "Windows asks for your permission once, now. After that, App and Driver Manager installs updates as administrator without asking.");
            desktop.Content = L.T("اختصار على سطح المكتب", "Desktop shortcut"); start.Content = L.T("اختصار في قائمة ابدأ", "Start menu shortcut");
            button("Install").Content = busy ? L.T("جاري التثبيت", "Installing") : had ? L.T("تحديث", "Update") : L.T("تثبيت", "Install");
            button("Portable").Content = L.T("تشغيل بدون تثبيت", "Run without installing");
        };
        texts();
        button("Close").Click += delegate { w.Close(); };
        button("Min").Click += delegate { w.WindowState = WindowState.Minimized; };
        button("Lang").Click += delegate { L.Ar = !L.Ar; MainUi.SaveLanguage(); texts(); };
        button("Portable").Click += delegate { next(Self); w.Close(); };
        w.Closing += delegate(object s, CancelEventArgs e) { e.Cancel = busy; };
        button("Install").Click += async delegate
        {
            string args = "--install " + UserSid + (desktop.IsChecked == true ? " --desktop" : "") + (start.IsChecked == true ? " --start" : "");
            busy = true; body.IsEnabled = false; problem.Visibility = Visibility.Collapsed; texts();
            string error = null;
            try { int code = await Task.Run(delegate { return Elevated(args); }); if (code != 0) { var x = Marshal.GetExceptionForHR(code); error = L.T("لم يكتمل التثبيت: ", "Setup did not finish: ") + (x == null ? code.ToString() : x.Message); } }
            catch (Win32Exception e) { error = e.NativeErrorCode == 1223 ? L.T("لم يبدأ التثبيت لأن إذن ويندوز رُفض.", "Nothing was installed because the Windows permission was declined.") : e.Message; }
            busy = false; body.IsEnabled = true;
            if (error == null) { next(Exe); w.Close(); return; }
            problem.Text = error; problem.Visibility = Visibility.Visible; texts();
        };
        return w;
    }
}
