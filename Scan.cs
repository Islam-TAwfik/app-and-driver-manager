// Finds updates. Nothing here changes the computer.
//  - Drivers: Microsoft Update Catalog, searched with each device's own hardware ID, plus Windows Update.
//  - Programs: winget, the package manager that comes with Windows 11.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Management;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;

class Update
{
    public string Kind;          // "catalog", "wu" or "winget"
    public string Id;            // catalog / Windows Update ID, or winget package ID
    public string Name, Vendor = "", OldVersion = "", NewVersion = "", ClassName = "", Source = "winget";
    public string HardwareId = "", InstanceId = "";
    public long Size;
    public DateTime Date;
    public bool Fetched; // its file is already downloaded
    public Early Early; // a driver that was downloaded and checked before its turn
    public volatile bool Ready; // its turn can come
    public bool Over; // run the new installer over the old copy, even though winget sees another kind of installer
    public bool Fresh; // remove every installed copy first, then install the new version
    public bool IsDriver { get { return Kind != "winget"; } }
    // Ignoring is per device or per program, so it also covers later versions.
    public string Key { get { return Kind == "winget" ? "app:" + Id : "drv:" + (HardwareId.Length > 0 ? HardwareId : Name); } }
}

class Early { public Outcome Bad; public List<string> Infs = new List<string>(); }

class Device
{
    public string Name, ClassName, InstanceId, Provider = "", MatchingId = "";
    public string[] HardwareIds = new string[0];
    public Version Version;
    public DateTime Date;
    public bool Missing;
}

static class Proc
{
    // Runs a console program without a window. Returns its exit code; output has both streams.
    public static int Run(string exe, string args, int timeoutMs, out string output)
    {
        var sb = new StringBuilder();
        using (var p = new Process())
        {
            p.StartInfo = new ProcessStartInfo(exe, args)
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
            };
            DataReceivedEventHandler add = delegate(object s, DataReceivedEventArgs e) { if (e.Data != null) lock (sb) sb.AppendLine(e.Data); };
            p.OutputDataReceived += add; p.ErrorDataReceived += add;
            p.Start(); p.BeginOutputReadLine(); p.BeginErrorReadLine();
            if (!p.WaitForExit(timeoutMs)) { try { p.Kill(); } catch { } throw new TimeoutException(exe); }
            // An installer can leave a child holding the pipes open, so do not wait for them forever.
            Task.Run(delegate { try { p.WaitForExit(); } catch { } }).Wait(3000);
            lock (sb) output = sb.ToString();
            return p.ExitCode;
        }
    }
}

