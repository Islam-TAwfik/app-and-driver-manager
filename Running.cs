// Closes a program that is in the way of its own update, and opens it again afterwards. Only used when the person ticked the box.
// Runs in the window, not in the administrator part, so programs reopen with normal rights.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using Microsoft.Win32;

static class Running
{
    static string Special(Environment.SpecialFolder f) { return Environment.GetFolderPath(f); }

    // Folders that belong to this one program.
    public static List<string> Folders(Update u)
    {
        var list = PortableRoots().Select(r => Path.Combine(r, u.Id + "_")).ToList(); // a prefix: winget adds the source name
        foreach (var hive in new[] { RegistryHive.LocalMachine, RegistryHive.CurrentUser })
            foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
                using (var root = RegistryKey.OpenBaseKey(hive, view))
                using (var k = root.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall"))
                    if (k != null) foreach (string s in k.GetSubKeyNames())
                            using (var a = k.OpenSubKey(s))
                            {
                                if (a == null || !string.Equals((a.GetValue("DisplayName") as string ?? "").Trim(), u.Name, StringComparison.OrdinalIgnoreCase)) continue;
                                string dir = (a.GetValue("InstallLocation") as string ?? "").Trim().Trim('"');
                                if (dir.Length == 0)
                                {
                                    var icon = Regex.Match(a.GetValue("DisplayIcon") as string ?? "", @"^""?(.+?\.exe)""?(,|$)", RegexOptions.IgnoreCase);
                                    if (icon.Success) try { dir = Path.GetDirectoryName(icon.Groups[1].Value); } catch (ArgumentException) { }
                                }
                                if (OwnFolder(dir)) list.Add(Path.GetFullPath(dir).TrimEnd('\\') + "\\");
                            }
        return list;
    }

    // Whether Windows still lists this program in this exact version.
    public static bool Installed(string name, string version)
    {
        foreach (var hive in new[] { RegistryHive.LocalMachine, RegistryHive.CurrentUser })
            foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
                using (var root = RegistryKey.OpenBaseKey(hive, view))
                using (var k = root.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall"))
                    if (k != null) foreach (string s in k.GetSubKeyNames())
                            using (var a = k.OpenSubKey(s))
                                if (a != null && string.Equals((a.GetValue("DisplayName") as string ?? "").Trim(), name, StringComparison.OrdinalIgnoreCase) && a.GetValue("DisplayVersion") as string == version) return true;
        return false;
    }

    public static string[] PortableRoots()
    {
        return new[] { Path.Combine(Special(Environment.SpecialFolder.LocalApplicationData), @"Microsoft\WinGet\Packages"), Path.Combine(Special(Environment.SpecialFolder.ProgramFiles), @"WinGet\Packages") };
    }

    // False for shared folders, where other programs live too.
    public static bool OwnFolder(string dir)
    {
        try
        {
            if (string.IsNullOrEmpty(dir) || !Path.IsPathRooted(dir)) return false;
            string d = Path.GetFullPath(dir).TrimEnd('\\');
            if (d.Split('\\').Length < 3) return false; // C:\ and C:\Something
            string win = Special(Environment.SpecialFolder.Windows), local = Special(Environment.SpecialFolder.LocalApplicationData);
            if ((d + "\\").StartsWith(win + "\\", StringComparison.OrdinalIgnoreCase)) return false;
            var shared = new[] { Special(Environment.SpecialFolder.ProgramFiles), Special(Environment.SpecialFolder.ProgramFilesX86), Special(Environment.SpecialFolder.CommonProgramFiles), Special(Environment.SpecialFolder.CommonProgramFilesX86),
                Special(Environment.SpecialFolder.CommonApplicationData), Special(Environment.SpecialFolder.ApplicationData), Special(Environment.SpecialFolder.UserProfile), Special(Environment.SpecialFolder.DesktopDirectory), Special(Environment.SpecialFolder.MyDocuments),
                local, Path.Combine(local, "Programs"), Path.Combine(local, "Microsoft"), Path.Combine(local, @"Microsoft\WinGet") }.Concat(PortableRoots());
            return !shared.Any(s => s.Length > 0 && (s.TrimEnd('\\') + "\\").StartsWith(d + "\\", StringComparison.OrdinalIgnoreCase));
        }
        catch (Exception) { return false; }
    }

    public static List<Process> In(List<string> folders)
    {
        var list = new List<Process>(); int me = Process.GetCurrentProcess().Id;
        foreach (var p in Process.GetProcesses())
        {
            string file = null;
            try { file = p.MainModule.FileName; } catch (Exception) { } // system processes do not say
            if (file != null && p.Id != me && folders.Any(f => file.StartsWith(f, StringComparison.OrdinalIgnoreCase))) list.Add(p); else p.Dispose();
        }
        return list;
    }

    // Asks windows to close as if the person pressed X, then ends what is left in the background.
    // Returns false, and forces nothing, when a window stays open: it is probably asking about unsaved work.
    public static bool Close(List<string> folders, int waitMs, List<string> reopen)
    {
        var open = In(folders);
        if (open.Count == 0) return false; // whatever holds the files was not found
        var windows = open.Where(HasWindow).ToList();
        var files = windows.Select(p => p.MainModule.FileName).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        foreach (var p in windows) try { p.CloseMainWindow(); } catch (InvalidOperationException) { }
        reopen.AddRange(files.Where(f => f.IndexOf("\\WindowsApps\\", StringComparison.OrdinalIgnoreCase) < 0));
        var sw = Stopwatch.StartNew();
        while (windows.Any(HasWindow) && sw.ElapsedMilliseconds < waitMs) Thread.Sleep(200);
        if (In(folders).Any(HasWindow)) return false;
        Thread.Sleep(windows.Count > 0 ? 1500 : 0); // time to save settings after the window has gone
        foreach (var p in In(folders)) try { p.Kill(); p.WaitForExit(5000); } catch (Exception) { }
        return In(folders).Count == 0;
    }

    static bool HasWindow(Process p)
    {
        try { p.Refresh(); return !p.HasExited && p.MainWindowHandle != IntPtr.Zero; } catch (Exception) { return false; }
    }

    public static void Reopen(List<string> files)
    {
        foreach (string f in files.Distinct(StringComparer.OrdinalIgnoreCase))
            if (File.Exists(f) && In(new List<string> { f }).Count == 0)
                try { Process.Start(new ProcessStartInfo(f) { UseShellExecute = true, WorkingDirectory = Path.GetDirectoryName(f) }); } catch (Exception) { }
    }
}
