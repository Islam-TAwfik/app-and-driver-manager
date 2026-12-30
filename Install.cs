// Installs the chosen updates. The window itself never has administrator rights: it starts this same exe once
// with "--worker <pipe>" (one Windows permission prompt), sends it the list, and gets progress back over the pipe.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Management;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

// Codes, not sentences: the window turns them into Arabic or English.
static class St
{
    public const string Waiting = "waiting", Ready = "ready", SetupFailed = "setupfailed", Restore = "restore", Downloading = "downloading", Installing = "installing", Done = "done", DoneRestart = "donerestart",
        InUse = "inuse", Closing = "closing", Preparing = "preparing", WontClose = "wontclose", OtherInstaller = "otherinstaller", Removing = "removing", OldStays = "oldstays", NoCopy = "nocopy", OtherKind = "otherkind", DoneOldLeft = "doneoldleft", Kept = "kept", Mismatch = "mismatch", BadHash = "badhash", NoFile = "nofile", NotApplicable = "notapplicable", NeedsRestart = "needsrestart",
        Busy = "busy", UserCancelled = "usercancelled", Unsupported = "unsupported", AsUser = "asuser", Stopped = "stopped", Timeout = "timeout", Network = "network", Failed = "failed";
    public static bool IsFinal(string s) { return s != Waiting && s != Ready && s != Restore && s != Downloading && s != Installing && s != AsUser && s != Closing && s != Preparing && s != Removing; }
    public static bool IsOk(string s) { return s == Done || s == DoneRestart || s == DoneOldLeft; }
}

class Outcome
{
    public string State, Detail;
    public Outcome(string s, string d = "") { State = s; Detail = d; }
}

static class Installer
{
    // progress(state, percent); percent is -1 when unknown.
    public static Outcome Install(Update u, Action<string, int, string> progress)
    {
        return Guard(delegate { return u.Kind == "winget" ? App(u, progress) : u.Kind == "catalog" ? CatalogDriver(u, progress) : WuDriver(u, progress); });
    }

    // Downloads a driver before its turn.
    public static void Prepare(Update u, Action<string, int, string> progress, CancellationToken stop)
    {
        var e = new Early();
        e.Bad = Guard(delegate { return u.Kind == "catalog" ? Fetch(u, progress, e.Infs, stop) : WuDriver(u, progress, true); });
        u.Early = e;
    }

    static Outcome Guard(Func<Outcome> work)
    {
        try { return work(); }
        catch (TimeoutException) { return new Outcome(St.Timeout); }
        catch (Exception e)
        {
            var x = e is AggregateException ? e.GetBaseException() : e;
            bool net = x is HttpRequestException || x is System.Net.WebException || x is System.Threading.Tasks.TaskCanceledException;
            return new Outcome(net ? St.Network : St.Failed, x.Message);
        }
    }

    public static Outcome App(Update u, Action<string, int, string> progress)
    {
        if (!Regex.IsMatch(u.Id, @"^[^\s""]+$") || !Regex.IsMatch(u.Source, @"^[\w.-]+$")) return new Outcome(St.Failed, "bad id");
        // winget starts deleting the old files of a portable program before it notices that one is in use.
        if (PortableInUse(u.Id)) return new Outcome(St.InUse);
        if (u.Fresh)
        {
            // Services are left to the uninstaller. Only what this person has open counts.
            var open = Running.In(Running.Folders(u)); int session = System.Diagnostics.Process.GetCurrentProcess().SessionId;
            if (open.Any(p => p.SessionId == session)) return new Outcome(St.InUse);
            bool one = Msi.AnyForUser(u.Name);
            try
            {
                return Reinstall(u, progress, delegate(string args) { string t = ""; int c = Winget.WithProgress(progress, delegate { return Proc.Run(Winget.Exe, args, 3600000, out t); }); return Tuple.Create(c, t); },
                    delegate { return Programs.List().Any(p => p.Name.Equals(u.Name, StringComparison.OrdinalIgnoreCase)); }, one, 15000);
            }
            catch (System.ComponentModel.Win32Exception) { return new Outcome(St.AsUser); }
        }
        progress(u.Fetched ? St.Installing : St.Preparing, -1, "");
        string o = ""; int code; bool mine = !u.Over && Msi.AllForUser(u.Name);
        // Long, because one limit covers a download of several gigabytes and its installation.
        try { code = Winget.WithProgress(progress, delegate
            {
                int c = Proc.Run(Winget.Exe, Winget.UpgradeArgs(u.Id, u.Source, u.Over || mine, mine), 3 * 3600000, out o);
                if (!mine || (uint)c != NoInstaller) return c;
                mine = false; return Proc.Run(Winget.Exe, Winget.UpgradeArgs(u.Id, u.Source), 3 * 3600000, out o); // nothing for one user in this version
            }); }
        catch (System.ComponentModel.Win32Exception) { return new Outcome(St.AsUser); } // winget is per user: let the window try
        var r = FromWinget(code, o);
        // An older second copy makes winget offer the version that is already here.
        if (r.State == St.NotApplicable && Running.Installed(u.Name, u.NewVersion)) return new Outcome(St.DoneOldLeft);
        if (r.State == St.NotApplicable && u.OldVersion.Length > 0 && Running.Installed(u.Name, u.OldVersion)) return new Outcome(St.OtherKind);
        // The new installer may have added a second copy instead of replacing the first.
        return (u.Over || mine) && r.State == St.Done && Running.Installed(u.Name, u.OldVersion) ? new Outcome(St.DoneOldLeft) : r;
    }