static class Winget
{
    static string exe;
    // The usual "winget.exe" is found through folders that any program of this user can write to. As administrator, use the real one.
    public static string Exe
    {
        get
        {
            if (exe != null) return exe;
            exe = "winget.exe";
            if (Native.IsAdmin()) try
            {
                string apps = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "WindowsApps");
                exe = Directory.GetDirectories(apps, "Microsoft.DesktopAppInstaller_*__8wekyb3d8bbwe").Select(d => Path.Combine(d, "winget.exe")).Where(System.IO.File.Exists)
                    .OrderByDescending(f => new Version(Path.GetFileName(Path.GetDirectoryName(f)).Split('_')[1])).FirstOrDefault() ?? exe;
            }
            catch (Exception) { }
            return exe;
        }
    }

    public static bool Available()
    {
        try { string o; return Proc.Run("winget.exe", "--version", 20000, out o) == 0; } catch { return false; }
    }

    public static List<Update> Scan()
    {
        string o;
        Proc.Run("winget.exe", "upgrade --accept-source-agreements --disable-interactivity", 180000, out o);
        return Parse(o);
    }

    // winget has no machine-readable output for this list, so read the table by its column positions.
    public static List<Update> Parse(string text)
    {
        var list = new List<Update>();
        var lines = text.Replace("\r", "").Split('\n');
        for (int i = 1; i < lines.Length; i++)
        {
            if (!Regex.IsMatch(lines[i], @"^-{20,}\s*$")) continue;
            string head = lines[i - 1];
            var cols = Regex.Matches(head, @"\S+").Cast<Match>().Select(m => m.Index).ToArray();
            if (cols.Length != 5) cols = Regex.Matches(head, @"\S+(?: \S+)*").Cast<Match>().Select(m => m.Index).ToArray();
            if (cols.Length < 4) continue;
            for (int k = 0; k < cols.Length; k++) cols[k] = Width(head.Substring(0, cols[k]));
            for (int r = i + 1; r < lines.Length; r++)
            {
                if (r + 1 < lines.Length && Regex.IsMatch(lines[r + 1], @"^-{20,}\s*$")) break; // next table's header
                var c = Cells(lines[r], cols);
                if (c == null) continue;
                if (!Regex.IsMatch(c[1], @"^[^\s…]+$") || c[2].Length == 0 || !Regex.IsMatch(c[3], @"^[\w<>][^…]*$")) continue;
                if (list.Any(x => x.Id == c[1])) continue;
                list.Add(new Update { Kind = "winget", Name = c[0], Id = c[1], OldVersion = c[2], NewVersion = c[3], Source = c.Length > 4 && c[4].Length > 0 ? c[4] : "winget" });
            }
        }
        return list;
    }

    static string[] Cells(string line, int[] cols)
    {
        var cells = new StringBuilder[cols.Length];
        for (int k = 0; k < cells.Length; k++) cells[k] = new StringBuilder();
        int w = 0, col = 0;
        foreach (char ch in line)
        {
            while (col + 1 < cols.Length && w >= cols[col + 1])
            {
                // A real row has a space just before every column.
                if (cells[col].Length > 0 && cells[col][cells[col].Length - 1] != ' ') return null;
                col++;
            }
            cells[col].Append(ch);
            w += CharWidth(ch);
        }
        if (col < 3) return null;
        return cells.Select(c => c.ToString().Trim()).ToArray();
    }

    static int Width(string s) { return s.Sum(c => CharWidth(c)); }
    static int CharWidth(char c)
    {
        if (c >= 0x1100 && (c <= 0x115F || (c >= 0x2E80 && c <= 0xA4CF) || (c >= 0xAC00 && c <= 0xD7A3) || (c >= 0xF900 && c <= 0xFAFF) || (c >= 0xFF00 && c <= 0xFF60))) return 2;
        var cat = char.GetUnicodeCategory(c);
        return cat == UnicodeCategory.NonSpacingMark || cat == UnicodeCategory.Format ? 0 : 1;
    }

    // winget shows no progress when its output is not a console, but Windows' own download service does. Null = nothing downloading.
    public static long[] DownloadBytes()
    {
        try
        {
            using (var s = new ManagementObjectSearcher(@"root\Microsoft\Windows\DeliveryOptimization", "SELECT Status,PredefinedCallerApplication,TotalBytesDownloaded,FileSize FROM MSFT_DeliveryOptimizationFile"))
            using (var all = s.Get())
                foreach (ManagementObject o in all)
                {
                    ulong size = Convert.ToUInt64(o["FileSize"] ?? 0UL);
                    if (Convert.ToInt32(o["Status"] ?? -1) == 0 && size > 0 && (o["PredefinedCallerApplication"] as string) == "Windows Package Manager") // 0 = downloading
                        return new[] { (long)Convert.ToUInt64(o["TotalBytesDownloaded"] ?? 0UL), (long)size };
                }
        }
        catch (Exception) { }
        return null;
    }

    // Reports the download while action runs, then that it is installing.
    public static T WithProgress<T>(Action<string, int, string> progress, Func<T> action)
    {
        var done = new ManualResetEvent(false);
        var t = new Thread(delegate()
        {
            Meter m = null;
            while (!done.WaitOne(1500))
            {
                var b = DownloadBytes();
                if (done.WaitOne(0)) return;
                if (b != null) { if (m == null) m = new Meter(); progress(St.Downloading, Meter.Percent(b[0], b[1]), m.At(b[0], b[1], true)); }
                else if (m != null) { m = null; progress(St.Installing, -1, ""); }
            }
        }) { IsBackground = true };
        t.Start();
        try { return action(); } finally { done.Set(); t.Join(5000); }
    }

    public static string UpgradeArgs(string id, string source, bool over = false, bool forUser = false)
    {
        // "install --force" skips the search for an installed copy, which is where winget refuses.
        return (over ? "install --force" : "upgrade") + " --id \"" + id + "\" --exact --source " + source +
            (forUser ? " --scope user" : "") + " --silent --accept-package-agreements --accept-source-agreements --disable-interactivity";
    }
    public static string RemoveArgs(string id, string source)
    {
        return "uninstall --id \"" + id + "\" --exact --source " + source + " --all-versions --silent --accept-source-agreements --disable-interactivity";
    }
}

