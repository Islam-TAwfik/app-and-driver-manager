// Removes a program with its own uninstaller, then finds what that left behind.
// Nothing left behind is deleted without being shown first. Files go to the Recycle Bin, and registry keys are saved to a .reg file before they go.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Management;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading;
using Microsoft.Win32;

class Program
{
    public string Name = "", Publisher = "", Version = "", Location = "", Command = "", Icon = "", KeyName = "";
    public long Size; public DateTime Date; public bool Machine; public RegistryView View;
    public string KeyPath { get { return (Machine ? "HKLM" : "HKCU") + "\\" + Programs.Root + "\\" + KeyName; } }
    // Other programs often stop working without these.
    public bool Shared { get { return Regex.IsMatch(Name, @"redistributable|runtime|\.NET|shared framework|driver|chipset|management engine|hosting", RegexOptions.IgnoreCase); } }
}

static class Programs
{
    public const string Root = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall";

    // The same list as Settings > Apps, without Store apps.
    public static List<Program> List()
    {
        var list = new List<Program>();
        foreach (bool machine in new[] { true, false })
            foreach (var view in machine ? new[] { RegistryView.Registry64, RegistryView.Registry32 } : new[] { RegistryView.Registry64 })
                using (var root = RegistryKey.OpenBaseKey(machine ? RegistryHive.LocalMachine : RegistryHive.CurrentUser, view))
                using (var k = root.OpenSubKey(Root))
                    if (k != null) foreach (string s in k.GetSubKeyNames())
                            using (var a = k.OpenSubKey(s)) { var p = Read(a, s, machine, view); if (p != null) list.Add(p); }
        return list.Where(p => p.KeyName != Setup.KeyName).OrderBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    public static Program Read(RegistryKey a, string key, bool machine, RegistryView view)
    {
        if (a == null) return null;
        Func<string, string> v = delegate(string n) { return Environment.ExpandEnvironmentVariables(a.GetValue(n) as string ?? "").Trim(); };
        var p = new Program { Name = v("DisplayName"), Publisher = v("Publisher"), Version = v("DisplayVersion"), Location = v("InstallLocation").Trim('"').Replace('/', '\\'), Command = v("UninstallString"), Icon = v("DisplayIcon"), KeyName = key, Machine = machine, View = view };
        if (p.Name.Length == 0 || p.Command.Length == 0 || v("ParentKeyName").Length > 0 || Convert.ToString(a.GetValue("SystemComponent")) == "1") return null;
        try { p.Size = Convert.ToInt64(a.GetValue("EstimatedSize") ?? 0) * 1024; } catch (Exception) { }
        DateTime.TryParseExact(v("InstallDate"), "yyyyMMdd", null, System.Globalization.DateTimeStyles.None, out p.Date);
        return p;
    }

    public static bool Exists(Program p)
    {
        using (var root = RegistryKey.OpenBaseKey(p.Machine ? RegistryHive.LocalMachine : RegistryHive.CurrentUser, p.View))
        using (var k = root.OpenSubKey(Root + "\\" + p.KeyName)) return k != null;
    }

    // Splits an uninstall command into program and arguments. Some makers leave out the quotes around a path with spaces.
    public static string[] Split(string command)
    {
        var m = Regex.Match(command, @"^""([^""]+)""\s*(.*)$");
        if (m.Success) return new[] { m.Groups[1].Value, m.Groups[2].Value };
        foreach (Match e in Regex.Matches(command, @"\.exe(?=\s|$)", RegexOptions.IgnoreCase))
        {
            string f = command.Substring(0, e.Index + 4);
            if (File.Exists(f)) return new[] { f, command.Substring(e.Index + 4).Trim() };
        }
        m = Regex.Match(command, @"^(\S+)\s*(.*)$");
        return new[] { m.Groups[1].Value, m.Groups[2].Value };
    }

    // The command to run, or null when the uninstaller itself is missing.
    public static string[] Uninstaller(Program p)
    {
        var c = Split(p.Command);
        if (Regex.IsMatch(c[0], @"^(.*\\)?msiexec(\.exe)?$", RegexOptions.IgnoreCase))
        {
            // Many list the "change" command /I, which asks what to do. /X removes.
            var g = Regex.Match(c[1], @"^/[IX]\s*(\{[0-9A-F-]{36}\})$", RegexOptions.IgnoreCase);
            return new[] { Path.Combine(Environment.SystemDirectory, "msiexec.exe"), g.Success ? "/X" + g.Groups[1].Value : c[1] };
        }
        if (Regex.IsMatch(c[0], @"^winget(\.exe)?$", RegexOptions.IgnoreCase)) return new[] { Winget.Exe, c[1] + " --disable-interactivity --accept-source-agreements" };
        return Path.IsPathRooted(c[0]) && File.Exists(c[0]) ? c : null;
    }

    // Runs the program's own uninstaller and waits for it. Returns true when the program is gone from the list.
    // Many uninstallers copy themselves elsewhere and exit at once, so this follows everything they start.
    public static bool Uninstall(Program p)
    {
        var c = Uninstaller(p);
        if (c == null) return false;
        bool quiet = c[0].EndsWith("winget.exe", StringComparison.OrdinalIgnoreCase);
        var family = new HashSet<int>(); var total = Stopwatch.StartNew(); Stopwatch gone = null;
        string dir = Path.GetDirectoryName(c[0]);
        using (var start = Process.Start(new ProcessStartInfo(c[0], c[1]) { UseShellExecute = !quiet, CreateNoWindow = quiet, WorkingDirectory = string.IsNullOrEmpty(dir) || p.Location.Length > 0 && dir.StartsWith(p.Location, StringComparison.OrdinalIgnoreCase) ? Path.GetTempPath() : dir }))
        {
            if (start != null) family.Add(start.Id);
            while (total.Elapsed.TotalMinutes < 60)
            {
                Thread.Sleep(700);
                var alive = new HashSet<int>();
                using (var s = new ManagementObjectSearcher("SELECT ProcessId,ParentProcessId FROM Win32_Process")) using (var all = s.Get())
                {
                    var pairs = all.Cast<ManagementObject>().Select(o => new[] { Convert.ToInt32(o["ProcessId"]), Convert.ToInt32(o["ParentProcessId"]) }).ToList();
                    for (bool more = true; more; ) { more = false; foreach (var x in pairs) if (family.Contains(x[1]) && family.Add(x[0])) more = true; }
                    foreach (var x in pairs) if (family.Contains(x[0])) alive.Add(x[0]);
                }
                if (gone == null && !Exists(p)) gone = Stopwatch.StartNew();
                if (alive.Count == 0) { Thread.Sleep(1500); return !Exists(p); }
                if (gone != null && gone.ElapsedMilliseconds > 20000) return true; // a goodbye page in the browser can stay open for ever
            }
        }
        return !Exists(p);
    }
}

class Leftover
{
    public string Kind, Path, Value = ""; // folder, file, key, value, service, task
    public RegistryView View = RegistryView.Registry64;
    public long Size; public bool Sure = true;
    // Settings, sign-ins, sometimes the person's own work.
    public bool IsData { get { return Kind == "folder" && Path.IndexOf(@"\AppData\", StringComparison.OrdinalIgnoreCase) >= 0 && Path.IndexOf(@"\AppData\Local\Programs\", StringComparison.OrdinalIgnoreCase) < 0 && Path.IndexOf(@"\Start Menu\", StringComparison.OrdinalIgnoreCase) < 0; } }
    public bool NeedsAdmin
    {
        get
        {
            if (Kind == "service" || Kind == "task") return true;
            if (Kind == "key" || Kind == "value") return Path.StartsWith("HKLM");
            return !Path.StartsWith(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) + "\\", StringComparison.OrdinalIgnoreCase);
        }
    }
    public string Pack() { return Wire.Join("DEL", Kind, Path, Value, View == RegistryView.Registry32 ? "32" : "64"); }
    public static Leftover Unpack(string[] f) { return new Leftover { Kind = f[1], Path = f[2], Value = f[3], View = f[4] == "32" ? RegistryView.Registry32 : RegistryView.Registry64 }; }
}

static class Leftovers
{
    static string Special(Environment.SpecialFolder f) { return Environment.GetFolderPath(f).TrimEnd('\\'); }
    static readonly string Local = Special(Environment.SpecialFolder.LocalApplicationData), User = Special(Environment.SpecialFolder.UserProfile);
    static readonly string[] Roots = new[] { Special(Environment.SpecialFolder.ProgramFiles), Special(Environment.SpecialFolder.ProgramFilesX86), Special(Environment.SpecialFolder.CommonApplicationData),
        Path.Combine(Local, "Programs"), Local, Path.Combine(User, @"AppData\LocalLow"), Special(Environment.SpecialFolder.ApplicationData) };
    static readonly string[] Menus = new[] { Special(Environment.SpecialFolder.Programs), Special(Environment.SpecialFolder.CommonPrograms) };
    static readonly string[] Desktops = new[] { Special(Environment.SpecialFolder.DesktopDirectory), Special(Environment.SpecialFolder.CommonDesktopDirectory) };
    // Names of folders and keys that never belong to one program.
    static readonly Regex Common = new Regex(@"^(microsoft.*|windows.*|common files|package cache|packages|programs?|temp|google|intel|intel corporation|adobe|apple|apple computer|amd|nvidia|nvidia corporation|realtek|mozilla|acer|dell|hp|lenovo|asus|msi|samsung|oem|drivers?|system.*|startup|classes|clients|policies|registeredapplications|wow6432node|odbc|openssh|python|node\.?js|java|javasoft|installshield.*|internet explorer|modifiablewindowsapps|reference assemblies|dotnet|ssh|regid.*|softwaredistribution|usoshared|usoprivate|app and driver manager|desktop|documents|start menu|templates|cache|caches|logs?|data|update|updater|accessories|administrative tools|accessibility|maintenance)$", RegexOptions.IgnoreCase);
    static readonly Regex Inner = new Regex(@"^(bin|apps?|application|program|current|x64|x86|win64|install|installer|uninstall|framework)$", RegexOptions.IgnoreCase);

    static bool Under(string path, string folder) { return (path.TrimEnd('\\') + "\\").StartsWith(folder.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase); }

    // The name without version, bitness and notes: "WinRAR 7.23 (64-bit)" is WinRAR.
    public static string Plain(string name)
    {
        string s = Regex.Replace(name, @"\([^)]*\)", " ");
        s = Regex.Replace(s, @"\s+(version|release|v)?\s*\d+(\.\d+)+.*$", " ", RegexOptions.IgnoreCase);
        return Regex.Replace(Regex.Replace(s, @"\s+(64|32)-?bit$|\s+x(64|86)$", "", RegexOptions.IgnoreCase), @"\s+", " ").Trim(' ', '-');
    }
    static string PlainPublisher(string s) { return Regex.Replace(s, @"[,.]?\s*\b(inc|llc|ltd|gmbh|corp|corporation|co|pte|s\.?r\.?o|foundation|software foundation|team)\b\.?.*$", "", RegexOptions.IgnoreCase).Trim(' ', ',', '.'); }

    static bool GoodName(string n) { return n.Length >= 3 && !Common.IsMatch(n) && n.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 && n.Trim('.', ' ') == n; }

    // The program's own folders, from what it told Windows.
    public static List<string> OwnFolders(Program p, List<Program> others)
    {
        var list = new List<string>();
        Action<string> add = delegate(string d)
        {
            if (!Running.OwnFolder(d)) return;
            d = Path.GetFullPath(d).TrimEnd('\\');
            while (Inner.IsMatch(Path.GetFileName(d)) && Running.OwnFolder(Path.GetDirectoryName(d))) d = Path.GetDirectoryName(d);
            if (GoodName(Path.GetFileName(d)) && !UsedBy(d, others) && !list.Contains(d, StringComparer.OrdinalIgnoreCase)) list.Add(d);
        };
        string loc = p.Location.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? Path.GetDirectoryName(p.Location) : p.Location;
        add(loc);
        if (list.Count == 0) foreach (string c in new[] { Programs.Split(p.Command)[0], Regex.Replace(p.Icon, @",\s*-?\d+$", "").Trim('"') })
            try { if (Path.IsPathRooted(c) && c.IndexOf("Package Cache", StringComparison.OrdinalIgnoreCase) < 0 && c.IndexOf(@"\InstallShield", StringComparison.OrdinalIgnoreCase) < 0) add(Path.GetDirectoryName(c)); } catch (ArgumentException) { }
        return list;
    }

    // Whether another installed program lives in this folder, or this folder is inside that program.
    public static bool UsedBy(string folder, List<Program> others)
    {
        foreach (var o in others)
        {
            string loc = o.Location.TrimEnd('\\');
            if (loc.Length > 3 && Path.IsPathRooted(loc) && (Under(loc, folder) || Running.OwnFolder(loc) && Under(folder, loc))) return true;
            string exe = Programs.Split(o.Command)[0];
            if (exe.Length > 3 && Under(exe, folder) || o.Icon.Length > 3 && Under(o.Icon.Trim('"'), folder)) return true;
        }
        return false;
    }

    // folders: OwnFolders, taken before the program was removed.
    public static List<Leftover> Find(Program p, List<string> folders)
    {
        var others = Programs.List().Where(o => o.KeyPath != p.KeyPath || o.View != p.View).ToList();
        folders = folders.Where(f => !UsedBy(f, others)).ToList();
        var found = new List<Leftover>();
        Action<string, bool> folder = delegate(string d, bool sure)
        {
            if (!Directory.Exists(d) || IsLink(d) || !Running.OwnFolder(d) || UsedBy(d, others)) return;
            if (found.Any(f => f.Kind == "folder" && Under(d, f.Path))) return;
            found.RemoveAll(f => f.Kind == "folder" && Under(f.Path, d));
            found.Add(new Leftover { Kind = "folder", Path = d, Sure = sure, Size = FolderSize(d) });
        };
        // Outside the usual places (Downloads, D:\...) the folder may hold the person's own files, so it is not ticked.
        foreach (string f in folders) folder(f, Roots.Any(r => Under(f, r)));

        string plain = Plain(p.Name), pub = PlainPublisher(p.Publisher);
        // Another program with the same name (a second version) may still be using these.
        bool twin = others.Any(o => Plain(o.Name).Equals(plain, StringComparison.OrdinalIgnoreCase));
        var names = twin ? new List<string>() : new[] { p.Name, plain }.Where(GoodName).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var parts = new List<string>(names);
        if (pub.Length >= 2 && pub.IndexOfAny(Path.GetInvalidFileNameChars()) < 0) parts.AddRange(names.Select(n => pub + "\\" + n));
        // "BraveSoftware\Brave-Browser" under Program Files is also the name of its data folder.
        foreach (string f in folders) foreach (string r in Roots.Where(r => Under(f, r)).OrderByDescending(r => r.Length).Take(1)) parts.Add(f.Substring(r.Length + 1));
        parts = parts.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        foreach (string r in Roots) foreach (string x in parts) folder(Path.Combine(r, x), true);
        foreach (string r in Menus) foreach (string x in names) folder(Path.Combine(r, x), true);

        foreach (var hive in new[] { "HKCU", "HKLM" })
            foreach (var view in hive == "HKCU" ? new[] { RegistryView.Registry64 } : new[] { RegistryView.Registry64, RegistryView.Registry32 })
                foreach (string x in parts)
                    if (KeyExists(hive + @"\SOFTWARE\" + x, view)) found.Add(new Leftover { Kind = "key", Path = hive + @"\SOFTWARE\" + x, View = view });
        if (Programs.Exists(p)) found.Add(new Leftover { Kind = "key", Path = p.KeyPath, View = p.View });

        if (folders.Count > 0)
        {
            Func<string, bool> ours = delegate(string cmd) { string exe = Programs.Split(Environment.ExpandEnvironmentVariables(cmd ?? "").Replace(@"\??\", ""))[0]; return exe.Length > 3 && folders.Any(f => Under(exe, f)); };
            foreach (string run in new[] { "HKCU", "HKLM" })
                foreach (var view in run == "HKCU" ? new[] { RegistryView.Registry64 } : new[] { RegistryView.Registry64, RegistryView.Registry32 })
                    using (var k = Open(run + @"\SOFTWARE\Microsoft\Windows\CurrentVersion\Run", view, false))
                        if (k != null) foreach (string v in k.GetValueNames()) if (ours(k.GetValue(v) as string)) found.Add(new Leftover { Kind = "value", Path = run + @"\SOFTWARE\Microsoft\Windows\CurrentVersion\Run", Value = v, View = view });
            using (var k = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services"))
                foreach (string s in k.GetSubKeyNames())
                    try { using (var a = k.OpenSubKey(s)) if (Convert.ToInt32(a.GetValue("Type") ?? 0) >= 16 && ours(a.GetValue("ImagePath") as string)) found.Add(new Leftover { Kind = "service", Path = s }); } catch (System.Security.SecurityException) { }
            foreach (string l in Desktops.Concat(Menus).SelectMany(Links))
                if (!found.Any(f => f.Kind == "folder" && Under(l, f.Path)) && ours("\"" + Target(l) + "\"") && !File.Exists(Target(l))) found.Add(new Leftover { Kind = "file", Path = l });
            try { TasksOf(Setup.Tasks().GetFolder("\\"), ours, found); } catch (Exception) { }
        }
        return found.Where(l => Allowed(l, others)).ToList(); // do not offer what would be refused
    }

    static void TasksOf(dynamic folder, Func<string, bool> ours, List<Leftover> found)
    {
        foreach (dynamic t in folder.GetTasks(1))
            try { foreach (dynamic a in t.Definition.Actions) if ((int)a.Type == 0 && ours("\"" + ((string)a.Path ?? "").Trim('"') + "\"")) { found.Add(new Leftover { Kind = "task", Path = (string)t.Path }); break; } } catch (Exception) { }
        foreach (dynamic f in folder.GetFolders(0)) if ((string)f.Name != "Microsoft") TasksOf(f, ours, found);
    }

    static IEnumerable<string> Links(string dir) { try { return Directory.GetFiles(dir, "*.lnk", dir.EndsWith("Desktop", StringComparison.OrdinalIgnoreCase) ? SearchOption.TopDirectoryOnly : SearchOption.AllDirectories); } catch (Exception) { return new string[0]; } }
    static string Target(string link)
    {
        try { dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell")); return (string)shell.CreateShortcut(link).TargetPath; } catch (Exception) { return ""; }
    }
    static bool IsLink(string d) { return (File.GetAttributes(d) & FileAttributes.ReparsePoint) != 0; }
    static long FolderSize(string dir)
    {
        long n = 0;
        try
        {
            foreach (var f in new DirectoryInfo(dir).GetFiles()) n += f.Length;
            foreach (string d in Directory.GetDirectories(dir)) if (!IsLink(d)) n += FolderSize(d);
        }
        catch (Exception) { }
        return n;
    }

    static RegistryKey Open(string path, RegistryView view, bool write)
    {
        var root = RegistryKey.OpenBaseKey(path.StartsWith("HKLM") ? RegistryHive.LocalMachine : RegistryHive.CurrentUser, view);
        try { return root.OpenSubKey(path.Substring(5), write); } catch (System.Security.SecurityException) { return null; }
    }
    static bool KeyExists(string path, RegistryView view) { using (var k = Open(path, view, false)) return k != null; }

    // The last check before deleting, also made by the administrator part, which does not trust what it is sent.
    public static bool Allowed(Leftover l, List<Program> others)
    {
        try
        {
            switch (l.Kind)
            {
                case "folder":
                    string d = Path.GetFullPath(l.Path).TrimEnd('\\');
                    if (d != l.Path || !Directory.Exists(d) || !Running.OwnFolder(d) || UsedBy(d, others)) return false;
                    for (string up = d; up != null && up.Length > 3; up = Path.GetDirectoryName(up)) if (IsLink(up)) return false;
                    var root = Roots.Concat(Menus).FirstOrDefault(r => Under(d, r));
                    return root == null ? !l.NeedsAdmin : !Common.IsMatch(Path.GetFileName(d));
                case "file":
                    return l.Path == Path.GetFullPath(l.Path) && l.Path.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase) && Desktops.Concat(Menus).Any(m => Under(l.Path, m)) && File.Exists(l.Path);
                case "key":
                    var m2 = Regex.Match(l.Path, @"^HK(LM|CU)\\SOFTWARE\\(.+)$");
                    if (!m2.Success || l.Path.Contains("\\\\")) return false;
                    if (m2.Groups[2].Value.StartsWith(Programs.Root.Substring(9) + "\\", StringComparison.OrdinalIgnoreCase)) return m2.Groups[2].Value.Split('\\').Length == 5;
                    var bits = m2.Groups[2].Value.Split('\\');
                    return bits.Length <= 4 && !Common.IsMatch(bits[bits.Length - 1]) && !Regex.IsMatch(bits[0], "^(microsoft|classes|policies|clients|wow6432node|registeredapplications)$", RegexOptions.IgnoreCase);
                case "value": return Regex.IsMatch(l.Path, @"^HK(LM|CU)\\SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\Run$");
                case "service":
                    if (!Regex.IsMatch(l.Path, @"^[\w .()-]+$")) return false;
                    using (var k = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\" + l.Path))
                        return k != null && Convert.ToInt32(k.GetValue("Type") ?? 0) >= 16 && (k.GetValue("ImagePath") as string ?? "").IndexOf(Special(Environment.SpecialFolder.Windows), StringComparison.OrdinalIgnoreCase) < 0 && (k.GetValue("ImagePath") as string ?? "").IndexOf("%systemroot%", StringComparison.OrdinalIgnoreCase) < 0;
                case "task": return !l.Path.StartsWith(@"\Microsoft\", StringComparison.OrdinalIgnoreCase) && !l.Path.StartsWith(@"\" + Setup.KeyName, StringComparison.OrdinalIgnoreCase);
                default: return false;
            }
        }
        catch (Exception) { return false; }
    }

    // Saves the registry items to .reg files. An item that cannot be saved is not deleted.
    public static List<Leftover> Backup(List<Leftover> items, string dir)
    {
        var ok = new List<Leftover>(); int n = 0;
        foreach (var l in items)
        {
            if (l.Kind != "key" && l.Kind != "value") { ok.Add(l); continue; }
            Directory.CreateDirectory(dir);
            string o, file = Path.Combine(dir, ++n + ".reg");
            if (Proc.Run(Path.Combine(Environment.SystemDirectory, "reg.exe"), "export \"" + l.Path + "\" \"" + file + "\" /y /reg:" + (l.View == RegistryView.Registry32 ? "32" : "64"), 60000, out o) == 0 && File.Exists(file)) ok.Add(l);
        }
        return ok;
    }

    // Returns true when the item is gone.
    public static bool Delete(Leftover l, List<Program> others)
    {
        if (!Allowed(l, others)) return false;
        try
        {
            switch (l.Kind)
            {
                case "folder": case "file":
                    foreach (var p in Running.In(new List<string> { l.Path + "\\" })) try { p.Kill(); p.WaitForExit(5000); } catch (Exception) { }
                    Recycle(l.Path); return !Directory.Exists(l.Path) && !File.Exists(l.Path);
                case "key":
                    int cut = l.Path.LastIndexOf('\\');
                    using (var k = Open(l.Path.Substring(0, cut), l.View, true)) k.DeleteSubKeyTree(l.Path.Substring(cut + 1), false);
                    return !KeyExists(l.Path, l.View);
                case "value": using (var k = Open(l.Path, l.View, true)) k.DeleteValue(l.Value, false); return true;
                case "service":
                    string o, sc = Path.Combine(Environment.SystemDirectory, "sc.exe");
                    Proc.Run(sc, "stop \"" + l.Path + "\"", 30000, out o);
                    return Proc.Run(sc, "delete \"" + l.Path + "\"", 30000, out o) == 0;
                default:
                    int at = l.Path.LastIndexOf('\\');
                    Setup.Tasks().GetFolder(at == 0 ? "\\" : l.Path.Substring(0, at)).DeleteTask(l.Path.Substring(at + 1), 0); return true;
            }
        }
        catch (Exception) { return false; }
    }

    // Services and startup entries first, so that nothing starts again while the folders go.
    public static List<Leftover> Ordered(IEnumerable<Leftover> items) { return items.OrderBy(l => Array.IndexOf(new[] { "service", "task", "value", "key", "file", "folder" }, l.Kind)).ToList(); }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct FileOp { public IntPtr Owner; public uint Func; public string From, To; public ushort Flags; public bool Aborted; public IntPtr Map; public string Title; }
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] static extern int SHFileOperation(ref FileOp op);
    static void Recycle(string path)
    {
        // Delete, to the Recycle Bin, without questions. 0x4000: still ask when something is too big for the bin.
        var op = new FileOp { Func = 3, From = path + "\0", Flags = 0x40 | 0x10 | 0x400 | 0x4000 };
        SHFileOperation(ref op);
    }
}
