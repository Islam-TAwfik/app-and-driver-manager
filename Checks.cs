// Developer checks (see the top of App.cs). None of these installs anything.
using System;
using Microsoft.Win32;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows;

static class Checks
{
    public static int Run(string file)
    {
        var o = new StringBuilder(); int bad = 0;
        Action<string, bool> ok = delegate(string n, bool v) { o.AppendLine((v ? "ok    " : "FAIL  ") + n); if (!v) bad++; };

        string head = "Name          Id            Version     Available Source\r\n" + new string('-', 60) + "\r\n";
        var a = Winget.Parse(head +
            "AnyDesk       AnyDesk.Any   ad 9.7.15   9.8.6     winget\r\n" +
            "日本語        Test.Wide     1.0         2.0       winget\r\n" +
            "30 upgrades available.\r\n\r\nThe following packages need explicit targeting:\r\n" + head +
            "Zoom          Zoom.Zoom     7.2 (55)    7.3       winget\r\n");
        ok("winget: three rows from two tables, got " + a.Count, a.Count == 3);
        ok("winget: version with a space", a.Count > 0 && a[0].OldVersion == "ad 9.7.15" && a[0].NewVersion == "9.8.6" && a[0].Source == "winget");
        ok("winget: wide characters keep the columns", a.Any(x => x.Id == "Test.Wide" && x.NewVersion == "2.0"));
        ok("winget: nothing from an empty answer", Winget.Parse("No installed package found matching input criteria.").Count == 0);

        var info = AppFiles.Parse("Installer:\r\n  Typ: wix\r\n  Adresse: https://x.test/a/b-1.0.msi\r\n  SHA256: " + new string('A', 64) + "\r\n  Datum: 2026-12-25\r\n");
        ok("sizes: address and hash are read in any language", info != null && info.Url == "https://x.test/a/b-1.0.msi" && info.Sha == new string('a', 64));
        ok("sizes: no hash, no download", AppFiles.Parse("Homepage: https://x.test/\r\nLicense: MIT\r\n") == null);
        ok("ahead: file goes where winget looks", info != null && AppFiles.Target(new Update { Id = "A.B", NewVersion = "1.0" }, info).EndsWith("WinGet\\A.B.1.0\\b-1.0.msi") && AppFiles.Target(new Update { Id = "A.B", NewVersion = "1.0" }, new AppInfo { Url = "https://x.test/get?id=1", Sha = "abc" }).EndsWith("A.B.1.0\\abc"));
        var met = new Meter(); met.At(0, 100, 0, true); ok("ahead: speed", met.At(5000, 100, 1000, true) == "5000|100|5000" && met.At(5000, 100, 1100, false) == null && Meter.Read("x") == null);
        Update p1 = new Update { Kind = "winget" }, d1 = new Update { Kind = "catalog", ClassName = "Media" }, n1 = new Update { Kind = "catalog", ClassName = "Net" }; var q = new List<Update> { p1, d1, n1 };
        n1.Ready = true; ok("ahead: network driver waits for the downloads", Worker.Next(q) == -1); d1.Ready = true; ok("ahead: a ready one goes first", Worker.Next(q) == 1);
        q.Remove(d1); q.Remove(p1); ok("ahead: network driver is last", Worker.Next(q) == 0);
        ok("winget: the installer's own code", Installer.FromWinget(unchecked((int)0x8A150006), "Installer failed with exit code: 1603").State == St.SetupFailed && Installer.FromWinget(unchecked((int)0x8A150006), "Installer failed with exit code: 1618").State == St.Busy);

        ok("catalog: Windows 11 24H2 entry fits 26200", Catalog.ProductFloor("Windows 11 Client, version 24H2 and later, Servicing Drivers", 26200) == 26100);
        ok("catalog: newer Windows entry does not fit", Catalog.ProductFloor("Windows 11 Client, version 26H1 and later, Servicing Drivers", 26200) == 0);
        ok("catalog: Windows 10 Vibranium fits", Catalog.ProductFloor("Windows 10, Vibranium and later, Servicing Drivers", 26200) == 19041);
        ok("catalog: server only does not fit", Catalog.ProductFloor("Windows Server 2019 and later, Servicing Drivers", 26200) == 0);

        var d = new Device { ClassName = "MEDIA", Provider = "Realtek Semiconductor Corp.", Version = new Version("6.0.10050.1"), Date = new DateTime(2026, 9, 29), MatchingId = "B", HardwareIds = new[] { "A", "B", "C" } };
        Func<string, string, string, string, CatalogRow> row = delegate(string cls, string ven, string ver, string date)
        { return new CatalogRow { ClassName = cls, Vendor = ven, Version = new Version(ver), Date = DateTime.Parse(date), Products = "Windows 11 Client, version 24H2 and later" }; };
        Func<CatalogRow, bool> picked = delegate(CatalogRow r) { return Catalog.Pick(new[] { r }, d, 26200) != null; };
        ok("pick: newer", picked(row("MEDIA", "Realtek Semiconductor Corp.", "6.0.10069.1", "2026-11-09")));
        ok("pick: not the same version", !picked(row("MEDIA", "Realtek", "6.0.10050.1", "2026-11-09")));
        ok("pick: not an older date", !picked(row("MEDIA", "Realtek", "6.0.10069.1", "2026-01-09")));
        ok("pick: not an extension", !picked(row("Extension", "Realtek", "9.0.0.1", "2026-11-09")));
        ok("pick: not another maker", !picked(row("MEDIA", "Contoso", "9.0.0.1", "2026-11-09")));
        ok("ids: stops at the matched one", string.Join("", Catalog.IdsToSearch(d)) == "AB");

        string inf = "[Version]\r\nClass = MEDIA ; sound\r\n[M.NTamd64]\r\n%a% = b, PCI\\VEN_1&DEV_2\r\n; x, PCI\\VEN_9\r\n";
        ok("inf: fits", Installer.InfFits(inf, "PCI\\VEN_1&DEV_2", "Media", false));
        ok("inf: start of a longer ID does not fit", !Installer.InfFits(inf, "PCI\\VEN_1", "MEDIA", false));
        ok("inf: commented ID does not fit", !Installer.InfFits(inf, "PCI\\VEN_9", "MEDIA", false));
        ok("inf: other class does not fit", !Installer.InfFits(inf, "PCI\\VEN_1&DEV_2", "Net", false));
        ok("inf: ARM PC does not take x64", !Installer.InfFits(inf, "PCI\\VEN_1&DEV_2", "MEDIA", true));

        string rel = "{\"tag_name\":\"v2.0.1\",\"assets\":[{\"name\":\"AppDriverManager.exe\",\"size\":5,\"digest\":\"sha256:" + new string('a', 64) + "\",\"browser_download_url\":\"" + SelfUpdate.Project + "/releases/download/v2.0.1/AppDriverManager.exe\"}]}";
        var got = SelfUpdate.Parse(rel);
        ok("own update: an open program is replaced only when nothing is lost", MainUi.MayReplace(true, true, false, 0) && !MainUi.MayReplace(false, true, false, 0) && !MainUi.MayReplace(true, false, false, 0) && !MainUi.MayReplace(true, true, true, 0) && !MainUi.MayReplace(true, true, false, 2));
        ok("own update: release is read", got != null && got.Version == new Version(2, 0, 1) && got.Size == 5);
        ok("own update: other address refused", SelfUpdate.Parse(rel.Replace("Islam-TAwfik/", "someone/")) == null);
        ok("own update: no SHA-256 refused", SelfUpdate.Parse(rel.Replace("sha256:", "md5:")) == null);
        ok("own update: broken answer", SelfUpdate.Parse("<html>") == null && SelfUpdate.Parse("{}") == null);

        ok("throttle page is recognised", Catalog.IsThrottled("<span id=\"ctl00_catalogBody_searchThrottled\">Too many search requests.</span>") && !Catalog.IsThrottled("We did not find any results"));
        CatalogCache.File = file + ".cache"; CatalogCache.Reset();
        CatalogCache.Put("PCI\\X", new List<CatalogRow> { Catalog.MakeRow("id1", "Intel net Driver Update (24.70.0.3)", "P", new DateTime(2026, 7, 28), 5) }); CatalogCache.Put("PCI\\EMPTY", new List<CatalogRow>());
        CatalogCache.Save(); CatalogCache.Reset();
        var hit = CatalogCache.Get("pci\\x");
        ok("cache: survives a restart", hit != null && hit.Count == 1 && hit[0].Vendor == "Intel" && hit[0].ClassName == "net" && hit[0].Size == 5 && CatalogCache.Get("PCI\\EMPTY") != null && CatalogCache.Get("PCI\\NEVER") == null);
        File.Delete(CatalogCache.File);
        string pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        ok("closing: a program's own folder", Running.OwnFolder(pf + "\\Zoom\\bin") && Running.OwnFolder(pf + "\\Git"));
        ok("closing: never a shared folder", !new[] { pf, pf + "\\", "C:\\", "C:\\Windows\\System32", Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "", null }.Any(Running.OwnFolder));
        ok("links: only Microsoft servers", Catalog.ParseLinks("files[0].url = 'https://evil.example/a.cab'; files[0].sha256 = 'x'; files[1].url = 'https://a.download.windowsupdate.com/b.cab'; files[1].sha256 = 'y';").Count == 1);
        var u = new Update { Kind = "winget", Id = "A.B", Name = "x\ty", HardwareId = "PCI\\A" };
        var back = Wire.Unpack(Wire.Pack(3, u).Split('\t'));
        ok("wire: round trip", back.Id == "A.B" && back.Name == "x y" && back.HardwareId == "PCI\\A");
        ok("winget code: in use", Installer.FromWinget(unchecked((int)0x8A150101), "").State == St.InUse);
        ok("winget code: per-user program is retried without administrator", Installer.FromWinget(unchecked((int)0x8A15007D), "").State == St.AsUser);
        ok("winget code: other installer type", Installer.FromWinget(unchecked((int)0x8A15008E), "").State == St.OtherInstaller);
        u.Over = true; u.OldVersion = "1.0"; back = Wire.Unpack(Wire.Pack(3, u).Split('\t'));
        ok("wire: install-over and old version", back.Over && back.OldVersion == "1.0");
        u.Over = false; u.Fresh = true; back = Wire.Unpack(Wire.Pack(3, u).Split('\t')); ok("wire: reinstall", back.Fresh && !back.Over);
        // Reinstalling, with a pretend winget: fetched, code of removing, copy still listed afterwards, codes of installing.
        Func<bool, bool, int, bool, uint[], string> re = delegate(bool here0, bool user, int rem, bool stays, uint[] ins)
        {
            var did = new List<string>(); bool here = true; int k = 0;
            var x = Installer.Reinstall(new Update { Kind = "winget", Id = "A.B", Name = "A", Fetched = here0 }, delegate { }, delegate(string c)
            {
                if (c.StartsWith("uninstall")) { did.Add(c.Contains("--id \"A.B\" --exact") ? "remove" : "?"); here = stays; return Tuple.Create(rem, ""); }
                did.Add(c.Contains("--scope user") ? "user" : "any"); uint z = ins[k++]; if (z == 0) here = true; return Tuple.Create(unchecked((int)z), "exit code: 1603");
            }, delegate { return here; }, user, 0);
            return string.Join(",", did) + ":" + x.State;
        };
        ok("reinstall: nothing removed without the download", re(false, false, 0, false, new uint[] { 0 }) == ":network");
        ok("reinstall: removes, then installs", re(true, false, 0, false, new uint[] { 0 }) == "remove,any:done");
        ok("reinstall: stops when the old one stays", re(true, false, 0, true, new uint[] { 0 }) == "remove:oldstays" && re(true, false, 5, true, new uint[] { 0 }) == "remove:oldstays");
        ok("reinstall: says so when nothing is left", re(true, false, 0, false, new uint[] { 0x8A150006 }) == "remove,any:nocopy");
        ok("reinstall: for one user first, then any", re(true, true, 0, false, new uint[] { 0 }) == "remove,user:done" && re(true, true, 0, false, new uint[] { 0x8A150010, 0 }) == "remove,user,any:done");
        ok("winget: normal and install-over commands", Winget.UpgradeArgs("A.B", "winget").StartsWith("upgrade --id \"A.B\"") && Winget.UpgradeArgs("A.B", "winget", true).StartsWith("install --force --id \"A.B\""));
        File.WriteAllText(file, o + (bad == 0 ? "ALL PASSED" : bad + " FAILED"));
        return bad;
    }