// Windows Installer products that belong to one user are sometimes listed as if they belonged to the whole PC.
// winget believes the list, and then adds a second copy for everyone or refuses a version made for one user.
static class Msi
{
    [System.Runtime.InteropServices.DllImport("msi.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    static extern int MsiGetProductInfo(string product, string property, StringBuilder value, ref int length);
    // For each copy with this name in the PC's list: true when it really belongs to this user only.
    static List<bool> Copies(string name)
    {
        var list = new List<bool>();
        foreach (var p in Programs.List().Where(p => p.Machine && p.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
        {
            Guid g; var v = new StringBuilder(16); int n = v.Capacity;
            list.Add(Guid.TryParse(p.KeyName, out g) && MsiGetProductInfo(p.KeyName, "AssignmentType", v, ref n) == 0 && v.ToString() == "0");
        }
        return list;
    }
    public static bool AllForUser(string name) { var c = Copies(name); return c.Count > 0 && c.All(x => x); }
    public static bool AnyForUser(string name) { return Copies(name).Any(x => x); }
}

static class Devices
{
    // Firmware (BIOS) is left out on purpose: a failed firmware update can stop a computer from starting.
    static readonly string[] SkipClasses = { "Firmware", "Volume", "VolumeSnapshot", "DiskDrive", "Computer", "Processor", "AudioEndpoint", "PrintQueue", "SoftwareDevice" };

    public static List<Device> List()
    {
        var list = new List<Device>();
        using (var s = new ManagementObjectSearcher("SELECT DeviceID,Name,PNPClass,HardwareID,ConfigManagerErrorCode FROM Win32_PnPEntity"))
        using (var all = s.Get())
            foreach (ManagementObject o in all)
            {
                string id = o["DeviceID"] as string ?? "", cls = o["PNPClass"] as string ?? "";
                var hw = o["HardwareID"] as string[];
                if (hw == null || hw.Length == 0 || SkipClasses.Contains(cls)) continue;
                if (id.StartsWith("ROOT\\", StringComparison.OrdinalIgnoreCase) || id.StartsWith("SWD\\", StringComparison.OrdinalIgnoreCase)) continue;
                var d = new Device { InstanceId = id, Name = (o["Name"] as string ?? hw[0]).Trim(), ClassName = cls, HardwareIds = hw };
                d.Missing = Convert.ToInt32(o["ConfigManagerErrorCode"] ?? 0) == 28; // 28 = no driver installed
                ReadDriver(d);
                if (!d.Missing && (d.Version == null || d.Provider.StartsWith("Microsoft", StringComparison.OrdinalIgnoreCase))) continue;
                list.Add(d);
            }
        return list;
    }

    static void ReadDriver(Device d)
    {
        try
        {
            using (var e = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Enum\" + d.InstanceId))
            {
                string drv = e == null ? null : e.GetValue("Driver") as string;
                if (drv == null) return;
                using (var c = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Class\" + drv))
                {
                    if (c == null) return;
                    d.Provider = c.GetValue("ProviderName") as string ?? "";
                    d.MatchingId = c.GetValue("MatchingDeviceId") as string ?? "";
                    Version.TryParse(c.GetValue("DriverVersion") as string ?? "", out d.Version);
                    DateTime.TryParseExact(c.GetValue("DriverDate") as string ?? "", "M-d-yyyy", CultureInfo.InvariantCulture, DateTimeStyles.None, out d.Date);
                }
            }
        }
        catch (System.Security.SecurityException) { }
    }

    public static Version InstalledVersion(string instanceId)
    {
        var d = new Device { InstanceId = instanceId };
        ReadDriver(d);
        return d.Version;
    }
}

class CatalogRow
{
    public string Id, Title, Products, Vendor, ClassName;
    public DateTime Date;
    public Version Version;
    public long Size;
}

// Microsoft limits how many searches one PC makes. Answers are kept for a while, so scanning again only asks what is missing.
static class CatalogCache
{
    public static string File = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "App and Driver Manager", "catalog-cache.txt");
    static readonly TimeSpan Keep = TimeSpan.FromHours(12);
    static readonly object gate = new object();
    static Dictionary<string, KeyValuePair<DateTime, List<CatalogRow>>> map;

    static void Load()
    {
        map = new Dictionary<string, KeyValuePair<DateTime, List<CatalogRow>>>(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (!System.IO.File.Exists(File)) return;
            List<CatalogRow> rows = null;
            foreach (string l in System.IO.File.ReadAllLines(File))
            {
                var f = l.Split('\t');
                if (f[0] == "Q")
                {
                    rows = new List<CatalogRow>();
                    var at = new DateTime(long.Parse(f[2]), DateTimeKind.Utc);
                    if (at <= DateTime.UtcNow && DateTime.UtcNow - at < Keep) map[f[1]] = new KeyValuePair<DateTime, List<CatalogRow>>(at, rows);
                }
                else rows.Add(Catalog.MakeRow(f[1], f[2], f[3], new DateTime(long.Parse(f[4])), long.Parse(f[5])));
            }
        }
        catch (Exception) { map.Clear(); } // a damaged cache is only a cache
    }
    public static List<CatalogRow> Get(string id)
    {
        lock (gate)
        {
            if (map == null) Load();
            KeyValuePair<DateTime, List<CatalogRow>> v;
            return map.TryGetValue(id, out v) && DateTime.UtcNow - v.Key < Keep ? v.Value : null;
        }
    }
    public static void Put(string id, List<CatalogRow> rows) { lock (gate) { if (map == null) Load(); map[id] = new KeyValuePair<DateTime, List<CatalogRow>>(DateTime.UtcNow, rows); } }
    public static void Save()
    {
        lock (gate)
        {
            if (map == null) return;
            var o = new List<string>();
            foreach (var e in map)
            {
                o.Add("Q\t" + e.Key + "\t" + e.Value.Key.Ticks);
                foreach (var r in e.Value.Value) o.Add("R\t" + r.Id + "\t" + r.Title + "\t" + r.Products + "\t" + r.Date.Ticks + "\t" + r.Size);
            }
            try { System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(File)); System.IO.File.WriteAllLines(File, o); }
            catch (System.IO.IOException) { } catch (UnauthorizedAccessException) { }
        }
    }
    public static void Reset() { lock (gate) map = null; }
}

class ThrottledException : Exception { }

static class Catalog
{
    const string Base = "https://www.catalog.update.microsoft.com/";
    public static readonly HttpClient Http = MakeClient();

    static HttpClient MakeClient()
    {
        ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
        ServicePointManager.DefaultConnectionLimit = 12;
        var c = new HttpClient(new HttpClientHandler { AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate });
        c.Timeout = TimeSpan.FromSeconds(40);
        c.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64)");
        return c;
    }

    public static async Task<List<CatalogRow>> Search(string hardwareId)
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                string html = await Http.GetStringAsync(Base + "Search.aspx?q=" + Uri.EscapeDataString(hardwareId)).ConfigureAwait(false);
                // Looks like "no results" but means "too many searches": never treat it as up to date.
                if (IsThrottled(html)) throw new ThrottledException();
                var rows = ParseRows(html);
                if (rows.Count == 0 && html.Contains("Error number")) throw new HttpRequestException("catalog error page");
                return rows;
            }
            catch (ThrottledException) { throw; } // asking again would only make it longer
            catch (Exception) { if (attempt >= 2) throw; }
            await Task.Delay(1000 * (attempt + 1)).ConfigureAwait(false);
        }
    }