    const uint NoInstaller = 0x8A150010;

    // Removes every copy, then installs. Nothing is removed before the new version is here and checked.
    public static Outcome Reinstall(Update u, Action<string, int, string> progress, Func<string, Tuple<int, string>> winget, Func<bool> listed, bool forUser, int waitMs)
    {
        if (!u.Fetched) return new Outcome(St.Network);
        if (listed())
        {
            progress(St.Removing, -1, "");
            var gone = winget(Winget.RemoveArgs(u.Id, u.Source));
            var sw = System.Diagnostics.Stopwatch.StartNew();
            while (listed() && gone.Item1 == 0 && sw.ElapsedMilliseconds < waitMs) Thread.Sleep(500); // some uninstallers finish in the background
            if (listed()) return new Outcome(St.OldStays);
        }
        progress(St.Installing, -1, "");
        var r = winget(Winget.UpgradeArgs(u.Id, u.Source, true, forUser));
        if (forUser && (uint)r.Item1 == NoInstaller) r = winget(Winget.UpgradeArgs(u.Id, u.Source, true));
        var o = FromWinget(r.Item1, r.Item2);
        return St.IsOk(o.State) || listed() ? o : new Outcome(St.NoCopy, o.Detail);
    }

    // Portable programs (uv, Bun, FFmpeg...) live in winget's own folder, named after the package ID.
    public static bool PortableInUse(string id)
    {
        return Running.In(Running.PortableRoots().Select(r => Path.Combine(r, id + "_")).ToList()).Count > 0;
    }

    public static Outcome FromWinget(int code, string output)
    {
        switch ((uint)code)
        {
            case 0: return new Outcome(St.Done);
            // Installed for this user only, or refuses to run as administrator: the window runs it without those rights.
            case 0x8A150056: case 0x8A15007D: return new Outcome(St.AsUser);
            case 0x8A150109: case 0x8A15010B: return new Outcome(St.DoneRestart);
            case 0x8A15010A: return new Outcome(St.NeedsRestart);
            case 0x8A150101: case 0x8A150103: case 0x8A150111: return new Outcome(St.InUse);
            case 0x8A150102: return new Outcome(St.Busy);
            case 0x8A15010C: return new Outcome(St.UserCancelled);
            case 0x8A15002B: return new Outcome(St.NotApplicable);
            case 0x8A150113: case 0x8A150114: return new Outcome(St.Unsupported);
            case 0x8A15008E: return new Outcome(St.OtherInstaller);
            case 0x8A150011: return new Outcome(St.BadHash);
        }
        // The program's own installer failed. Its number says more than winget's.
        var own = Regex.Match(output, @"exit code: (-?\d+)");
        if ((uint)code == 0x8A150006 && own.Success)
            return new Outcome(own.Groups[1].Value == "1618" ? St.Busy : own.Groups[1].Value == "1602" ? St.UserCancelled : St.SetupFailed, own.Groups[1].Value);
        string last = output.Replace("\r", "").Split('\n').Select(l => l.Trim()).LastOrDefault(l => l.Length > 3) ?? "";
        return new Outcome(St.Failed, last + " (0x" + ((uint)code).ToString("X8") + ")");
    }

