// Downloads the chosen updates while others are being installed, and finds out how big they are.
// Program files are downloaded by the window, with normal rights, into the folder where winget looks before it downloads.
// winget checks the SHA-256 itself before it uses such a file. If anything here fails, winget downloads the file as usual.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

// Bytes and speed travel as "got|total|bytes per second".
class Meter
{
    readonly Stopwatch clock = Stopwatch.StartNew(); readonly Queue<KeyValuePair<long, long>> seen = new Queue<KeyValuePair<long, long>>(); long last = -1000;
    // Null when it is too soon for another report.
    public string At(long got, long total, bool now = false) { return At(got, total, clock.ElapsedMilliseconds, now); }
    public string At(long got, long total, long ms, bool now)
    {
        if (!now && ms - last < 400) return null;
        last = ms; seen.Enqueue(new KeyValuePair<long, long>(ms, got));
        while (seen.Count > 2 && ms - seen.Peek().Key > 3000) seen.Dequeue(); // the speed of the last three seconds
        var a = seen.Peek(); long speed = ms > a.Key ? (got - a.Value) * 1000 / (ms - a.Key) : 0;
        return got + "|" + total + "|" + speed;
    }
    public static int Percent(long got, long total) { return total > 0 ? (int)Math.Min(100, got * 100 / total) : -1; }
    public static long[] Read(string s)
    {
        var p = (s ?? "").Split('|'); long a, b, c;
        return p.Length == 3 && long.TryParse(p[0], out a) && long.TryParse(p[1], out b) && long.TryParse(p[2], out c) ? new[] { a, b, c } : null;
    }
}

class AppInfo { public string Url, Sha; public long Size; }

static class AppFiles
{
    static readonly HttpClient http = MakeClient(); static readonly SemaphoreSlim asks = new SemaphoreSlim(4);
    static readonly Dictionary<string, Task<AppInfo>> known = new Dictionary<string, Task<AppInfo>>();
    static HttpClient MakeClient()
    {
        var c = new HttpClient { Timeout = TimeSpan.FromSeconds(30) }; // for the answer to start, not for the whole file
        c.DefaultRequestHeaders.UserAgent.ParseAdd("AppDriverManager/" + SelfUpdate.Own);
        return c;
    }

    // Where the installer is and how big it is. Null when winget or the server does not say.
    public static Task<AppInfo> Info(Update u)
    {
        string key = u.Id + "|" + u.NewVersion;
        lock (known)
        {
            Task<AppInfo> t;
            if (known.TryGetValue(key, out t) && !(t.IsCompleted && t.Result == null)) return t;
            return known[key] = Task.Run(async delegate
            {
                await asks.WaitAsync();
                try { return await Ask(u); } catch (Exception) { return null; } finally { asks.Release(); }
            });
        }
    }

    static bool Plain(Update u) { return Regex.IsMatch(u.Id, @"^[\w.+-]+$") && Regex.IsMatch(u.Source, @"^[\w.-]+$") && Regex.IsMatch(u.NewVersion, @"^\w[\w.+\-() ]*$") && !u.NewVersion.Contains(".."); }

    static async Task<AppInfo> Ask(Update u)
    {
        if (!Plain(u)) return null;
        string o; Proc.Run(Winget.Exe, "show --id \"" + u.Id + "\" --version \"" + u.NewVersion + "\" --exact --source " + u.Source + " --accept-source-agreements --disable-interactivity", 30000, out o);
        var i = Parse(o); if (i == null) return null;
        foreach (var how in new[] { HttpMethod.Head, HttpMethod.Get }) // some servers refuse HEAD
            try
            {
                using (var a = await http.SendAsync(new HttpRequestMessage(how, i.Url), HttpCompletionOption.ResponseHeadersRead))
                    if (a.IsSuccessStatusCode && (a.Content.Headers.ContentLength ?? 0) > 0) { i.Size = a.Content.Headers.ContentLength.Value; break; }
            }
            catch (HttpRequestException) { } catch (TaskCanceledException) { }
        return i;
    }

    // An address with a SHA-256 on the next line, whatever language winget speaks.
    public static AppInfo Parse(string show)
    {
        var m = Regex.Match(show.Replace("\r", ""), @": (https?://\S+)\n[^\n]*: ([0-9a-fA-F]{64})(?:\n|$)");
        return m.Success ? new AppInfo { Url = m.Groups[1].Value, Sha = m.Groups[2].Value.ToLowerInvariant() } : null;
    }