    public static bool IsThrottled(string html) { return html.Contains("catalogBody_searchThrottled") || html.Contains("Too many search requests"); }

    public static List<CatalogRow> ParseRows(string html)
    {
        var rows = new List<CatalogRow>();
        foreach (Match m in Regex.Matches(html, @"<tr[^>]*id=""([0-9a-f-]{36})_R\d+"".*?</tr>", RegexOptions.Singleline | RegexOptions.IgnoreCase))
        {
            var c = Regex.Matches(m.Value, @"<td[^>]*>(.*?)</td>", RegexOptions.Singleline).Cast<Match>().Select(x => Text(x.Groups[1].Value)).ToArray();
            if (c.Length < 7) continue;
            DateTime date; DateTime.TryParse(c[4], CultureInfo.GetCultureInfo("en-US"), DateTimeStyles.None, out date);
            var s = Regex.Match(m.Value, @"_originalSize"">(\d+)<");
            var r = MakeRow(m.Groups[1].Value, c[1], c[2], date, s.Success ? long.Parse(s.Groups[1].Value) : 0);
            if (r != null) rows.Add(r);
        }
        return rows;
    }

    // The maker, class and version are only in the title. Null when the title has another shape.
    public static CatalogRow MakeRow(string id, string title, string products, DateTime date, long size)
    {
        var r = new CatalogRow { Id = id, Title = title, Products = products, Date = date, Size = size };
        var t = Regex.Match(title, @"^(?<p>.+) (?<c>\S+) Driver Update \((?<v>[\d.]+)\)$");
        if (!t.Success) t = Regex.Match(title, @"^(?<p>.+?) - (?<c>[^-]+?) - (?<v>\d[\d.]+)$");
        if (!t.Success || !Version.TryParse(t.Groups["v"].Value, out r.Version)) return null;
        r.Vendor = t.Groups["p"].Value; r.ClassName = t.Groups["c"].Value;
        return r;
    }

