// New versions of App and Driver Manager itself, from its releases on GitHub.
// The administrator part finds and downloads the file on its own, from the one address below. The window can only ask it to look.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

class Release { public Version Version; public string Url, Hash; public long Size; }

static class SelfUpdate
{
    public const string Developer = "https://github.com/Islam-TAwfik", Project = Developer + "/app-and-driver-manager", Page = Project + "/releases/latest";
    const string Api = "https://api.github.com/repos/Islam-TAwfik/app-and-driver-manager/releases/latest", Asset = "AppDriverManager.exe";
    public static Version Short(Version v) { return new Version(v.Major, v.Minor, Math.Max(0, v.Build)); }
    public static Version Own { get { return Short(Assembly.GetExecutingAssembly().GetName().Version); } }

    // Null when the answer has no usable file: no exe, no SHA-256, or an address outside this project.
    public static Release Parse(string json)
    {
        try
        {
            var top = (Dictionary<string, object>)new JavaScriptSerializer { MaxJsonLength = 1 << 24 }.DeserializeObject(json);
            Version v; if (!Version.TryParse(((string)top["tag_name"]).TrimStart('v', 'V'), out v)) return null;
            foreach (Dictionary<string, object> a in (object[])top["assets"])
            {
                if ((string)a["name"] != Asset) continue;
                string url = (string)a["browser_download_url"], digest = a["digest"] as string ?? ""; long size = Convert.ToInt64(a["size"]);
                if (!url.StartsWith(Project + "/releases/download/", StringComparison.Ordinal) || !Regex.IsMatch(digest, "^sha256:[0-9a-f]{64}$") || size > 100 << 20) return null;
                return new Release { Version = Short(v), Url = url, Hash = digest.Substring(7), Size = size };
            }
        }
        catch (Exception) { }
        return null;
    }

    // The changing end keeps an older saved answer from hiding a version that has just come out.
    public static async Task<Release> Latest()
    {
        var r = Parse(await Catalog.Http.GetStringAsync(Api + "?t=" + DateTime.UtcNow.Ticks).ConfigureAwait(false));
        if (r == null) throw new HttpRequestException(L.T("إجابة غير متوقعة من GitHub", "Unexpected answer from GitHub"));
        return r;
    }

    public static async Task<byte[]> Download(Release r)
    {
        var bytes = await Catalog.Http.GetByteArrayAsync(r.Url).ConfigureAwait(false);
        using (var sha = SHA256.Create())
            if (bytes.LongLength != r.Size || string.Concat(sha.ComputeHash(bytes).Select(b => b.ToString("x2"))) != r.Hash) throw new InvalidOperationException(L.State(St.BadHash, -1));
        return bytes;
    }

    // As administrator. The answer for the window: OK, SAME or ERROR.
    public static string Apply()
    {
        try
        {
            var r = Latest().Result;
            if (r.Version <= Own) return "SAME";
            Setup.Put(Download(r).Result, Setup.Exe, r.Version); Setup.Register(r.Version);
            return "OK";
        }
        catch (Exception e) { return "ERROR\t" + e.GetBaseException().Message; }
    }
}