    // Closes and reopens throwaway programs made on the spot. Also lists the folders found for some real programs, without touching them.
    public static int Close(string file)
    {
        var o = new StringBuilder(); int bad = 0;
        Action<string, bool> ok = delegate(string n, bool v) { o.AppendLine((v ? "ok    " : "FAIL  ") + n); if (!v) bad++; };
        string root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "AppDriverManager-close-" + Guid.NewGuid().ToString("N"))).FullName;
        string win = Environment.GetFolderPath(Environment.SpecialFolder.Windows), text;
        Func<string, List<string>> dir = delegate(string n) { return new List<string> { Path.Combine(root, n) + "\\" }; };
        foreach (string n in new[] { "polite", "stubborn", "back" }) Directory.CreateDirectory(Path.Combine(root, n));
        foreach (string n in new[] { "polite", "stubborn" })
        {
            string cs = Path.Combine(root, n + ".cs");
            File.WriteAllText(cs, "using System.Windows.Forms; class P { static void Main() { var f = new Form { Text = \"App and Driver Manager test\", Width = 260, Height = 90 }; "
                + (n == "stubborn" ? "f.FormClosing += delegate(object s, FormClosingEventArgs e) { e.Cancel = true; }; " : "") + "Application.Run(f); } }");
            Proc.Run(Path.Combine(win, @"Microsoft.NET\Framework64\v4.0.30319\csc.exe"), "/nologo /target:winexe /out:\"" + Path.Combine(root, n, n + ".exe") + "\" \"" + cs + "\"", 60000, out text);
            Process.Start(Path.Combine(root, n, n + ".exe"));
        }
        string ping = Path.Combine(root, "back", "backping.exe");
        File.Copy(Path.Combine(Environment.SystemDirectory, "PING.EXE"), ping);
        Process.Start(new ProcessStartInfo(ping, "-t 127.0.0.1") { UseShellExecute = false, CreateNoWindow = true });
        System.Threading.Thread.Sleep(2500);

        var again = new List<string>();
        ok("polite window closes", Running.In(dir("polite")).Count == 1 && Running.Close(dir("polite"), 5000, again) && Running.In(dir("polite")).Count == 0);
        Running.Reopen(again); System.Threading.Thread.Sleep(1500);
        ok("and is opened again", again.Count == 1 && Running.In(dir("polite")).Count == 1);
        var none = new List<string>();
        ok("a window that refuses is left alone", !Running.Close(dir("stubborn"), 3000, none) && Running.In(dir("stubborn")).Count == 1);
        Running.Reopen(none); System.Threading.Thread.Sleep(1000);
        ok("and is not opened twice", Running.In(dir("stubborn")).Count == 1);
        var bg = new List<string>();
        ok("background program stops, is not reopened", Running.In(dir("back")).Count == 1 && Running.Close(dir("back"), 3000, bg) && Running.In(dir("back")).Count == 0 && bg.Count == 0);
        foreach (string n in new[] { "polite", "stubborn", "back" }) foreach (var p in Running.In(dir(n))) { p.Kill(); p.WaitForExit(3000); }
        try { Directory.Delete(root, true); } catch (Exception) { }

        foreach (var u in Winget.Scan()) o.AppendLine("      " + u.Name + " => running " + Running.In(Running.Folders(u)).Count + " | " + string.Join("; ", Running.Folders(u).Where(f => !f.Contains("WinGet")).Distinct()));
        File.WriteAllText(file, o + (bad == 0 ? "ALL PASSED" : bad + " FAILED"));
        return bad;
    }

    public static int Scan(string file, bool fetch)
    {
        var o = new StringBuilder(); var sw = Stopwatch.StartNew();
        var wu = Task.Run(delegate { try { var l = WindowsUpdate.Scan(); return Tuple.Create(l, "ok"); } catch (Exception e) { return Tuple.Create(new List<Update>(), e.Message); } });
        var apps = Task.Run(delegate { var l = Winget.Scan(); lock (o) o.AppendLine("programs " + l.Count + " after " + sw.Elapsed.TotalSeconds.ToString("0") + " s"); return l; });
        var c = Catalog.Scan(delegate { }).Result;
        lock (o) o.AppendLine("catalog: devices " + c.Checked + ", searches " + c.Searches + ", throttled " + c.Throttled + ", failed " + c.Failed + ", updates " + c.Updates.Count + " after " + sw.Elapsed.TotalSeconds.ToString("0") + " s");
        foreach (var u in c.Updates) lock (o) o.AppendLine("  " + u.Name + " | " + u.ClassName + " | " + u.OldVersion + " -> " + u.NewVersion + " | " + u.Date.ToString("yyyy-MM-dd") + " | " + (u.Size >> 10) + " KB | " + u.HardwareId);
        if (fetch) foreach (var u in c.Updates.Where(x => x.Size < 150 << 20))
            {
                try
                {
                    var infs = new List<string>(); var bad = Installer.Fetch(u, delegate { }, infs);
                    lock (o) o.AppendLine("  fetch " + u.Name + ": " + (bad != null ? bad.State + " " + bad.Detail : "ok " + string.Join(", ", infs.Select(Path.GetFileName))));
                }
                catch (Exception e) { lock (o) o.AppendLine("  fetch " + u.Name + ": " + e.GetBaseException().Message); }
            }
        Installer.Cleanup();
        foreach (var u in apps.Result) lock (o) o.AppendLine("  " + u.Name + " | " + u.Id + " | " + u.OldVersion + " -> " + u.NewVersion + " | " + u.Source);
        lock (o) o.AppendLine("windows update: " + wu.Result.Item1.Count + " (" + wu.Result.Item2 + ") after " + sw.Elapsed.TotalSeconds.ToString("0") + " s");
        File.WriteAllText(file, o.ToString());
        return 0;
    }

    static Update Drv(string n, string c, string v, string a, string b, long mb)
    { return new Update { Kind = "catalog", Id = n, Name = n, ClassName = c, Vendor = v, OldVersion = a, NewVersion = b, Size = mb << 20, Date = new DateTime(2026, 11, 9), HardwareId = n }; }
    static Update App(string n, string id, string a, string b, long mb = 0) { return new Update { Kind = "winget", Name = n, Id = id, OldVersion = a, NewVersion = b, Size = mb << 20 }; }

    static Program P(string name, string pub, string ver, long mb) { return new Program { Name = name, Publisher = pub, Version = ver, Size = mb << 20, Date = new DateTime(2026, 11, 9), Command = "x" }; }

    // Installs a made-up program for this user, removes it, and checks what is found, deleted and spared.
    public static int Removal(string file)
    {
        var o = new StringBuilder(); int bad = 0;
        Action<string, bool> ok = delegate(string n, bool v) { o.AppendLine((v ? "ok    " : "FAIL  ") + n); if (!v) bad++; };
        string id = "ZzTest" + Guid.NewGuid().ToString("N").Substring(0, 8), name = id + " Reader", local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), roam = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), text;
        string app = Path.Combine(local, "Programs", name), data = Path.Combine(roam, name), other = Path.Combine(local, "Programs", id + " Other"), win = Environment.GetFolderPath(Environment.SpecialFolder.Windows), backup = Path.Combine(Path.GetTempPath(), id);
        foreach (string d in new[] { app, data, other }) { Directory.CreateDirectory(d); File.WriteAllText(Path.Combine(d, "a.txt"), "test"); }
        const string root = @"HKEY_CURRENT_USER\SOFTWARE\";
        string key = Programs.Root.Substring(9) + "\\" + id;
        // Like many real ones: copies itself to Temp, exits at once, and leaves files behind.
        string cs = Path.Combine(app, "u.cs"), exe = Path.Combine(app, "uninstall.exe");
        File.WriteAllText(cs, "using System.IO; using System.Diagnostics; class U { static void Main(string[] a) { string me = Process.GetCurrentProcess().MainModule.FileName; if (a.Length == 0) { string t = Path.Combine(Path.GetTempPath(), \"" + id + ".exe\"); File.Copy(me, t, true); Process.Start(t, \"go\"); return; } System.Threading.Thread.Sleep(2500); Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(@\"SOFTWARE\\" + key + "\"); } }");
        Proc.Run(Path.Combine(win, @"Microsoft.NET\Framework64\v4.0.30319\csc.exe"), "/nologo /target:winexe /out:\"" + exe + "\" \"" + cs + "\"", 60000, out text);
        Action<string, string, string> reg = delegate(string k, string n, string v) { Registry.SetValue(root + k, n, v); };
        reg(key, "DisplayName", name + " 2.5.1 (64-bit)"); reg(key, "Publisher", "Zz Tests, Inc."); reg(key, "InstallLocation", app + "\\"); reg(key, "UninstallString", "\"" + exe + "\"");
        reg(key + "b", "DisplayName", id + " Other"); reg(key + "b", "InstallLocation", other); reg(key + "b", "UninstallString", "\"" + other + "\\u.exe\"");
        reg(name, "setting", "1"); reg(@"Microsoft\Windows\CurrentVersion\Run", id, "\"" + exe + "\" /tray");
        try
        {
            var p = Programs.List().FirstOrDefault(x => x.KeyName == id); var rest = Programs.List().Where(x => x.KeyName != id).ToList();
            ok("the program is listed", p != null);
            var folders = Leftovers.OwnFolders(p, rest);
            ok("its own folder", folders.Count == 1 && folders[0] == app);
            ok("the uninstaller is followed to the end", Programs.Uninstall(p) && !Programs.Exists(p));
            var f = Leftovers.Find(p, folders); foreach (var l in f) o.AppendLine("      " + l.Kind + " " + l.Path + " " + l.Value);
            Func<string, string, bool> has = delegate(string k, string x) { return f.Any(l => l.Kind == k && l.Path.Equals(x, StringComparison.OrdinalIgnoreCase)); };
            ok("finds program folder, data folder, key and startup entry", f.Count == 4 && has("folder", app) && has("folder", data) && has("key", @"HKCU\SOFTWARE\" + name) && f.Any(l => l.Kind == "value" && l.Value == id));
            var ready = Leftovers.Ordered(Leftovers.Backup(f, backup));
            ok("registry saved first", ready.Count == 4 && Directory.GetFiles(backup, "*.reg").Length == 2);
            ok("everything is deleted", ready.All(l => Leftovers.Delete(l, rest)) && !Directory.Exists(app) && !Directory.Exists(data));
            ok("the other program is untouched", File.Exists(Path.Combine(other, "a.txt")) && Programs.List().Any(x => x.KeyName == id + "b"));
            ok("another program's folder is refused", !Leftovers.Delete(new Leftover { Kind = "folder", Path = other }, rest) && Directory.Exists(other));
            Func<string, string, bool> no = delegate(string k, string x) { return !Leftovers.Allowed(new Leftover { Kind = k, Path = x }, rest); };
            string pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            ok("shared places are refused", no("folder", pf) && no("folder", win) && no("folder", Path.Combine(win, "System32")) && no("folder", local) && no("folder", Path.Combine(pf, "Common Files")) && no("folder", Path.Combine(local, "Microsoft")) && no("folder", Path.Combine(pf, "WindowsApps")) && no("folder", @"C:\") && no("folder", Path.Combine(app, @"..\..")));
            ok("system keys are refused", no("key", @"HKLM\SOFTWARE\Microsoft") && no("key", @"HKLM\SOFTWARE\Microsoft\Windows") && no("key", @"HKLM\SOFTWARE\Classes\abc") && no("key", @"HKLM\SYSTEM\Setup") && no("key", @"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall") && no("service", "EventLog") && no("task", @"\Microsoft\Windows\Defrag\ScheduledDefrag"));
            ok("name without version", Leftovers.Plain("WinRAR 7.23 (64-bit)") == "WinRAR" && Leftovers.Plain("FORScan version 2.3.72.release") == "FORScan" && Leftovers.Plain("7-Zip 24.09 (x64)") == "7-Zip" && Leftovers.Plain("Notepad++ (64-bit x64)") == "Notepad++");
            ok("command without quotes", Programs.Split(Path.Combine(win, "explorer.exe") + " /a b")[1] == "/a b" && Programs.Split("\"C:\\a b\\c.exe\" /x")[0] == @"C:\a b\c.exe");
            var msi = Programs.Uninstaller(new Program { Command = "MsiExec.exe /I{22165EE8-F79D-4400-A6FB-8E35391B8BEF}" });
            ok("MSI: remove, not change", msi[1] == "/X{22165EE8-F79D-4400-A6FB-8E35391B8BEF}");
        }
        catch (Exception e) { ok(e.ToString(), false); }
        foreach (string d in new[] { app, data, other, backup }) try { Directory.Delete(d, true); } catch (Exception) { }
        try { File.Delete(Path.Combine(Path.GetTempPath(), id + ".exe")); } catch (Exception) { }
        foreach (string k in new[] { key, key + "b", name }) Registry.CurrentUser.DeleteSubKeyTree(@"SOFTWARE\" + k, false);
        using (var k = Registry.CurrentUser.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Run", true)) k.DeleteValue(id, false);
        File.WriteAllText(file, o + (bad == 0 ? "ALL PASSED" : bad + " FAILED"));
        return bad;
    }

    public static int ListLeftovers(string file)
    {
        var all = Programs.List(); var o = new StringBuilder(all.Count + " programs\r\n");
        foreach (var p in all)
        {
            var folders = Leftovers.OwnFolders(p, all.Where(x => x.KeyPath != p.KeyPath || x.View != p.View).ToList());
            o.AppendLine((Programs.Uninstaller(p) == null ? "NO UNINSTALLER " : "") + p.Name);
            foreach (var l in Leftovers.Find(p, folders)) if (!l.Path.Equals(p.KeyPath)) o.AppendLine("      " + l.Kind + (l.Sure ? "" : " (not ticked)") + (Leftovers.Allowed(l, all.Where(x => x.KeyPath != p.KeyPath || x.View != p.View).ToList()) ? " " : " REFUSED ") + l.Path + " " + l.Value);
        }
        File.WriteAllText(file, o.ToString());
        return 0;
    }

    // The real latest release, put over a copy of this exe in a temporary folder.
    public static int OwnUpdate(string file)
    {
        string dir = Path.Combine(Path.GetTempPath(), "adm-test-" + Guid.NewGuid().ToString("N")), exe = Path.Combine(dir, "AppDriverManager.exe"), res;
        Directory.CreateDirectory(dir); File.Copy(Setup.Self, exe);
        try
        {
            var r = SelfUpdate.Latest().Result; var bytes = SelfUpdate.Download(r).Result;
            using (File.Open(exe, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete)) Setup.Put(bytes, exe, r.Version); // in use, like a running exe
            res = "latest " + r.Version + ", own " + SelfUpdate.Own + ", in place " + System.Reflection.AssemblyName.GetAssemblyName(exe).Version;
            try { Setup.Put(bytes, exe, new Version(9, 9, 9)); res += "\r\nFAIL wrong version accepted"; } catch (InvalidDataException) { res += "\r\nok    wrong version refused"; }
            r.Hash = new string('0', 64);
            try { SelfUpdate.Download(r).Wait(); res += "\r\nFAIL wrong hash accepted"; } catch (AggregateException) { res += "\r\nok    wrong hash refused"; }
            res += "\r\nfiles left: " + string.Join(", ", Directory.GetFiles(dir).Select(Path.GetFileName));
        }
        catch (Exception e) { res = "FAIL " + e; }
        Directory.Delete(dir, true); File.WriteAllText(file, res); return res.Contains("FAIL") ? 1 : 0;
    }

    // Sizes of the real updates on this PC, and one real download (this program's own release) with a wrong hash, a stop and a clean-up.
    public static int AheadOfTime(string file)
    {
        var o = new StringBuilder(); var sw = Stopwatch.StartNew(); bool bad = false;
        Action<string, bool> ok = delegate(string n, bool v) { o.AppendLine((v ? "ok    " : "FAIL  ") + n); if (!v) bad = true; };
        var l = Winget.Scan(); long scan = sw.ElapsedMilliseconds; var infos = Task.WhenAll(l.Select(AppFiles.Info)).Result;
        o.AppendLine("list " + scan + " ms, sizes " + (sw.ElapsedMilliseconds - scan) + " ms");
        for (int i = 0; i < l.Count; i++) o.AppendLine("  " + l[i].Id + " " + l[i].NewVersion + ": " + (infos[i] == null ? "no file" : L.Size(infos[i].Size) + " " + Path.GetFileName(AppFiles.Target(l[i], infos[i]))));
        var r = SelfUpdate.Latest().Result; var u = new Update { Kind = "winget", Id = "AppDriverManager.Test", NewVersion = r.Version.ToString() };
        var a = new AppInfo { Url = r.Url, Sha = r.Hash, Size = r.Size }; string to = AppFiles.Target(u, a), last = ""; bool ours;
        ok("downloaded and checked", AppFiles.Download(u, a, delegate(int p, string s) { last = s; }, default(System.Threading.CancellationToken), out ours) == to && ours && new FileInfo(to).Length == r.Size); o.AppendLine("  last report:" + L.Traffic(last));
        ok("used again without a download", AppFiles.Download(u, a, delegate { throw new Exception(); }, default(System.Threading.CancellationToken), out ours) == to && !ours);
        File.Delete(to); a.Sha = new string('0', 64);
        ok("wrong hash is not kept", AppFiles.Download(u, a, delegate { }, default(System.Threading.CancellationToken), out ours) == null && !File.Exists(to));
        var cut = new System.Threading.CancellationTokenSource(); a.Sha = r.Hash; bool stopped = false;
        try { AppFiles.Download(u, a, delegate { cut.Cancel(); }, cut.Token, out ours); } catch (Exception) { stopped = true; }
        ok("stop leaves nothing behind", stopped && Directory.GetFiles(Path.GetDirectoryName(to)).Length == 0);
        Directory.Delete(Path.GetDirectoryName(to));
        File.WriteAllText(file, o + (bad ? "FAILED" : "ALL PASSED")); return bad ? 1 : 0;
    }

    // Being opened again, or asked to quit, while the window asks whether to close.
    public static int Closing(Application app, string file)
    {
        var ui = new MainUi(true, false); string res = "";
        ui.W.WindowStartupLocation = WindowStartupLocation.Manual; ui.W.Left = -4000; ui.W.ShowInTaskbar = false; ui.W.ShowActivated = false;
        ui.W.ContentRendered += delegate
        {
            try
            {
                ui.Running = true;
                ui.AskClose = delegate { ui.Open(); ui.Running = false; ui.Quit(); ui.Running = true; return false; }; ui.W.Close();
                res += (ui.W.IsVisible ? "ok    " : "FAIL  ") + "No keeps the window\r\n";
                ui.Fill(new List<Update>()); ui.Open(); res += "ok    can be opened again after No\r\n";
                ui.AskClose = delegate { ui.Open(); return true; }; ui.W.Close();
                res += (!ui.W.IsVisible ? "ok    " : "FAIL  ") + "Yes closes it\r\n"; ui.Open(); ui.Running = false; ui.Quit(); res += "ok    nothing happens after it closed\r\n";
            }
            catch (Exception e) { res += "FAIL  " + e; }
            app.Shutdown();
        };
        app.ShutdownMode = ShutdownMode.OnExplicitShutdown; app.Run(ui.W);
        File.WriteAllText(file, res + (res.Contains("FAIL") ? "FAILED" : "ALL PASSED")); return res.Contains("FAIL") ? 1 : 0;
    }

    public static void ShotSetup(Application app, string[] args)
    {
        int l = Array.IndexOf(args, "--lang"); L.Ar = l > 0 && args[l + 1] == "ar";
        var w = Setup.Window(args.Contains("--dark"), delegate { });
        w.WindowStartupLocation = WindowStartupLocation.Manual; w.Left = -4000; w.ShowInTaskbar = false; w.ShowActivated = false;
        w.ContentRendered += async delegate { await Task.Delay(400); MainUi.Shot(w, args[1]); app.Shutdown(); };
        app.Run(w);
    }

    public static void Shot(MainUi ui, string[] args)
    {
        int l = Array.IndexOf(args, "--lang"), t = Array.IndexOf(args, "--tab");
        L.Ar = l > 0 && args[l + 1] == "ar";
        ui.W.WindowStartupLocation = WindowStartupLocation.Manual; ui.W.Left = -4000; ui.W.ShowInTaskbar = false; ui.W.ShowActivated = false;
        ui.Fill(new List<Update> {
            Drv("Realtek Audio", "MEDIA", "Realtek Semiconductor Corp.", "6.0.10050.1", "6.0.10069.1", 12), Drv("FPC Fingerprint Reader", "Biometric", "Fingerprint Cards AB", "14.25.0.45", "14.25.0.61", 1),
            Drv("Intel(R) Wi-Fi 6E AX211 160MHz", "Net", "Intel", "24.70.0.3", "24.90.0.3", 24), Drv("Intel RST VMD Controller A77F", "SCSIAdapter", "Intel Corporation", "20.2.13.1038", "20.3.0.1004", 1), Drv("USB Camera", "Camera", "Realtek", "", "10.0.22000.20409", 5),
            App("Git", "Git.Git", "2.56.0.4", "2.56.1.2", 64), App("Node.js", "OpenJS.NodeJS.24", "24.21.0", "24.22.3", 31), App("WinRAR 7.23 (64-bit)", "RARLab.WinRAR", "7.23.0", "7.30.0", 4),
            App("Microsoft Visual C++ v14 Redistributable (x64) - 14.51.36247", "Microsoft.VCRedist.2015+.x64", "14.51.36247.0", "14.52.37029.0", 25), App("PowerToys (Preview) x64", "Microsoft.PowerToys", "0.103.3551.0", "0.103.3622", 312),
            App("Microsoft Visual Studio Code (User)", "Microsoft.VisualStudioCode", "1.146.0", "1.151.1", 118), App("Zoom Workplace", "Zoom.Zoom.EXE", "7.2.5 (51704)", "7.3.0 (55624)", 205) });
        ui.FillPrograms(new List<Program> { P("AnyDesk", "AnyDesk Software GmbH", "9.0.4", 8), P("Blender", "Blender Foundation", "5.3.0", 1180), P("CapCut", "Bytedance Pte. Ltd.", "9.4.0", 2300), P("Git", "The Git Development Community", "2.56.0.4", 370),
            P("Microsoft Visual C++ v14 Redistributable (x64) - 14.51.36247", "Microsoft Corporation", "14.51.36247.0", 20), P("Notepad++ (64-bit x64)", "Notepad++ Team", "8.9.1", 16), P("WinRAR 7.23 (64-bit)", "win.rar GmbH", "7.23.0", 9) });
        if (t > 0) ui.Tab(args[t + 1]);
        ui.W.ContentRendered += async delegate
        {
            await Task.Delay(400);
            if (args.Contains("--restart")) ui.ShowRestart("Git.Git");
            if (args.Contains("--fresh")) { ui.ShowState("Zoom.Zoom.EXE", St.OtherKind); ui.ShowState("Git.Git", St.SetupFailed, "1603"); ui.ShowState("Microsoft.VCRedist.2015+.x64", St.SetupFailed, "1603"); ui.ShowState("RARLab.WinRAR", St.NoCopy); }
            if (args.Contains("--other")) ui.ShowState("Zoom.Zoom.EXE", St.OtherInstaller);
            if (args.Contains("--close")) ui.AllowClosing();
            if (args.Contains("--left"))
            {
                var w = ui.LeftoverWindow("CapCut", new List<Leftover> { new Leftover { Kind = "folder", Path = @"C:\Users\me\AppData\Local\CapCut", Size = 2300L << 20 }, new Leftover { Kind = "folder", Path = @"C:\Users\me\Downloads\CapCut", Size = 5L << 20, Sure = false },
                    new Leftover { Kind = "key", Path = @"HKCU\SOFTWARE\Bytedance\CapCut" }, new Leftover { Kind = "value", Path = @"HKCU\SOFTWARE\Microsoft\Windows\CurrentVersion\Run", Value = "CapCut" }, new Leftover { Kind = "file", Path = @"C:\Users\me\Desktop\CapCut.lnk" } }, false, new List<Leftover>());
                w.WindowStartupLocation = WindowStartupLocation.Manual; w.Left = -4000; w.ShowActivated = false; w.Show(); await Task.Delay(400); MainUi.Shot(w, args[1]); Application.Current.Shutdown(); return;
            }
            if (args.Contains("--run"))
            {
                ui.SelectTab();
                ui.Update(true);
                await Task.Delay(args.Contains("--early") ? 900 : 2600); ui.Shot(args[1].Replace(".png", "-mid.png"));
                for (int i = 0; i < 200 && ui.Running; i++) await Task.Delay(100);
                await Task.Delay(200);
            }
            ui.Shot(args[1]); File.WriteAllText(args[1] + ".txt", ui.Summary());
            Application.Current.Shutdown();
        };
    }
}