    static string Text(string html)
    {
        return Regex.Replace(WebUtility.HtmlDecode(Regex.Replace(html, "<[^>]+>", " ")), @"\s+", " ").Trim();
    }

    // The oldest Windows build a catalog entry is made for, or 0 if it is not for this Windows.
    public static int ProductFloor(string products, int build)
    {
        int best = 0;
        foreach (Match m in Regex.Matches(products, @"Client(?: S)?, version (\d\dH\d) and later"))
        {
            int b;
            switch (m.Groups[1].Value)
            {
                case "21H2": b = 22000; break;
                case "22H2": b = 22621; break;
                case "23H2": b = 22631; break;
                case "24H2": b = 26100; break;
                case "25H2": b = 26200; break;
                case "26H1": b = 28000; break;
                default: continue; // a version this program does not know yet
            }
            if (b <= build && b > best) best = b;
        }
        if (best == 0 && Regex.IsMatch(products, @"Windows 10( S)?, (Vibranium|version \w+) and later")) best = 19041;
        return best;
    }

    static string FirstWord(string s) { return Regex.Match(s ?? "", @"[A-Za-z0-9]+").Value.ToLowerInvariant(); }

    // The newest entry that is really newer than what the device has, from the same maker and of the same class.
    public static CatalogRow Pick(IEnumerable<CatalogRow> rows, Device d, int build)
    {
        return rows.Where(r => ProductFloor(r.Products, build) > 0)
            .Where(r => d.Missing
                ? !r.ClassName.Equals("Extension", StringComparison.OrdinalIgnoreCase) && !r.ClassName.Equals("Firmware", StringComparison.OrdinalIgnoreCase)
                : r.ClassName.Equals(d.ClassName, StringComparison.OrdinalIgnoreCase)
                    && FirstWord(r.Vendor) == FirstWord(d.Provider) && r.Version > d.Version && r.Date >= d.Date)
            .OrderByDescending(r => r.Date).ThenByDescending(r => r.Version).ThenByDescending(r => ProductFloor(r.Products, build))
            .FirstOrDefault();
    }