    // Under Windows\Temp when running as administrator, so other programs of the user cannot swap the files.
    static string work;
    // Unpacked downloads by hash: one package can serve several devices.
    static readonly Dictionary<string, string> unpacked = new Dictionary<string, string>();
    public static void Cleanup() { if (work != null) try { Directory.Delete(work, true); } catch { } work = null; unpacked.Clear(); }
    static string WorkFolder()
    {
        if (work != null) return work;
        string root = Native.IsAdmin() ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Temp") : Path.GetTempPath();
        return work = Directory.CreateDirectory(Path.Combine(root, "AppDriverManager-" + Guid.NewGuid().ToString("N"))).FullName;
    }

    // Downloads and unpacks a catalog driver and returns the INF files that really are for this device.
    public static Outcome Fetch(Update u, Action<string, int, string> progress, List<string> infs, CancellationToken stop = default(CancellationToken))
    {
        progress(St.Downloading, -1, "");
        var links = Catalog.Links(u.Id).GetAwaiter().GetResult();
        if (links.Count == 0) return new Outcome(St.NoFile);
        string dir = WorkFolder(); long before = 0; var meter = new Meter(); var folders = new List<string>();
        for (int i = 0; i < links.Count; i++)
        {
            string to;
            if (unpacked.TryGetValue(links[i].Sha256, out to)) { folders.Add(to); continue; }
            string key = Guid.NewGuid().ToString("N"), cab = Path.Combine(dir, key + ".cab");
            long now = 0;
            Download(Catalog.Http, links[i].Url, cab, delegate(long got, long total)
            {
                now = got; long all = Math.Max(links.Count == 1 ? total : u.Size, before + got);
                string s = meter.At(before + got, all); if (s != null) progress(St.Downloading, Meter.Percent(before + got, all), s);
            }, stop);
            before += now;
            using (var sha = SHA256.Create())
            using (var f = File.OpenRead(cab))
                if (Convert.ToBase64String(sha.ComputeHash(f)) != links[i].Sha256) return new Outcome(St.BadHash);
            string o;
            to = Directory.CreateDirectory(Path.Combine(dir, key)).FullName;
            if (Proc.Run(Sys("expand.exe"), "-F:* \"" + cab + "\" \"" + to + "\"", 10 * 60000, out o) != 0) return new Outcome(St.Failed, "expand");
            File.Delete(cab);
            unpacked[links[i].Sha256] = to; folders.Add(to);
        }
        infs.AddRange(folders.SelectMany(d => Directory.GetFiles(d, "*.inf", SearchOption.AllDirectories)).Where(f => InfFits(File.ReadAllText(f, InfEncoding(f)), u.HardwareId, u.ClassName, Native.IsArm64())));
        return infs.Count == 0 ? new Outcome(St.Mismatch) : null;
    }

    static Encoding InfEncoding(string file)
    {
        var b = new byte[2];
        using (var f = File.OpenRead(file)) f.Read(b, 0, 2);
        return b[0] == 0xFF && b[1] == 0xFE || b[1] == 0 ? Encoding.Unicode : Encoding.Default;
    }