    // winget looks for the file under its own name first, then under its hash.
    public static string Target(Update u, AppInfo i)
    {
        string name = Path.GetFileName(new Uri(i.Url).AbsolutePath);
        if (!Regex.IsMatch(name, @"^[\w.+-]+\.(exe|msi|msix|msixbundle|appx|appxbundle|zip)$", RegexOptions.IgnoreCase)) name = i.Sha;
        return Path.Combine(Path.GetTempPath(), "WinGet", u.Id + "." + u.NewVersion, name);
    }

    // Returns the finished file, or null when winget has to download it itself.
    public static string Download(Update u, AppInfo i, Action<int, string> progress, CancellationToken stop, out bool ours)
    {
        ours = false;
        string to = Target(u, i), part = to + ".part"; long size = i.Size;
        if (File.Exists(to)) { if (Hash(to) == i.Sha) return to; return null; }
        // Room for the file, for what it unpacks, and for Windows.
        if (new DriveInfo(Path.GetPathRoot(to)).AvailableFreeSpace < size * 3 + (2L << 30)) return null;
        Directory.CreateDirectory(Path.GetDirectoryName(to));
        try
        {
            var m = new Meter();
            Installer.Download(http, i.Url, part, delegate(long got, long total)
            {
                if (total <= 0) total = size;
                string s = m.At(got, total); if (s != null) progress(Meter.Percent(got, total), s);
            }, stop);
            if (Hash(part) != i.Sha) return null;
            File.Move(part, to); ours = true; return to;
        }
        finally { try { File.Delete(part); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
    }

    static string Hash(string file)
    {
        using (var sha = SHA256.Create()) using (var f = File.OpenRead(file)) return string.Concat(sha.ComputeHash(f).Select(b => b.ToString("x2")));
    }
}

// Three downloads at a time, in the order of the list.
class Ahead
{
    readonly CancellationTokenSource stop = new CancellationTokenSource(); readonly Dictionary<int, string> files = new Dictionary<int, string>(); readonly Task[] tasks;

    // show(index, state, percent, detail) and ready(index, downloaded) come from other threads. ready comes once for every program.
    public Ahead(List<Update> jobs, bool dry, Action<int, string, int, string> show, Action<int, bool> ready)
    {
        var queue = new Queue<int>(Enumerable.Range(0, jobs.Count).Where(i => !jobs[i].IsDriver));
        // Somebody else's administrator account installs from its own folder, where these files would be of no use.
        bool useful = dry || WindowsIdentity.GetCurrent().Claims.Any(c => c.Value == "S-1-5-32-544");
        tasks = Enumerable.Range(0, 3).Select(n => Task.Run(delegate
        {
            while (!stop.IsCancellationRequested)
            {
                int i; lock (queue) { if (queue.Count == 0) return; i = queue.Dequeue(); }
                bool ok = false;
                try { ok = useful && (dry ? Pretend(jobs[i], delegate(int p, string s) { show(i, St.Downloading, p, s); }) : Get(i, jobs[i], show)); } catch (Exception) { }
                if (stop.IsCancellationRequested) return;
                try { show(i, ok ? St.Ready : St.Waiting, -1, ""); ready(i, ok); } catch (Exception) { return; } // the window or the pipe is gone
            }
        })).ToArray();
    }

    bool Get(int i, Update u, Action<int, string, int, string> show)
    {
        var info = AppFiles.Info(u).Result; bool ours; if (info == null) return false;
        string f = AppFiles.Download(u, info, delegate(int p, string s) { show(i, St.Downloading, p, s); }, stop.Token, out ours);
        if (ours) lock (files) files[i] = f;
        return f != null;
    }

    static bool Pretend(Update u, Action<int, string> show)
    {
        var m = new Meter();
        for (int k = 1; k <= 8; k++) { Thread.Sleep(90); show(k * 100 / 8, m.At(u.Size * k / 8, u.Size, k * 700, true)); }
        return true;
    }

    public void Cancel() { stop.Cancel(); }

    // Deletes what was downloaded here and not used. keep: the one being installed right now.
    public void Clean(Func<int, bool> keep)
    {
        stop.Cancel();
        try { Task.WaitAll(tasks, 3000); } catch (AggregateException) { }
        lock (files)
        {
            foreach (var f in files.Where(f => !keep(f.Key)))
                try { File.Delete(f.Value); string d = Path.GetDirectoryName(f.Value); if (!Directory.EnumerateFileSystemEntries(d).Any()) Directory.Delete(d); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            files.Clear();
        }
    }
}