    // IDs to look up: from the most specific one down to the one the current driver was matched with.
    // Anything less specific would lose to the current driver when Windows ranks them.
    public static List<string> IdsToSearch(Device d)
    {
        var ids = new List<string>();
        foreach (string h in d.HardwareIds)
        {
            bool match = !d.Missing && h.Equals(d.MatchingId, StringComparison.OrdinalIgnoreCase);
            // Makers publish drivers for a device, not for one revision of it, so skip those IDs to save searches.
            if (match || !Regex.IsMatch(h, "&(REV|CC)_", RegexOptions.IgnoreCase)) ids.Add(h);
            if (match) return ids;
        }
        if (d.Missing) return ids;
        // Matched through a compatible ID, which is a generic driver: only that exact ID is comparable.
        if (d.MatchingId.Length > 0) ids.Add(d.MatchingId);
        return ids;
    }

    public class Result { public List<Update> Updates = new List<Update>(); public int Checked, Failed, Searches; public bool Throttled; }

    public static async Task<Result> Scan(Action<int, int> progress)
    {
        var res = new Result();
        int build = Environment.OSVersion.Version.Build;
        var devices = await Task.Run(() => Devices.List()).ConfigureAwait(false);
        var groups = devices.GroupBy(d => (d.ClassName + "|" + d.HardwareIds[0] + "|" + d.Version).ToUpperInvariant()).Select(g => g.First()).ToList();
        var cache = new Dictionary<string, Task<List<CatalogRow>>>(StringComparer.OrdinalIgnoreCase);
        var gate = new SemaphoreSlim(3);
        Func<string, Task<List<CatalogRow>>> lookup = delegate(string id)
        {
            lock (cache)
            {
                Task<List<CatalogRow>> t;
                if (!cache.TryGetValue(id, out t))
                    cache[id] = t = Task.Run(async delegate
                    {
                        await gate.WaitAsync().ConfigureAwait(false);
                        try
                        {
                            var rows = CatalogCache.Get(id);
                            if (rows != null) return rows;
                            if (res.Throttled) throw new ThrottledException();
                            Interlocked.Increment(ref res.Searches);
                            rows = await Search(id).ConfigureAwait(false);
                            CatalogCache.Put(id, rows);
                            return rows;
                        }
                        catch (ThrottledException) { res.Throttled = true; throw; }
                        finally { gate.Release(); }
                    });
                return t;
            }
        };
        int done = 0;
        var found = new List<Tuple<Device, CatalogRow, string>>();
        await Task.WhenAll(groups.Select(async delegate(Device d)
        {
            bool failed = false;
            CatalogRow best = null; string bestId = null;
            foreach (string id in IdsToSearch(d))
            {
                try
                {
                    var r = Pick(await lookup(id).ConfigureAwait(false), d, build);
                    if (r != null && (best == null || r.Date > best.Date || (r.Date == best.Date && r.Version > best.Version))) { best = r; bestId = id; }
                    if (d.Missing && best != null) break;
                }
                catch (Exception) { failed = true; }
            }
            lock (found)
            {
                if (failed) res.Failed++;
                if (best != null) found.Add(Tuple.Create(d, best, bestId));
                progress(++done, groups.Count);
            }
        })).ConfigureAwait(false);
        CatalogCache.Save();
        res.Checked = groups.Count;
        // One driver package often serves several devices: show it once.
        foreach (var g in found.GroupBy(f => f.Item2.Vendor + "|" + f.Item2.ClassName + "|" + f.Item2.Version + "|" + f.Item2.Size))
        {
            var f = g.OrderBy(x => x.Item1.Name.Length).First();
            res.Updates.Add(new Update
            {
                Kind = "catalog", Id = f.Item2.Id, Vendor = f.Item1.Missing ? f.Item2.Vendor : f.Item1.Provider,
                Name = f.Item1.Name + (g.Count() > 1 ? " (+" + (g.Count() - 1) + ")" : ""),
                OldVersion = f.Item1.Missing ? "" : f.Item1.Version.ToString(), NewVersion = f.Item2.Version.ToString(),
                ClassName = f.Item1.Missing ? f.Item2.ClassName : f.Item1.ClassName, HardwareId = f.Item3, InstanceId = f.Item1.InstanceId, Size = f.Item2.Size, Date = f.Item2.Date
            });
        }
        res.Updates = res.Updates.OrderBy(u => u.Name).ToList();
        return res;
    }