    public static bool InfFits(string inf, string hardwareId, string className, bool arm)
    {
        var lines = inf.Split('\n').Select(l => l.Split(';')[0].Trim()).ToArray();
        // The whole ID, not the start of a longer one.
        var id = new Regex(@"(^|[\s,""=])" + Regex.Escape(hardwareId) + @"($|[\s,""])", RegexOptions.IgnoreCase);
        return lines.Any(l => id.IsMatch(l))
            && lines.Any(l => Regex.IsMatch(l, @"^Class\s*=\s*""?" + Regex.Escape(className) + @"""?$", RegexOptions.IgnoreCase))
            && inf.IndexOf(arm ? "NTarm64" : "NTamd64", StringComparison.OrdinalIgnoreCase) >= 0;
    }

    static string Sys(string exe) { return Path.Combine(Environment.SystemDirectory, exe); }

    public static void Download(HttpClient http, string url, string file, Action<long, long> progress, CancellationToken stop)
    {
        using (var resp = http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, stop).GetAwaiter().GetResult())
        {
            resp.EnsureSuccessStatusCode();
            long total = resp.Content.Headers.ContentLength ?? 0, got = 0;
            using (var s = resp.Content.ReadAsStreamAsync().GetAwaiter().GetResult())
            using (var f = File.Create(file))
            {
                var buf = new byte[1 << 16];
                while (true)
                {
                    var read = s.ReadAsync(buf, 0, buf.Length);
                    if (!read.Wait(60000, stop)) throw new HttpRequestException("download stalled");
                    if (read.Result == 0) break;
                    f.Write(buf, 0, read.Result);
                    got += read.Result;
                    progress(got, total);
                }
            }
            if (total > 0 && got != total) throw new HttpRequestException("download incomplete");
        }
    }

    static Outcome CatalogDriver(Update u, Action<string, int, string> progress)
    {
        if (u.Early == null) Prepare(u, progress, default(CancellationToken));
        if (u.Early.Bad != null) return u.Early.Bad;
        var infs = u.Early.Infs;
        progress(St.Installing, -1, "");
        bool restart = false; string o = ""; int code = 0;
        foreach (string inf in infs)
        {
            // pnputil checks the driver's signature, and only replaces the current driver if the new one ranks better.
            code = Proc.Run(Sys("pnputil.exe"), "/add-driver \"" + inf + "\" /install", 20 * 60000, out o);
            if (code == 3010 || code == 1641) restart = true;
            else if (code != 0 && code != 259) return new Outcome(St.Failed, "pnputil " + code);
        }
        // Believe the device, not the exit code.
        var now = Devices.InstalledVersion(u.InstanceId);
        if (now != null && now >= new Version(u.NewVersion)) return new Outcome(restart ? St.DoneRestart : St.Done);
        return new Outcome(restart ? St.DoneRestart : St.Kept);
    }

    static Outcome WuDriver(Update u, Action<string, int, string> progress, bool onlyDownload = false)
    {
        if (u.Early != null && u.Early.Bad != null) return u.Early.Bad;
        progress(u.Early != null ? St.Installing : St.Downloading, -1, "");
        dynamic session = Activator.CreateInstance(Type.GetTypeFromProgID("Microsoft.Update.Session"));
        dynamic found = session.CreateUpdateSearcher().Search("UpdateID='" + new Guid(u.Id) + "'");
        if (found.Updates.Count == 0) return new Outcome(St.NotApplicable);
        dynamic one = Activator.CreateInstance(Type.GetTypeFromProgID("Microsoft.Update.UpdateColl"));
        dynamic up = found.Updates.Item(0);
        if (!up.EulaAccepted) up.AcceptEula();
        one.Add(up);
        dynamic dl = session.CreateUpdateDownloader(); dl.Updates = one;
        dynamic dr = dl.Download();
        if ((int)dr.ResultCode != 2) return new Outcome(St.Failed, "Windows Update 0x" + ((int)dr.HResult).ToString("X8"));
        if (onlyDownload) return null;
        progress(St.Installing, -1, "");
        dynamic ins = session.CreateUpdateInstaller(); ins.Updates = one;
        dynamic ir = ins.Install();
        if ((int)ir.ResultCode != 2) return new Outcome(St.Failed, "Windows Update 0x" + ((int)ir.HResult).ToString("X8"));
        return new Outcome((bool)ir.RebootRequired ? St.DoneRestart : St.Done);
    }

    // Best effort: does nothing when System Protection is off, or when Windows made a point in the last 24 hours.
    public static bool RestorePoint()
    {
        try
        {
            using (var c = new ManagementClass(@"\\.\root\default", "SystemRestore", null))
            using (var p = c.GetMethodParameters("CreateRestorePoint"))
            {
                p["Description"] = "App and Driver Manager"; p["RestorePointType"] = 10; p["EventType"] = 100; // 10 = driver install, 100 = begin
                using (var r = c.InvokeMethod("CreateRestorePoint", p, new InvokeMethodOptions { Timeout = TimeSpan.FromMinutes(3) }))
                    return Convert.ToUInt32(r["ReturnValue"]) == 0;
            }
        }
        catch (Exception) { return false; }
    }
}

// Lines on the pipe: fields separated by tabs.
static class Wire
{
    static string Clean(string s) { return (s ?? "").Replace('\t', ' ').Replace('\r', ' ').Replace('\n', ' '); }
    public static string Join(params string[] f) { return string.Join("\t", f.Select(Clean)); }
    public static string Pack(int index, Update u)
    {
        return Join("JOB", index.ToString(), u.Kind, u.Id, u.Source, u.HardwareId, u.InstanceId, u.ClassName, u.NewVersion, u.Name, u.OldVersion, u.Fresh ? "2" : u.Over ? "1" : "0", u.Size.ToString());
    }
    public static Update Unpack(string[] f)
    {
        return new Update { Kind = f[2], Id = f[3], Source = f[4], HardwareId = f[5], InstanceId = f[6], ClassName = f[7], NewVersion = f[8], Name = f[9], OldVersion = f[10], Over = f[11] == "1", Fresh = f[11] == "2", Size = long.Parse(f[12]) };
    }
}

static class Worker
{
    public static int Serve(string pipeName, bool dry)
    {
        using (var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous))
        {
            if (!Regex.IsMatch(pipeName, "^AppDriverManager-[0-9a-f]{32}$")) return 2;
            pipe.Connect(15000);
            // Anything on this PC can start the task, so take orders only from our own window.
            if (!Native.ServerIsUs(pipe)) return 3;
            var r = new StreamReader(pipe, new UTF8Encoding(false));
            var w = new StreamWriter(pipe, new UTF8Encoding(false)) { AutoFlush = true };
            Action<int, string, int, string> send = delegate(int i, string s, int p, string d) { lock (w) w.WriteLine(Wire.Join("S", i.ToString(), s, p.ToString(), d)); };
            var jobs = new List<KeyValuePair<int, Update>>();
            string line; var deletes = new List<Leftover>();
            while ((line = r.ReadLine()) != null && line != "GO")
            {
                if (line == "PROBE")
                {
                    string list = ""; int code = Proc.Run(Winget.Exe, "upgrade --accept-source-agreements --disable-interactivity", 90000, out list);
                    w.WriteLine("worker administrator: " + Native.IsAdmin() + "\r\nwinget: " + Winget.Exe + "\r\nexit code " + code + ", updates " + Winget.Parse(list).Count);
                    pipe.WaitForPipeDrain(); return 0;
                }
                if (line == "SELFUPDATE") { w.WriteLine(SelfUpdate.Apply()); pipe.WaitForPipeDrain(); return 0; }
                var f = line.Split('\t');
                if (f[0] == "UNINSTALL" && f.Length >= 3)
                {
                    // Only the name comes from the window. The command is read from the part of the registry that only administrators can change.
                    var view = f[2] == "32" ? Microsoft.Win32.RegistryView.Registry32 : Microsoft.Win32.RegistryView.Registry64; Program p;
                    using (var root = Microsoft.Win32.RegistryKey.OpenBaseKey(Microsoft.Win32.RegistryHive.LocalMachine, view))
                    using (var k = root.OpenSubKey(Programs.Root + "\\" + f[1])) p = Programs.Read(k, f[1], true, view);
                    string res = "GONE";
                    try { if (p != null && !Programs.Uninstall(p)) res = "LEFT"; } catch (Exception e) { res = "ERROR\t" + e.Message; }
                    w.WriteLine(res); pipe.WaitForPipeDrain(); return 0;
                }
                if (f[0] == "DEL" && f.Length >= 5) { deletes.Add(Leftover.Unpack(f)); continue; }
                if (f[0] == "DELETE")
                {
                    var going = deletes.Where(l => l.Kind == "key").Select(l => l.Path).ToList();
                    var others = Programs.List().Where(o => !going.Contains(o.KeyPath, StringComparer.OrdinalIgnoreCase)).ToList();
                    foreach (var l in deletes) w.WriteLine(Leftovers.Delete(l, others) ? "1" : "0");
                    pipe.WaitForPipeDrain(); return 0;
                }
                if (f[0] == "JOB" && f.Length >= 13) jobs.Add(new KeyValuePair<int, Update>(int.Parse(f[1]), Wire.Unpack(f)));
            }
            if (line == null) return 1;
            bool stop = false; var cut = new CancellationTokenSource(); var changed = new AutoResetEvent(false);
            // "STOP", or the window going away, ends the work after the current item. Nothing is cut off half way.
            string answer = null; var answered = new AutoResetEvent(false);
            var listen = new Thread(delegate()
            {
                try { string l; while ((l = r.ReadLine()) != null)
                    {
                        var f = l.Split('\t'); int n;
                        if (l == "STOP") { stop = true; cut.Cancel(); changed.Set(); }
                        else if (f[0] == "READY" && f.Length == 3 && int.TryParse(f[1], out n)) { foreach (var j in jobs.Where(x => x.Key == n)) { j.Value.Fetched = f[2] == "1"; j.Value.Ready = true; } changed.Set(); }
                        else { answer = l; answered.Set(); }
                    }
                } catch { }
                stop = true; cut.Cancel(); answered.Set(); changed.Set();
            }) { IsBackground = true };
            listen.Start();
            // The window downloads the programs. Drivers are downloaded here, in a folder that only administrators can change.
            var early = new Thread(delegate()
            {
                foreach (var j in jobs.Where(x => x.Value.IsDriver))
                {
                    if (stop) return;
                    int index = j.Key; Action<string, int, string> show = delegate(string s, int p, string d) { try { send(index, s, p, d); } catch (IOException) { stop = true; } };
                    if (dry) j.Value.Early = new Early(); else Installer.Prepare(j.Value, show, cut.Token);
                    if (!stop && j.Value.Early.Bad == null) show(St.Ready, -1, "");
                    j.Value.Ready = true; changed.Set();
                }
            }) { IsBackground = true };
            early.Start();
            if (!dry && jobs.Any(j => j.Value.IsDriver))
            {
                send(-1, St.Restore, -1, "");
                Installer.RestorePoint();
            }
            var left = jobs.ToList();
            while (left.Count > 0)
            {
                if (stop) { early.Join(5000); try { foreach (var x in left) send(x.Key, St.Stopped, -1, ""); } catch (IOException) { } break; }
                int at = Next(left.Select(x => x.Value).ToList());
                if (at < 0) { changed.WaitOne(1000); continue; }
                var j = left[at]; left.RemoveAt(at);
                int index = j.Key;
                Action<string, int, string> progress = delegate(string s, int p, string d) { try { send(index, s, p, d); } catch (IOException) { stop = true; } };
                Func<bool, Outcome> run = delegate(bool again) { return dry ? DryRun(progress, !again && j.Value.Id == "Zoom.Zoom.EXE") : Installer.Install(j.Value, progress); };
                var o = run(false);
                if (o.State == St.InUse)
                {
                    // The window knows whether closing is allowed, and does it.
                    try { lock (w) w.WriteLine(Wire.Join("C", index.ToString())); } catch (IOException) { break; }
                    answered.WaitOne(90000);
                    if (answer == "CLOSED") o = run(true); else if (answer == "WONT") o = new Outcome(St.WontClose);
                    answer = null;
                }
                try { send(index, o.State, -1, o.Detail); } catch (IOException) { break; }
            }
            early.Join(5000); Installer.Cleanup();
            try { lock (w) w.WriteLine("END"); pipe.WaitForPipeDrain(); } catch (IOException) { }
            return 0;
        }
    }

    // The first one whose file is here. Network drivers wait until everything is downloaded, because they drop the connection. -1 = none yet.
    public static int Next(List<Update> left)
    {
        Func<Update, bool> net = u => u.IsDriver && u.ClassName.Equals("Net", StringComparison.OrdinalIgnoreCase);
        int i = left.FindIndex(u => !net(u) && u.Ready);
        return i >= 0 ? i : left.All(u => net(u) && u.Ready) ? 0 : -1;
    }

    static Outcome DryRun(Action<string, int, string> progress, bool inUse)
    {
        if (inUse) return new Outcome(St.InUse);
        progress(St.Installing, -1, ""); Thread.Sleep(200);
        return new Outcome(St.Done);
    }
}