    public class FileLink { public string Url, Sha256; }

    public static async Task<List<FileLink>> Links(string updateId)
    {
        string json = "[{\"size\":0,\"languages\":\"\",\"uidInfo\":\"" + updateId + "\",\"updateID\":\"" + updateId + "\"}]";
        var body = new StringContent("updateIDs=" + Uri.EscapeDataString(json), Encoding.UTF8, "application/x-www-form-urlencoded");
        var resp = await Http.PostAsync(Base + "DownloadDialog.aspx", body).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        return ParseLinks(await resp.Content.ReadAsStringAsync().ConfigureAwait(false));
    }

    public static List<FileLink> ParseLinks(string html)
    {
        var list = new List<FileLink>();
        foreach (Match m in Regex.Matches(html, @"files\[(\d+)\]\.url = '([^']+)'"))
        {
            var u = new Uri(m.Groups[2].Value);
            // Only Microsoft's own servers.
            if (!u.Host.EndsWith(".windowsupdate.com") && !u.Host.EndsWith(".microsoft.com")) continue;
            var sha = Regex.Match(html, @"files\[" + m.Groups[1].Value + @"\]\.sha256 = '([^']+)'");
            if (sha.Success) list.Add(new FileLink { Url = u.ToString(), Sha256 = sha.Groups[1].Value });
        }
        return list;
    }
}

static class WindowsUpdate
{
    public static List<Update> Scan()
    {
        var list = new List<Update>();
        dynamic session = Activator.CreateInstance(Type.GetTypeFromProgID("Microsoft.Update.Session"));
        // Optional drivers need their own DeploymentAction; without it the search leaves them out.
        const string q = "IsInstalled=0 and Type='Driver' and DeploymentAction=";
        dynamic r = session.CreateUpdateSearcher().Search("(" + q + "'Installation') or (" + q + "'OptionalInstallation')");
        for (int i = 0; i < r.Updates.Count; i++)
        {
            dynamic u = r.Updates.Item(i);
            string title = u.Title, cls = u.DriverClass ?? "", hw = u.DriverHardwareID ?? "";
            if (cls.Equals("Firmware", StringComparison.OrdinalIgnoreCase)) continue;
            var v = Regex.Match(title, @"\d+(\.\d+){2,3}");
            list.Add(new Update
            {
                Kind = "wu", Id = u.Identity.UpdateID, Name = (string)u.DriverModel ?? title, Vendor = u.DriverProvider ?? "", ClassName = cls,
                HardwareId = hw, NewVersion = v.Value, Size = (long)(decimal)u.MaxDownloadSize, Date = u.DriverVerDate
            });
        }
        return list;
    }

    // Leaves out what the catalog already offers for the same device in the same or a newer version.
    public static List<Update> Merge(List<Update> catalog, List<Update> wu)
    {
        var all = new List<Update>(catalog);
        foreach (var w in wu)
        {
            Update w1 = w;
            if (!catalog.Any(c => c.ClassName.Equals(w1.ClassName, StringComparison.OrdinalIgnoreCase) && c.Date >= w1.Date
                && (Prefix(c.HardwareId, w1.HardwareId) || c.NewVersion == w1.NewVersion))) all.Add(w);
        }
        return all;
    }
    static bool Prefix(string a, string b)
    {
        if (a.Length == 0 || b.Length == 0) return false;
        return a.StartsWith(b, StringComparison.OrdinalIgnoreCase) || b.StartsWith(a, StringComparison.OrdinalIgnoreCase);
    }
}
