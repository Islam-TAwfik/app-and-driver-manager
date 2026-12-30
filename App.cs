// App and Driver Manager: finds newer drivers and programs for any Windows 11 PC and installs the ones you choose. Removes programs too (Remove.cs).
// One exe that is also its own setup (Setup.cs). It can run without installing too. Build: build.cmd
// Checks for developers:  AppDriverManager.exe --test out.txt          parser and matching tests
//                         AppDriverManager.exe --testclose out.txt     closes and reopens throwaway test programs
//                         AppDriverManager.exe --testwindow out.txt    opening and quitting while the window asks whether to close
//                         AppDriverManager.exe --testahead out.txt     sizes of the updates found, and a trial download
//                         AppDriverManager.exe --testremove out.txt    removes a throwaway test program and its leftovers
//                         AppDriverManager.exe --leftovers out.txt     what would be offered for every installed program, deletes nothing
//                         AppDriverManager.exe --scan out.txt          real scan, written as text, installs nothing
//                         AppDriverManager.exe --fetch out.txt         downloads and checks the drivers found, installs nothing
//                         AppDriverManager.exe --shot out.png [--lang ar] [--dark] [--tab apps] [--run]   picture with made-up data, or of setup with --setup
//                         AppDriverManager.exe --testupdate out.txt    downloads the latest release and puts it in a temporary folder
//                         AppDriverManager.exe --probe out.txt         what the administrator part sees, changes nothing
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;

[assembly: TargetFramework(".NETFramework,Version=v4.8")]
[assembly: AssemblyTitle("App and Driver Manager")]
[assembly: AssemblyProduct("App and Driver Manager")]
[assembly: AssemblyVersion("1.4.2.0")]

static class Native
{
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern int PrivateExtractIcons(string file, int index, int cx, int cy, IntPtr[] icons, int[] ids, int count, int flags);
    [DllImport("user32.dll")] static extern bool DestroyIcon(IntPtr h);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool GetNamedPipeServerProcessId(IntPtr pipe, out uint id);
    // Whether the program that made this pipe is this same exe.
    public static bool ServerIsUs(NamedPipeClientStream pipe)
    {
        uint id;
        if (!GetNamedPipeServerProcessId(pipe.SafePipeHandle.DangerousGetHandle(), out id)) return false;
        using (var p = Process.GetProcessById((int)id)) return string.Equals(p.MainModule.FileName, Setup.Self, StringComparison.OrdinalIgnoreCase);
    }
    [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr h, int attr, ref int value, int size);
    [DllImport("kernel32.dll")] static extern bool IsWow64Process2(IntPtr process, out ushort proc, out ushort machine);
    [DllImport("kernel32.dll")] static extern IntPtr GetCurrentProcess();

    public static bool IsArm64()
    {
        ushort p, m;
        try { return IsWow64Process2(GetCurrentProcess(), out p, out m) && m == 0xAA64; } catch (EntryPointNotFoundException) { return false; }
    }
    public static bool IsAdmin() { using (var id = WindowsIdentity.GetCurrent()) return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator); }
    public static void Frame(Window w, bool dark)
    {
        var h = new WindowInteropHelper(w).Handle;
        int d = dark ? 1 : 0, round = 2;
        DwmSetWindowAttribute(h, 20, ref d, 4); DwmSetWindowAttribute(h, 33, ref round, 4);
    }
    public static ImageSource Icon(string file, int index)
    {
        var h = new IntPtr[1];
        if (PrivateExtractIcons(file, index, 48, 48, h, new int[1], 1, 0) < 1 || h[0] == IntPtr.Zero) return null;
        try { var s = Imaging.CreateBitmapSourceFromHIcon(h[0], Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions()); s.Freeze(); return s; }
        finally { DestroyIcon(h[0]); }
    }
}

static class L
{
    public static bool Ar;
    public static string T(string ar, string en) { return Ar ? ar : en; }
    public static string Updates(int n)
    {
        if (!Ar) return n == 1 ? "1 update" : n + " updates";
        return n == 1 ? "تحديث واحد" : n == 2 ? "تحديثان" : n % 100 >= 3 && n % 100 <= 10 ? n + " تحديثات" : n + " تحديث";
    }
    public static string Size(long b)
    {
        if (b >= 1L << 30) return (b / (double)(1L << 30)).ToString("0.0", CultureInfo.InvariantCulture) + T(" جيجابايت", " GB");
        if (b >= 1L << 20) return (b / (double)(1L << 20)).ToString(b < 10L << 20 ? "0.#" : "0", CultureInfo.InvariantCulture) + T(" ميجابايت", " MB");
        return Math.Max(1, b / 1024) + T(" كيلوبايت", " KB");
    }
    // "12.4 of 80 MB  ·  5.2 MB/s"
    public static string Traffic(string detail)
    {
        var b = Meter.Read(detail); if (b == null) return "";
        return " " + Size(b[0]) + (b[1] > 0 ? T(" من ", " of ") + Size(b[1]) : "") + (b[2] > 0 ? "  ·  " + Size(b[2]) + T("/ث", "/s") : "");
    }
    public static string State(string s, int pct, string detail = "")
    {
        switch (s)
        {
            case St.Waiting: return T("في الانتظار", "Waiting");
            case St.Downloading: return T("جاري التنزيل", "Downloading") + Traffic(detail);
            case St.Ready: return T("تم التنزيل، في انتظار دوره", "Downloaded, waiting for its turn");
            case St.SetupFailed: return T("فشل مثبّت البرنامج نفسه (رمز ", "Its own installer failed (code ") + detail + ")";
            case St.Removing: return T("جاري إزالة القديم", "Removing the old version");
            case St.OtherKind: return T("النسخة الموجودة لا تقبل هذا التحديث. اضغط «إعادة تثبيت»", "The installed copy cannot take this update. Press \"Reinstall\"");
            case St.OldStays: return T("لم تُزَل النسخة القديمة بالكامل، فلم تُثبَّت الجديدة. أعد تشغيل الجهاز ثم حاول مرة أخرى", "The old version was not fully removed, so the new one was not installed. Restart the PC, then try again");
            case St.NoCopy: return T("أُزيل القديم ولم يُثبَّت الجديد. اضغط «إعادة تثبيت» للمحاولة مرة أخرى", "The old version is gone and the new one did not install. Press \"Reinstall\" to try again");
            case St.Installing: return T("جاري التثبيت", "Installing");
            case St.Preparing: return T("جاري التنزيل ثم التثبيت", "Downloading, then installing");
            case St.AsUser: return T("يُحدَّث بعد انتهاء الباقي", "Will be updated after the others");
            case St.Done: return T("تم التحديث", "Updated");
            case St.DoneRestart: return T("تم التحديث، ويكتمل بعد إعادة التشغيل", "Updated. Finishes after a restart");
            case St.InUse: return T("البرنامج مفتوح. أغلقه، أو فعّل «إغلاق البرامج المفتوحة» ثم حاول مرة أخرى", "The program is open. Close it, or tick \"Close open programs\", then try again");
            case St.Closing: return T("جاري إغلاق البرنامج", "Closing the program");
            case St.WontClose: return T("البرنامج لم يُغلق، وربما فيه عمل غير محفوظ. أغلقه بنفسك ثم حاول مرة أخرى", "The program did not close, maybe because of unsaved work. Close it yourself, then try again");
            case St.OtherInstaller: return T("الشركة غيّرت طريقة التثبيت في الإصدار الجديد. اضغط «تثبيت الجديدة» لتشغيل مثبّتها فوق الحالية", "The maker changed the installer in this version. Press \"Install new\" to run it over the current one");
            case St.DoneOldLeft: return T("تم تثبيت الإصدار الجديد، وما زال القديم موجودًا. أزله من تبويب «إزالة البرامج»", "The new version is installed, but the old one is still there. Remove it in the Uninstall tab");
            case St.Kept: return T("أبقى ويندوز التعريف الحالي لأنه أنسب لجهازك", "Windows kept the current driver because it suits this device better");
            case St.Mismatch: return T("الملف لا يخص هذا الجهاز، فلم يُثبَّت", "The package is not for this device, so it was not installed");
            case St.BadHash: return T("الملف المُنزَّل لا يطابق الأصل، فلم يُثبَّت", "The download does not match the original, so it was not installed");
            case St.NoFile: return T("لا يوجد ملف تنزيل لهذا التعريف حاليًا", "There is no download for this driver right now");
            case St.NotApplicable: return T("التحديث لم يعد متاحًا لهذا الجهاز", "This update no longer applies to this PC");
            case St.NeedsRestart: return T("أعد تشغيل الجهاز ثم حاول مرة أخرى", "Restart the PC, then try again");
            case St.Busy: return T("يوجد تثبيت آخر يعمل الآن. حاول بعد انتهائه", "Another installation is running. Try again when it finishes");
            case St.UserCancelled: return T("أُلغي التثبيت", "The installation was cancelled");
            case St.Unsupported: return T("هذا البرنامج لا يدعم التحديث التلقائي", "This program does not support automatic updating");
            case St.Stopped: return T("لم يبدأ", "Not started");
            case St.Timeout: return T("استغرق وقتًا طويلًا فتوقف", "Took too long and was stopped");
            case St.Network: return T("تعذّر التنزيل. تحقق من الإنترنت ثم حاول مرة أخرى", "Could not download. Check the internet connection and try again");
            default: return T("لم يكتمل التحديث", "The update did not finish");
        }
    }
}

class Cmd : ICommand
{
    readonly Action run;
    public Cmd(Action a) { run = a; }
    public bool CanExecute(object p) { return true; }
    public void Execute(object p) { run(); }
    public event EventHandler CanExecuteChanged { add { } remove { } }
}

class Row : INotifyPropertyChanged
{
    public readonly Update U;
    readonly MainUi ui;
    public string State, Detail = ""; public int Pct = -1;
    bool selected;
    // A broken storage driver can stop Windows from starting, so "Select all" leaves those out.
    public bool Storage { get { return U.IsDriver && (U.ClassName.Equals("SCSIAdapter", StringComparison.OrdinalIgnoreCase) || U.ClassName.Equals("HDC", StringComparison.OrdinalIgnoreCase)); } }
    // Keeps Latin text in its own order inside an Arabic line.
    public static string Ltr(string s) { return L.Ar ? "\u200E" + s + "\u200E" : s; }
    public Row(Update u, MainUi owner) { U = u; ui = owner; Ignore = new Cmd(delegate { if (Fresh) { if (ui.AskFresh(this)) { U.Fresh = true; ui.Update(false, this); } } else if (Over) { U.Over = true; ui.Update(false, this); } else ui.ToggleIgnore(this); }); }

    public event PropertyChangedEventHandler PropertyChanged;
    public void Refresh() { if (PropertyChanged != null) PropertyChanged(this, new PropertyChangedEventArgs(null)); }
    public void Set(string state, int pct, string detail) { State = state; Pct = pct; Detail = detail; Refresh(); }

    public bool Ignored { get { return ui.Ignored.Contains(U.Key); } }
    public bool Selected { get { return selected; } set { selected = value; ui.SelectionChanged(); } }
    public void Check(bool v) { selected = v; Refresh(); }
    public bool CanSelect { get { return !ui.Running && !St.IsOk(State ?? ""); } }
    public bool Active { get { return selected && !Ignored && !St.IsOk(State ?? ""); } }
    public Visibility CheckVisibility { get { return Ignored || St.IsOk(State ?? "") ? Visibility.Hidden : Visibility.Visible; } }
    public string Name { get { return U.Name; } }
    public string Old { get { return U.OldVersion.Length > 0 ? U.OldVersion : U.IsDriver && U.Kind == "catalog" ? L.T("بدون تعريف", "No driver") : L.T("الحالي", "Current"); } }
    public string New { get { return U.NewVersion.Length > 0 ? U.NewVersion : U.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture); } }
    public string Status
    {
        get
        {
            if (State != null) return L.State(State, Pct, Detail) + (State != St.SetupFailed ? "" : Fresh ? L.T(". اضغط «إعادة تثبيت»", ". Press \"Reinstall\"") : L.T(". أعد تشغيل الجهاز وحاول مرة أخرى", ". Restart the PC and try again")) + (State == St.Waiting && U.Size > 0 ? "  ·  " + L.Size(U.Size) : "") + (State == St.Failed && Detail.Length > 0 ? ": " + Ltr(Detail) : "");
            if (!U.IsDriver) return Ltr(U.Id) + (U.Size > 0 ? (L.Ar ? "\u200F  ·  \u200F" : "  ·  ") + L.Size(U.Size) : "");
            var parts = new List<string>();
            if (U.Vendor.Length > 0) parts.Add(Ltr(U.Vendor));
            if (U.Date.Year > 2000) parts.Add(U.Date.ToString(L.Ar ? "dd/MM/yyyy" : "yyyy-MM-dd", CultureInfo.InvariantCulture));
            if (U.Size > 0) parts.Add(L.Size(U.Size));
            if (Storage) parts.Add(L.T("تعريف التخزين، حدّده بنفسك إن احتجت إليه", "Storage driver, select it only if you need it"));
            return string.Join(L.Ar ? "\u200F  ·  \u200F" : "  ·  ", parts);
        }
    }
    public Brush StatusBrush
    {
        get { return ui.Brush(State == null || !St.IsFinal(State) || State == St.Stopped || State == St.Kept ? "Muted" : St.IsOk(State) ? "Accent" : "Warn"); }
    }
    public double Percent { get { return Math.Max(0, Pct); } }
    public Visibility BarVisibility { get { return State == St.Downloading && Pct >= 0 ? Visibility.Visible : Visibility.Collapsed; } }
    public ICommand Ignore { get; private set; }
    // After winget refused because the installer changed, the row's button offers to run it anyway.
    bool Over { get { return State == St.OtherInstaller; } }
    // Runtimes are left out: other programs stop working while they are gone.
    bool Fresh { get { return !U.IsDriver && !new Program { Name = U.Name }.Shared && (State == St.SetupFailed || State == St.OtherKind || State == St.OldStays || State == St.NoCopy); } }
    public string IgnoreText { get { return Fresh ? L.T("إعادة تثبيت", "Reinstall") : Over ? L.T("تثبيت الجديدة", "Install new") : Ignored ? L.T("إلغاء التجاهل", "Stop ignoring") : L.T("تجاهل", "Ignore"); } }
    public Visibility IgnoreVisibility { get { return ui.Running || State != null && !Over && !Fresh ? Visibility.Hidden : Visibility.Visible; } }
    public ImageSource Icon { get { return U.IsDriver ? null : AppIcons.Get(U.Name); } }
    public FontFamily GlyphFont { get { return U.IsDriver ? new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets") : new FontFamily("Segoe UI Variable Display, Segoe UI"); } }
    public string Glyph
    {
        get
        {
            if (!U.IsDriver) return Icon != null ? "" : U.Name.Substring(0, 1).ToUpperInvariant();
            switch (U.ClassName.ToLowerInvariant())
            {
                case "net": return Regex.IsMatch(U.Name, "wi-?fi|wireless|802", RegexOptions.IgnoreCase) ? "\uE701" : "\uE839";
                case "display": case "monitor": return "\uE7F4";
                case "media": case "audioprocessingobject": return "\uE767";
                case "bluetooth": return "\uE702";
                case "biometric": return "\uE928";
                case "camera": case "image": return "\uE722";
                case "mouse": return "\uE962";
                case "keyboard": return "\uE765";
                case "usb": return "\uE88E";
                case "printer": return "\uE749";
                default: return "\uE950";
            }
        }
    }
}

// One installed program in the Remove tab.
class ProgramRow : INotifyPropertyChanged
{
    public readonly Program P; readonly MainUi ui;
    public string Note; // what happened to it
    public bool Bad;
    public ProgramRow(Program p, MainUi owner) { P = p; ui = owner; Remove = new Cmd(delegate { ui.RemoveProgram(this); }); }
    public event PropertyChangedEventHandler PropertyChanged;
    public void Refresh() { if (PropertyChanged != null) PropertyChanged(this, new PropertyChangedEventArgs(null)); }
    public string Name { get { return P.Name; } }
    public string Status
    {
        get
        {
            if (Note != null) return Note;
            var parts = new List<string>();
            if (P.Publisher.Length > 0) parts.Add(Row.Ltr(P.Publisher));
            if (P.Version.Length > 0) parts.Add(Row.Ltr(P.Version));
            if (P.Shared) parts.Add(L.T("قد تحتاجه برامج أخرى", "Other programs may need it"));
            return string.Join(L.Ar ? "\u200F  ·  \u200F" : "  ·  ", parts);
        }
    }
    public Brush StatusBrush { get { return ui.Brush(Bad ? "Warn" : "Muted"); } }
    public string Size { get { return P.Size > 0 ? L.Size(P.Size) : ""; } }
    public string Date { get { return P.Date.Year > 1990 ? P.Date.ToString(L.Ar ? "dd/MM/yyyy" : "yyyy-MM-dd", CultureInfo.InvariantCulture) : ""; } }
    public ImageSource Icon { get { return AppIcons.Get(P.Name); } }
    public string Glyph { get { return Icon != null ? "" : P.Name.Substring(0, 1).ToUpperInvariant(); } }
    public ICommand Remove { get; private set; }
    public string RemoveText { get { return L.T("إزالة", "Remove"); } }
    public bool CanRemove { get { return !ui.Running && !ui.Removing && !ui.UpdatingSelf; } }
}

// Program icons come from the same registry list that Settings > Apps uses.
static class AppIcons
{
    static Dictionary<string, string> paths;
    static readonly Dictionary<string, ImageSource> cache = new Dictionary<string, ImageSource>();
    public static ImageSource Get(string name)
    {
        ImageSource img;
        if (cache.TryGetValue(name, out img)) return img;
        if (paths == null) Load();
        string p;
        if (paths.TryGetValue(name, out p))
        {
            var m = Regex.Match(p, @"^""?(.+?)""?(?:,\s*(-?\d+))?$");
            try { img = Native.Icon(Environment.ExpandEnvironmentVariables(m.Groups[1].Value), m.Groups[2].Success ? int.Parse(m.Groups[2].Value) : 0); } catch (Exception) { }
        }
        return cache[name] = img;
    }
    static void Load()
    {
        paths = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var hive in new[] { RegistryHive.LocalMachine, RegistryHive.CurrentUser })
            foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
                using (var root = RegistryKey.OpenBaseKey(hive, view))
                using (var k = root.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall"))
                    if (k != null) foreach (string s in k.GetSubKeyNames())
                            using (var a = k.OpenSubKey(s))
                            {
                                string n = a == null ? null : a.GetValue("DisplayName") as string, i = a == null ? null : a.GetValue("DisplayIcon") as string;
                                if (!string.IsNullOrEmpty(n) && !string.IsNullOrEmpty(i)) paths[n.Trim()] = i;
                            }
    }
}

partial class MainUi
{
    public readonly Window W;
    public bool Running, Removing;
    public bool UpdatingSelf { get { return selfBusy; } }
    List<ProgramRow> programs; bool programsLoading; string removeNote;
    bool RemoveTab { get { return Get<RadioButton>("TabRemove").IsChecked == true; } }
    public readonly HashSet<string> Ignored = new HashSet<string>();
    readonly bool demo;
    public static readonly string SettingsFile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "App and Driver Manager", "settings.txt");
    List<Row> rows = new List<Row>();
    bool scanning, scanned, dark, finished, noWinget, driversFailed, throttled, waiting, appsFailed, stopping, updatingAll; volatile bool closeOpen;
    int unchecked_, drvDone, drvTotal, jobTotal, jobDone; bool drvReady, appsReady;
    readonly List<string> reopen = new List<string>();
    string notice; DateTime scanTime; StreamWriter pipeOut;

    T Get<T>(string name) where T : class { return (T)W.FindName(name); }
    public Brush Brush(string key) { return (Brush)W.Resources[key]; }

    public MainUi(bool demoMode, bool? forceDark)
    {
        demo = demoMode;
        dark = forceDark ?? SystemDark(); W = LoadWindow(dark);
        if (!demo) LoadSettings();
        MakeOptions();
        SystemEvents.UserPreferenceChanged += delegate { W.Dispatcher.BeginInvoke(new Action(delegate { if (forceDark == null && SystemDark() != dark) { dark = !dark; Theme(W, dark); Native.Frame(W, dark); Refresh(); } })); };
        W.StateChanged += delegate
        {
            bool m = W.WindowState == WindowState.Maximized;
            Get<Grid>("Root").Margin = new Thickness(m ? 7 : 0); Get<Button>("Max").Content = m ? "\uE923" : "\uE922";
        };
        W.Closing += OnClosing;
        Get<Button>("Close").Click += delegate { W.Close(); };
        Get<Button>("Min").Click += delegate { W.WindowState = WindowState.Minimized; };
        Get<Button>("Max").Click += delegate { W.WindowState = W.WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized; };
        Get<Button>("Lang").Visibility = Visibility.Collapsed; // only setup shows it, here it is in the options
        Get<Button>("Scan").Click += delegate { if (RemoveTab) LoadPrograms(); else { var t = Scan(); } };
        Get<Button>("Go").Click += delegate { if (Running) Stop(); else Update(); };
        Get<Button>("EmptyButton").Click += delegate { try { Process.Start("ms-windows-store://pdp/?ProductId=9NBLGGH4NNS1"); } catch (Win32Exception) { } };
        foreach (string t in new[] { "TabDrivers", "TabApps", "TabRemove", "TabIgnored", "TabOptions" }) Get<RadioButton>(t).Checked += delegate { ShowList(); };
        var co = Get<CheckBox>("CloseOpen"); co.IsChecked = closeOpen;
        RoutedEventHandler coSet = delegate { closeOpen = co.IsChecked == true; SaveSettings(); };
        co.Checked += coSet; co.Unchecked += coSet;
        Get<TextBox>("Find").TextChanged += delegate { ShowList(); };
        var all = Get<CheckBox>("All");
        all.Click += delegate { bool v = all.IsChecked == true; updatingAll = true; foreach (var r in Visible()) if (r.CanSelect && (!v || !r.Storage)) r.Check(v); updatingAll = false; SelectionChanged(); };
        Get<RadioButton>("TabDrivers").IsChecked = true;
        Refresh();
    }

    // Window.xaml with its icon, colours and frame. Setup uses the same one.
    public static Window LoadWindow(bool dark)
    {
        Window w;
        using (var s = new StreamReader(Assembly.GetExecutingAssembly().GetManifestResourceStream("Window.xaml"))) w = (Window)XamlReader.Parse(s.ReadToEnd());
        using (var s = Assembly.GetExecutingAssembly().GetManifestResourceStream("app.ico"))
        {
            var dec = new IconBitmapDecoder(s, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
            w.Icon = dec.Frames.OrderByDescending(f => f.PixelWidth).First(); ((Image)w.FindName("Logo")).Source = w.Icon;
        }
        Theme(w, dark);
        w.SourceInitialized += delegate { Native.Frame(w, dark); };
        return w;
    }

    static string[] SettingLines() { try { return File.Exists(SettingsFile) ? File.ReadAllLines(SettingsFile) : new string[0]; } catch (Exception) { return new string[0]; } }
    public static void LoadLanguage()
    {
        string l = SettingLines().FirstOrDefault(x => x.StartsWith("lang="));
        L.Ar = l == null ? CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "ar" : l == "lang=ar";
    }
    public static void SaveLanguage()
    {
        try
        {
            var rest = SettingLines().Where(x => !x.StartsWith("lang=")).ToList();
            Directory.CreateDirectory(Path.GetDirectoryName(SettingsFile));
            File.WriteAllLines(SettingsFile, new[] { "lang=" + (L.Ar ? "ar" : "en") }.Concat(rest));
        }
        catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    public static bool SystemDark()
    {
        return Convert.ToInt32(Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "AppsUseLightTheme", 1) ?? 1) == 0;
    }

    static void Theme(Window w, bool d)
    {
        var c = d ? "Bg=#16191A Foot=#1C2021 Raised=#262B2D Hover=#212627 Line=#30373A Fg=#EEF2F1 Muted=#9DA9A8 Accent=#4CC9A4 AccentHover=#68D6B6 OnAccent=#06231A Warn=#F0B35A"
                  : "Bg=#FBFCFC Foot=#F3F6F5 Raised=#E9EEEC Hover=#EFF3F2 Line=#DAE1DF Fg=#16201D Muted=#5A6965 Accent=#0B7358 AccentHover=#095F49 OnAccent=#FFFFFF Warn=#A34A00";
        foreach (string p in c.Split(' ')) { var b = new SolidColorBrush((Color)ColorConverter.ConvertFromString(p.Split('=')[1])); b.Freeze(); w.Resources[p.Split('=')[0]] = b; }
    }

    void LoadSettings()
    {
        try
        {
            if (!File.Exists(SettingsFile)) return;
            foreach (string l in File.ReadAllLines(SettingsFile))
                if (l.StartsWith("lang=")) L.Ar = l == "lang=ar"; else if (l == "close=1") closeOpen = true; else if (l == "selfupdate=0") autoSelf = false; else if (l.StartsWith("ignore=")) Ignored.Add(l.Substring(7));
        }
        catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
    void SaveSettings()
    {
        if (demo) return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(SettingsFile));
            File.WriteAllLines(SettingsFile, new[] { "lang=" + (L.Ar ? "ar" : "en"), "close=" + (closeOpen ? "1" : "0"), "selfupdate=" + (autoSelf ? "1" : "0") }.Concat(Ignored.Select(i => "ignore=" + i)));
        }
        catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    public void ToggleIgnore(Row r)
    {
        if (!Ignored.Remove(r.U.Key)) Ignored.Add(r.U.Key);
        SaveSettings(); Refresh();
    }
    public void SelectionChanged() { if (!updatingAll) Texts(); }

    IEnumerable<Row> Visible()
    {
        if (Get<RadioButton>("TabIgnored").IsChecked == true) return rows.Where(r => r.Ignored);
        bool d = Get<RadioButton>("TabDrivers").IsChecked == true;
        return rows.Where(r => !r.Ignored && r.U.IsDriver == d);
    }
    void ShowList()
    {
        var list = Get<ListBox>("List");
        list.ItemTemplate = (DataTemplate)W.FindResource(RemoveTab ? "ProgramRow" : "Row");
        if (OptionsTab) list.ItemsSource = null;
        else if (RemoveTab)
        {
            if (programs == null && !programsLoading) LoadPrograms();
            string find = Get<TextBox>("Find").Text.Trim();
            list.ItemsSource = (programs ?? new List<ProgramRow>()).Where(p => p.Name.IndexOf(find, StringComparison.CurrentCultureIgnoreCase) >= 0 || p.P.Publisher.IndexOf(find, StringComparison.CurrentCultureIgnoreCase) >= 0).ToList();
        }
        else list.ItemsSource = Visible().ToList();
        Texts();
    }
    void Refresh() { foreach (var r in rows) r.Refresh(); if (programs != null) foreach (var p in programs) p.Refresh(); ShowList(); }

    async void LoadPrograms()
    {
        if (demo || programsLoading) return;
        programsLoading = true; Texts();
        try { var l = await Task.Run(() => Programs.List()); programs = l.Select(p => new ProgramRow(p, this)).ToList(); }
        catch (Exception e) { removeNote = e.Message; programs = new List<ProgramRow>(); }
        programsLoading = false; ShowList();
    }
    public void FillPrograms(List<Program> l) { programs = l.Select(p => new ProgramRow(p, this)).ToList(); ShowList(); }

    MessageBoxOptions Rtl { get { return L.Ar ? MessageBoxOptions.RtlReading | MessageBoxOptions.RightAlign : MessageBoxOptions.None; } }

    public bool AskFresh(Row r)
    {
        return MessageBox.Show(W, r.Name + "\n\n" + L.T("سيُنزَّل الإصدار الجديد أولًا، ثم تُزال كل النسخ المثبتة من هذا البرنامج ويُثبَّت الجديد. قد تُحذف إعداداته. إذا فشل تثبيت الجديد فلن يبقى البرنامج على الجهاز. هل تريد المتابعة؟",
            "The new version is downloaded first. Then every installed copy of this program is removed and the new one is installed. Its settings may be lost. If the new version does not install, the program will be gone from this PC. Continue?"),
            W.Title, MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No, Rtl) == MessageBoxResult.Yes;
    }

    public async void RemoveProgram(ProgramRow row)
    {
        var p = row.P;
        string shared = p.Shared ? L.T("\n\nانتبه: قد تتوقف برامج أخرى عن العمل بدونه.", "\n\nBe careful: other programs may stop working without it.") : "";
        if (MessageBox.Show(W, L.T("هل تريد إزالة هذا البرنامج؟\n\n", "Remove this program?\n\n") + p.Name + shared, W.Title, MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No, Rtl) != MessageBoxResult.Yes) return;
        Removing = true; removeNote = null; row.Bad = false; row.Note = L.T("جاري الإزالة. أكمل الخطوات في نافذة البرنامج إن ظهرت.", "Removing. If the program shows its own window, finish the steps there."); Refresh();
        string bad = null; bool gone = false;
        try
        {
            var others = await Task.Run(() => Programs.List().Where(o => o.KeyPath != p.KeyPath || o.View != p.View).ToList());
            var folders = Leftovers.OwnFolders(p, others);
            bool broken = Programs.Uninstaller(p) == null;
            if (!broken)
            {
                string res = await Task.Run(delegate
                {
                    if (p.Machine) return AskWorker(new[] { Wire.Join("UNINSTALL", p.KeyName, p.View == RegistryView.Registry32 ? "32" : "64") }, 1).FirstOrDefault() ?? "LEFT";
                    return Programs.Uninstall(p) ? "GONE" : "LEFT";
                });
                gone = res == "GONE";
                if (res.StartsWith("ERROR")) bad = res.Substring(6);
            }
            bool force = false;
            if (!gone && bad == null)
                force = MessageBox.Show(W, (broken ? L.T("ملف إزالة هذا البرنامج غير موجود.", "This program's own uninstaller is missing.") : L.T("البرنامج ما زال مثبتًا. ربما أُلغيت الإزالة، أو لم تكتمل.", "The program is still installed. The removal was cancelled, or did not finish."))
                    + L.T("\n\nهل تريد البحث عن ملفاته وحذفها مباشرة؟ ستراجع القائمة قبل الحذف.", "\n\nLook for its files and delete them directly? You review the list before anything is deleted."), W.Title, MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No, Rtl) == MessageBoxResult.Yes;
            if (gone || force)
            {
                row.Note = L.T("جاري البحث عن البواقي", "Looking for leftovers"); row.Refresh();
                var found = await Task.Run(() => Leftovers.Find(p, folders));
                int deleted = 0, failed = 0;
                var chosen = found.Count == 0 ? new List<Leftover>() : ReviewLeftovers(p.Name, found, force);
                if (chosen.Count > 0)
                {
                    row.Note = L.T("جاري حذف البواقي", "Deleting leftovers"); row.Refresh();
                    deleted = await Task.Run(() => DeleteLeftovers(p, chosen)); failed = chosen.Count - deleted;
                }
                gone = gone || !await Task.Run(() => Programs.Exists(p));
                removeNote = (gone ? L.T("تمت إزالة ", "Removed ") + Row.Ltr(p.Name) + ". " : "")
                    + (found.Count == 0 ? L.T("لم تُترك أي بواقٍ.", "Nothing was left behind.") : L.T("بواقٍ حُذفت: ", "Leftovers deleted: ") + deleted + (failed > 0 ? L.T("، وتعذّر حذف: ", ". Could not delete: ") + failed : "")
                    + (found.Count > chosen.Count ? L.T("، وأُبقي: ", ". Kept: ") + (found.Count - chosen.Count) : ""));
                if (!gone) bad = L.T("لم تكتمل الإزالة", "The removal did not finish");
            }
            else if (bad == null) bad = L.T("لم تتم الإزالة", "Not removed");
        }
        catch (Win32Exception e) { bad = e.NativeErrorCode == 1223 ? L.T("لم تبدأ الإزالة لأن إذن ويندوز رُفض.", "Nothing was removed because the Windows permission was declined.") : e.Message; }
        catch (Exception e) { bad = e.Message; }
        Removing = false; row.Note = bad; row.Bad = bad != null;
        if (gone)
        {
            programs.Remove(row);
            rows.RemoveAll(r => !r.U.IsDriver && r.U.Name.Equals(p.Name, StringComparison.OrdinalIgnoreCase)); // no update for it any more
        }
        Refresh();
    }

    int DeleteLeftovers(Program p, List<Leftover> chosen)
    {
        string dir = Path.Combine(Path.GetDirectoryName(SettingsFile), "Backups", DateTime.Now.ToString("yyyy-MM-dd HH.mm.ss ", CultureInfo.InvariantCulture) + Regex.Replace(p.Name, @"[^\w .-]", "_"));
        var ready = Leftovers.Ordered(Leftovers.Backup(chosen, dir));
        var going = chosen.Where(l => l.Kind == "key").Select(l => l.Path).ToList();
        var others = Programs.List().Where(o => !going.Contains(o.KeyPath, StringComparer.OrdinalIgnoreCase)).ToList();
        int n = 0; var admin = ready.Where(l => l.NeedsAdmin).ToList();
        if (admin.Count > 0) n += AskWorker(admin.Select(l => l.Pack()).Concat(new[] { "DELETE" }), admin.Count).Count(a => a == "1");
        foreach (var l in ready.Where(l => !l.NeedsAdmin)) if (Leftovers.Delete(l, others)) n++;
        return n;
    }

    // Shows what was left behind and returns what the person wants deleted.
    List<Leftover> ReviewLeftovers(string name, List<Leftover> found, bool force)
    {
        var chosen = new List<Leftover>(); LeftoverWindow(name, found, force, chosen).ShowDialog(); return chosen;
    }
    public Window LeftoverWindow(string name, List<Leftover> found, bool force, List<Leftover> chosen)
    {
        var w = LoadWindow(dark); var body = Setup.Body(w, "Leftovers.xaml");
        w.Width = 700; w.Height = 560; w.MinWidth = 480; w.MinHeight = 360; w.WindowStartupLocation = WindowStartupLocation.CenterOwner;
        if (W.IsVisible) w.Owner = W;
        w.FlowDirection = W.FlowDirection; w.Language = W.Language; w.Title = ((TextBlock)w.FindName("AppName")).Text = W.Title; w.ShowInTaskbar = false;
        foreach (string b in new[] { "Max", "Min", "Lang" }) ((Button)w.FindName(b)).Visibility = Visibility.Collapsed;
        ((TextBlock)body.FindName("Title")).Text = force ? L.T("ملفات البرنامج", "The program's files") : L.T("بواقي البرنامج", "What was left behind");
        ((TextBlock)body.FindName("About")).Text = Row.Ltr(name) + "\n" + L.T("راجع القائمة، فقد تحتوي المجلدات على إعداداتك أو ملفاتك. المجلدات تذهب إلى سلة المحذوفات، ومفاتيح الريجستري تُحفظ نسخة منها قبل الحذف.",
            "Check the list: folders can hold your settings or files. Folders go to the Recycle Bin, and registry keys are saved to a file before they are deleted.");
        var items = (StackPanel)body.FindName("Items"); var boxes = new List<CheckBox>();
        var del = (Button)body.FindName("Delete"); var keep = (Button)body.FindName("Keep"); keep.Content = L.T("إبقاء الكل", "Keep everything");
        Action count = delegate { int n = boxes.Count(b => b.IsChecked == true); del.Content = L.T("حذف المحدد", "Delete selected") + " (" + n + ")"; del.IsEnabled = n > 0; };
        foreach (var l in found)
        {
            string kind = l.IsData ? L.T("مجلد إعدادات وبيانات", "Settings and data folder") : l.Kind == "folder" ? L.T("مجلد", "Folder") : l.Kind == "file" ? L.T("اختصار", "Shortcut") : l.Kind == "key" ? L.T("ريجستري", "Registry") : l.Kind == "value" ? L.T("تشغيل تلقائي", "Starts with Windows") : l.Kind == "service" ? L.T("خدمة", "Service") : L.T("مهمة مجدولة", "Scheduled task");
            var text = new StackPanel();
            text.Children.Add(new TextBlock { Text = l.Path + (l.Value.Length > 0 ? "\\" + l.Value : ""), FlowDirection = FlowDirection.LeftToRight, HorizontalAlignment = HorizontalAlignment.Left, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 570, ToolTip = l.Path, Foreground = (Brush)w.Resources["Fg"] });
            text.Children.Add(new TextBlock { Text = kind + (l.Size > 0 ? "  ·  " + L.Size(l.Size) : "") + (l.Sure ? "" : "  ·  " + L.T("قد يحتوي على ملفاتك، حدّده بنفسك", "May hold your own files, select it yourself")), FontSize = 12.5, Foreground = (Brush)w.Resources["Muted"], Margin = new Thickness(0, 2, 0, 0) });
            var c = new CheckBox { Content = text, IsChecked = l.Sure, Tag = l, Margin = new Thickness(0, 0, 0, 14), HorizontalAlignment = HorizontalAlignment.Left };
            c.Checked += delegate { count(); }; c.Unchecked += delegate { count(); };
            boxes.Add(c); items.Children.Add(c);
        }
        count();
        del.Click += delegate { chosen.AddRange(boxes.Where(b => b.IsChecked == true).Select(b => (Leftover)b.Tag)); w.Close(); };
        keep.Click += delegate { w.Close(); }; ((Button)w.FindName("Close")).Click += delegate { w.Close(); };
        return w;
    }

    // Starts the administrator part. The scheduled task does it without a Windows prompt when the program is installed.
    static Process StartWorker(string name, Task wait, bool dry, bool quiet = false)
    {
        if (!dry && Setup.StartTask(name) && wait.Wait(20000)) return null;
        if (quiet) throw new IOException(L.T("لم يبدأ جزء التثبيت", "The installer part did not start"));
        var psi = new ProcessStartInfo(Setup.Self, "--worker " + name + (dry ? " --dry" : "")) { UseShellExecute = true };
        if (!dry) psi.Verb = "runas";
        var p = Process.Start(psi);
        if (!wait.Wait(60000)) throw new IOException(L.T("لم يبدأ جزء التثبيت", "The installer part did not start"));
        return p;
    }

    // Sends lines to the administrator part and returns its answers.
    public static List<string> AskWorker(IEnumerable<string> lines, int answers, bool quiet = false)
    {
        string name = "AppDriverManager-" + Guid.NewGuid().ToString("N"); var got = new List<string>();
        using (var pipe = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous))
        using (StartWorker(name, pipe.WaitForConnectionAsync(), false, quiet))
        {
            var w = new StreamWriter(pipe, new UTF8Encoding(false)) { AutoFlush = true }; var r = new StreamReader(pipe, new UTF8Encoding(false));
            foreach (string l in lines) w.WriteLine(l);
            string line; while (got.Count < answers && (line = r.ReadLine()) != null) got.Add(line);
        }
        return got;
    }

    void Texts()
    {
        W.FlowDirection = L.Ar ? FlowDirection.RightToLeft : FlowDirection.LeftToRight;
        W.Language = XmlLanguage.GetLanguage(L.Ar ? "ar" : "en-US");
        W.Title = Get<TextBlock>("AppName").Text = L.T("مدير البرامج والتعريفات", "App and Driver Manager");
        int d = rows.Count(r => !r.Ignored && r.U.IsDriver), a = rows.Count(r => !r.Ignored && !r.U.IsDriver), ig = rows.Count(r => r.Ignored);
        int left = rows.Count(r => !r.Ignored && !St.IsOk(r.State ?? ""));
        Get<RadioButton>("TabDrivers").Content = L.T("التعريفات", "Drivers") + (drvReady ? "  " + d : "");
        Get<RadioButton>("TabApps").Content = L.T("البرامج", "Programs") + (appsReady ? "  " + a : "");
        Get<RadioButton>("TabRemove").Content = L.T("إزالة البرامج", "Uninstall") + (programs != null ? "  " + programs.Count : "");
        Get<RadioButton>("TabIgnored").Content = L.T("المتجاهَلة", "Ignored") + (ig > 0 ? "  " + ig : "");

        Get<RadioButton>("TabOptions").Content = L.T("الخيارات", "Options");
        OptionTexts();

        string head, sub;
        if (starting) { head = L.T("جاري البحث عن التحديثات", "Looking for updates"); sub = selfBusy && newer != null ? selfNote : ""; }
        else if (scanning)
        {
            head = L.T("جاري البحث عن التحديثات", "Looking for updates");
            string ds = drvReady ? L.T("اكتمل فحص التعريفات", "Drivers checked")
                : waiting ? L.T("وصل الفحص إلى حد البحث لدى مايكروسوفت، وسيكمل تلقائيًا خلال دقيقة", "Reached Microsoft's search limit. Continuing on its own within a minute")
                : drvTotal == 0 ? L.T("جاري قراءة أجهزة الكمبيوتر", "Reading this PC's devices")
                : drvDone < drvTotal ? L.T("التعريفات: ", "Drivers: ") + drvDone + L.T(" من ", " of ") + drvTotal
                : L.T("جاري سؤال Windows Update، وقد يستغرق دقيقة", "Asking Windows Update, which can take a minute");
            sub = ds + "  ·  " + (appsReady ? L.T("اكتمل فحص البرامج", "Programs checked") : L.T("جاري فحص البرامج", "Checking programs"));
        }
        else if (Running) { head = L.T("جاري التحديث", "Updating"); sub = L.T("يمكنك متابعة عملك. قد تُغلق البرامج التي يجري تحديثها.", "You can keep working. Programs being updated may close."); }
        else if (finished)
        {
            int ok = rows.Count(r => St.IsOk(r.State ?? "")), bad = rows.Count(r => r.State != null && St.IsFinal(r.State) && !St.IsOk(r.State));
            head = ok == 0 ? L.T("لم يكتمل أي تحديث", "No updates were installed") : L.T("اكتمل ", "") + L.Updates(ok) + L.T("", " installed");
            sub = (rows.Any(r => r.State == St.DoneRestart) ? L.T("بعض التحديثات تكتمل بعد إعادة تشغيل الكمبيوتر. ", "Some updates finish after the PC restarts. ") : "")
                + (bad > 0 ? L.T("لم يكتمل: ", "Not finished: ") + bad + L.T(". السبب مكتوب تحت كل اسم.", ". The reason is under each name.") : "");
        }
        else if (!scanned) { head = L.T("جاهز للفحص", "Ready to scan"); sub = ""; }
        else
        {
            head = left == 0 ? driversFailed || appsFailed || unchecked_ > 0 ? L.T("لم يكتمل الفحص", "The scan did not finish") : L.T("كل شيء محدّث", "Everything is up to date") : L.T("متاح ", "") + L.Updates(left) + L.T("", " available");
            sub = L.T("آخر فحص ", "Last scan ") + scanTime.ToString("HH:mm", CultureInfo.InvariantCulture)
                + (throttled ? L.T(". مايكروسوفت تحد من عدد مرات البحث. أعد الفحص بعد بضع دقائق لاستكمال الأجهزة الباقية: ", ". Microsoft limits how often a PC can search. Scan again in a few minutes to check the remaining devices: ") + unchecked_ : "")
                + (driversFailed && !throttled ? L.T(". تعذّر فحص التعريفات، تحقق من الإنترنت.", ". Drivers could not be checked. Check the internet connection.") : "")
                + (appsFailed && !noWinget ? L.T(". تعذّر فحص البرامج.", ". Programs could not be checked.") : "")
                + (unchecked_ > 0 && !driversFailed && !throttled ? L.T(". أجهزة تعذّر فحصها: ", ". Devices that could not be checked: ") + unchecked_ : "")
                + (newer != null ? L.T(". نسخة جديدة من هذا البرنامج متاحة في الخيارات.", ". A new version of this program is available in Options.") : "");
        }
        Get<TextBlock>("Headline").Text = head; Get<TextBlock>("Sub").Text = sub;
        var sb = Get<ProgressBar>("ScanBar");
        sb.Visibility = scanning ? Visibility.Visible : Visibility.Hidden;
        sb.Value = (drvTotal > 0 ? 70.0 * drvDone / drvTotal : 0) + (drvReady ? 20 : 0) + (appsReady ? 10 : 0);
        var sc = Get<Button>("Scan"); sc.Content = scanned || scanning ? L.T("إعادة الفحص", "Scan again") : L.T("فحص", "Scan"); sc.IsEnabled = !scanning && !Running && !starting && !selfBusy;
        Get<Button>("Restart").Content = L.T("إعادة تشغيل الكمبيوتر", "Restart the PC"); Get<Button>("Restart").Visibility = needRestart && !Running ? Visibility.Visible : Visibility.Collapsed;

        var vis = Visible().Where(r => r.CanSelect && !r.Ignored && !r.Storage).ToList();
        var all = Get<CheckBox>("All"); all.Content = L.T("تحديد الكل", "Select all");
        all.Visibility = vis.Count > 0 && !Running ? Visibility.Visible : Visibility.Hidden;
        int on = vis.Count(r => r.Selected); all.IsChecked = on == 0 ? false : on == vis.Count ? true : (bool?)null;

        bool ignoredTab = Get<RadioButton>("TabIgnored").IsChecked == true, appsTab = Get<RadioButton>("TabApps").IsChecked == true;
        bool ready = appsTab ? appsReady : drvReady;
        Get<StackPanel>("Empty").Visibility = Visible().Any() ? Visibility.Collapsed : Visibility.Visible;
        Get<Button>("EmptyButton").Visibility = appsTab && noWinget ? Visibility.Visible : Visibility.Collapsed;
        Get<Button>("EmptyButton").Content = L.T("فتح متجر مايكروسوفت", "Open Microsoft Store");
        Get<TextBlock>("EmptyText").Text = ignoredTab ? L.T("ما تتجاهله من تعريفات وبرامج يظهر هنا، ولن يُعرض ضمن التحديثات.", "Drivers and programs you ignore appear here and stay out of the updates.")
            : !ready ? ""
            : appsTab && noWinget ? L.T("تحديث البرامج يحتاج إلى مكوّن App Installer من مايكروسوفت، وهو غير موجود على هذا الجهاز. ثبّته من المتجر ثم أعد الفحص.", "Updating programs needs Microsoft's App Installer, which is missing on this PC. Install it from the Store, then scan again.")
            : appsTab ? appsFailed ? L.T("تعذّر فحص البرامج. أعد الفحص بعد قليل.", "Programs could not be checked. Scan again in a moment.") : L.T("كل البرامج التي يمكن فحصها محدّثة.", "All the programs that can be checked are up to date.")
            : throttled ? L.T("لم يكتمل فحص التعريفات. أعد الفحص بعد بضع دقائق.", "The driver check is not finished. Scan again in a few minutes.")
            : unchecked_ > 0 && !driversFailed ? L.T("تعذّر فحص بعض الأجهزة. أعد الفحص بعد قليل.", "Some devices could not be checked. Scan again in a moment.")
            : driversFailed ? L.T("تعذّر الوصول إلى مايكروسوفت. تحقق من الإنترنت ثم أعد الفحص.", "Could not reach Microsoft. Check the internet connection, then scan again.") : L.T("لا يوجد لدى مايكروسوفت تعريفات أحدث لأجهزتك.", "Microsoft has no newer drivers for your devices.");

        bool rem = RemoveTab, opt = OptionsTab;
        options.Visibility = opt ? Visibility.Visible : Visibility.Collapsed; Get<ListBox>("List").Visibility = opt ? Visibility.Collapsed : Visibility.Visible; sc.Visibility = opt ? Visibility.Collapsed : Visibility.Visible;
        if (opt)
        {
            all.Visibility = Visibility.Collapsed; Get<StackPanel>("Empty").Visibility = Visibility.Collapsed; sb.Visibility = Visibility.Hidden;
            if (!Running) { Get<TextBlock>("Headline").Text = L.T("الخيارات", "Options"); Get<TextBlock>("Sub").Text = ""; }
        }
        var find = Get<TextBox>("Find"); find.Visibility = rem ? Visibility.Visible : Visibility.Collapsed;
        Get<TextBlock>("FindHint").Visibility = rem && find.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        Get<TextBlock>("FindHint").Text = L.T("ابحث باسم البرنامج", "Find a program"); System.Windows.Automation.AutomationProperties.SetName(find, L.T("ابحث باسم البرنامج", "Find a program"));
        if (rem)
        {
            all.Visibility = Visibility.Collapsed;
            if (!Running && !scanning) { Get<TextBlock>("Headline").Text = Removing ? L.T("جاري إزالة البرنامج", "Removing the program") : L.T("إزالة البرامج", "Uninstall programs"); Get<TextBlock>("Sub").Text = L.T("يُزال البرنامج ثم تُعرض عليك بواقيه لتختار ما يُحذف منها.", "The program is removed, then you choose which leftovers to delete."); }
            sc.Content = L.T("تحديث القائمة", "Refresh list"); sc.IsEnabled = !Removing && !Running && !programsLoading && !selfBusy;
            bool any = Get<ListBox>("List").Items.Count > 0;
            Get<StackPanel>("Empty").Visibility = any ? Visibility.Collapsed : Visibility.Visible; Get<Button>("EmptyButton").Visibility = Visibility.Collapsed;
            Get<TextBlock>("EmptyText").Text = programs == null || programsLoading ? L.T("جاري قراءة البرامج المثبتة", "Reading the installed programs") : L.T("لا يوجد برنامج بهذا الاسم.", "No program with that name.");
        }
        Get<Border>("Foot").Visibility = !Running && (opt || rem && removeNote == null) ? Visibility.Collapsed : Visibility.Visible;

        var go = Get<Button>("Go"); go.Visibility = (rem || opt) && !Running ? Visibility.Collapsed : Visibility.Visible; var ft = Get<TextBlock>("FootText"); var fn = Get<TextBlock>("FootNote"); var fb = Get<ProgressBar>("FootBar");
        var cb = Get<CheckBox>("CloseOpen"); cb.Visibility = Running || rem || opt ? Visibility.Collapsed : Visibility.Visible;
        cb.Content = L.T("إغلاق البرامج المفتوحة عند الحاجة ثم إعادة فتحها", "Close open programs when needed, then reopen them");
        cb.ToolTip = L.T("لا يُغلق بالقوة برنامج نافذته تنتظر حفظ عملك. البرامج التي تعمل في الخلفية بلا نافذة تتوقف ولا يُعاد فتحها.", "A program whose window is waiting for you to save is never forced. Background programs without a window are stopped and not reopened.");
        fb.Visibility = Running ? Visibility.Visible : Visibility.Collapsed;
        if (Running)
        {
            fb.Value = jobTotal == 0 ? 0 : 100.0 * jobDone / jobTotal;
            ft.Text = L.T("اكتمل ", "Finished ") + jobDone + L.T(" من ", " of ") + jobTotal;
            fn.Text = stopping ? L.T("سيتوقف بعد انتهاء التحديث الحالي", "Stopping after the current update") : notice ?? "";
            go.Content = L.T("إيقاف", "Stop"); go.IsEnabled = !stopping;
        }
        else
        {
            if (rem) { ft.Text = removeNote ?? ""; fn.Text = ""; return; }
            var act = rows.Where(r => r.Active).ToList(); long size = act.Where(r => r.U.IsDriver && r.U.Size > 0).GroupBy(r => r.U.Size).Sum(g => g.Key) + act.Where(r => !r.U.IsDriver).Sum(r => r.U.Size); // one package can serve several devices
            int nd = act.Count(r => r.U.IsDriver);
            ft.Text = L.T("المحدد: ", "Selected: ") + act.Count + (act.Count > 0 ? "  ·  " + L.T("تعريفات ", "drivers ") + nd + "  ·  " + L.T("برامج ", "programs ") + (act.Count - nd) : "") + (size > 0 ? "  ·  " + L.T("حجم التنزيل ", "Download ") + L.Size(size) + (act.Any(r => r.U.Size == 0) ? "+" : "") : "");
            fn.Text = notice ?? L.T("بالتحديث أنت توافق على تراخيص البرامج المحددة. احفظ عملك أولًا.", "Updating accepts the licenses of the selected programs. Save your work first.");
            go.Content = L.T("تحديث المحدد", "Update selected"); go.IsEnabled = act.Count > 0 && !scanning && !Removing && !selfBusy && !starting;
        }
    }

    public async Task Scan()
    {
        if (scanning || Running || Removing || selfBusy) return;
        rows = new List<Row>(); scanning = true; finished = drvReady = appsReady = noWinget = driversFailed = throttled = appsFailed = false; notice = null; drvDone = drvTotal = unchecked_ = 0;
        Refresh();
        await Task.WhenAll(ScanDrivers(), ScanApps());
        scanning = false; scanned = true; scanTime = DateTime.Now;
        if (!Visible().Any() && Get<RadioButton>("TabDrivers").IsChecked == true && rows.Any(r => !r.Ignored)) Get<RadioButton>("TabApps").IsChecked = true;
        Refresh();
    }

    async Task ScanDrivers()
    {
        var wu = Task.Run(() => WindowsUpdate.Scan());
        var found = new List<Update>(); bool catalogOk = false;
        try
        {
            var res = await Catalog.Scan(delegate(int d, int t) { W.Dispatcher.BeginInvoke(new Action(delegate { drvDone = d; drvTotal = t; Texts(); })); });
            // Over Microsoft's limit: wait as it asks, then look up only the devices that are left.
            for (int i = 0; i < 4 && res.Throttled; i++)
            {
                waiting = true; Texts();
                await Task.Delay(60000);
                waiting = false;
                res = await Catalog.Scan(delegate { });
            }
            found = res.Updates; unchecked_ = res.Failed; throttled = res.Throttled; catalogOk = res.Checked == 0 || res.Failed < res.Checked;
            rows.AddRange(found.Select(u => new Row(u, this))); ShowList();
        }
        catch (Exception) { }
        try
        {
            var more = WindowsUpdate.Merge(found, await wu).Skip(found.Count).ToList();
            rows.AddRange(more.Select(u => new Row(u, this)));
        }
        catch (Exception) { driversFailed = !catalogOk; } // the catalog alone is enough
        drvReady = true; ShowList();
    }

    async Task ScanApps()
    {
        try
        {
            if (!await Task.Run(() => Winget.Available())) noWinget = appsFailed = true;
            else
            {
                var found = (await Task.Run(() => Winget.Scan())).Select(u => new Row(u, this)).ToList(); rows.AddRange(found);
                foreach (var r in found) AddSize(r);
            }
        }
        catch (Exception) { appsFailed = true; }
        appsReady = true; ShowList();
    }

    async void AddSize(Row r)
    {
        var i = await AppFiles.Info(r.U); if (i == null || i.Size == 0) return;
        r.U.Size = i.Size; r.Refresh(); Texts();
    }

    Ahead ahead; List<Row> running; // the rows of this run
    void Stop()
    {
        stopping = true; if (ahead != null) ahead.Cancel();
        try { var po = pipeOut; if (po != null) lock (po) po.WriteLine("STOP"); } catch (IOException) { }
        Texts();
    }

    public async void Update(bool dry = false, Row only = null)
    {
        // Network drivers go last, because installing them drops the connection for a moment.
        var jobs = rows.Where(r => only == null ? r.Active : r == only).OrderBy(r => !r.U.IsDriver ? 0 : r.U.ClassName.Equals("Net", StringComparison.OrdinalIgnoreCase) ? 2 : 1).ToList();
        if (jobs.Count == 0 || Removing || selfBusy) return;
        Running = true; stopping = false; finished = false; notice = null; jobTotal = jobs.Count; jobDone = 0;
        foreach (var r in jobs) r.Set(St.Waiting, -1, "");
        Refresh();
        try
        {
            await Task.Run(delegate { RunWorker(jobs, dry); });
            foreach (var r in jobs.Where(j => j.State == St.AsUser).ToList())
            {
                if (stopping) { r.Set(St.Stopped, -1, ""); continue; }
                r.Set(St.Installing, -1, "");
                Row r1 = r;
                Action<string, int, string> show = delegate(string s, int p, string d) { W.Dispatcher.Invoke(delegate { r1.Set(s, p, d); }); };
                var o = await Task.Run(delegate { return Installer.Install(r1.U, show); });
                if (o.State == St.InUse && closeOpen)
                {
                    r.Set(St.Closing, -1, "");
                    bool closed = await Task.Run(delegate { return CloseProgram(r1, dry); });
                    if (closed) { r.Set(St.Installing, -1, ""); o = await Task.Run(delegate { return Installer.Install(r1.U, show); }); }
                    else o = new Outcome(St.WontClose);
                }
                r.Set(o.State == St.AsUser ? St.Failed : o.State, -1, o.Detail); jobDone++; Texts();
            }
            finished = true;
        }
        catch (Win32Exception e)
        {
            if (e.NativeErrorCode != 1223) notice = e.Message; // 1223 = the person said No to the Windows prompt
            else notice = L.T("لم يبدأ التحديث لأن إذن ويندوز رُفض.", "Nothing was updated because the Windows permission was declined.");
            foreach (var r in jobs) r.Set(null, -1, "");
        }
        catch (Exception e)
        {
            foreach (var r in jobs.Where(j => !St.IsFinal(j.State))) r.Set(St.Failed, -1, e.Message);
            finished = true;
        }
        foreach (var r in jobs) r.U.Fresh = false; // asked for one time only
        if (ahead != null) { var a = ahead; ahead = null; await Task.Run(delegate { a.Clean(i => false); }); }
        var again = reopen.ToList(); reopen.Clear();
        if (again.Count > 0) await Task.Run(delegate { global::Running.Reopen(again); });
        if (jobs.Any(j => j.State == St.DoneRestart)) needRestart = true;
        Running = false; pipeOut = null; notice = finished ? null : notice;
        Refresh();
    }

    bool CloseProgram(Row r, bool dry) { if (dry) { Thread.Sleep(600); return true; } return global::Running.Close(global::Running.Folders(r.U), 15000, reopen); }

    void RunWorker(List<Row> jobs, bool dry)
    {
        string name = "AppDriverManager-" + Guid.NewGuid().ToString("N");
        using (var pipe = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous))
        {
            using (StartWorker(name, pipe.WaitForConnectionAsync(), dry))
            {
                var w = new StreamWriter(pipe, new UTF8Encoding(false)) { AutoFlush = true };
                var r = new StreamReader(pipe, new UTF8Encoding(false));
                for (int i = 0; i < jobs.Count; i++) w.WriteLine(Wire.Pack(i, jobs[i].U));
                w.WriteLine("GO"); pipeOut = w;
                running = jobs;
                ahead = new Ahead(jobs.Select(j => j.U).ToList(), dry, delegate(int i, string s, int p, string d) { W.Dispatcher.Invoke(delegate { if (!stopping && !St.IsFinal(jobs[i].State)) jobs[i].Set(s, p, d); }); },
                    delegate(int i, bool got) { jobs[i].U.Fetched = got; lock (w) w.WriteLine(Wire.Join("READY", i.ToString(), got ? "1" : "0")); });
                if (stopping) { ahead.Cancel(); lock (w) w.WriteLine("STOP"); }
                string line; bool ended = false;
                while (!ended && (line = r.ReadLine()) != null)
                {
                    if (line == "END") { ended = true; continue; }
                    var f = line.Split('\t');
                    if (f[0] == "C")
                    {
                        var row = jobs[int.Parse(f[1])]; string reply = "OPEN";
                        if (closeOpen)
                        {
                            W.Dispatcher.Invoke(delegate { row.Set(St.Closing, -1, ""); });
                            reply = CloseProgram(row, dry) ? "CLOSED" : "WONT";
                        }
                        lock (w) w.WriteLine(reply);
                        continue;
                    }
                    if (f[0] != "S" || f.Length < 5) continue;
                    int i = int.Parse(f[1]);
                    W.Dispatcher.Invoke(delegate
                    {
                        if (i < 0) notice = L.T("جاري إنشاء نقطة استعادة", "Making a restore point");
                        else
                        {
                            if (f[2] != St.Downloading && f[2] != St.Ready) notice = null; jobs[i].Set(f[2], int.Parse(f[3]), f[4]);
                            if (St.IsFinal(f[2])) jobDone++;
                            if (f[2] == St.Installing || f[2] == St.Preparing) Get<ListBox>("List").ScrollIntoView(jobs[i]);
                        }
                        Texts();
                    });
                }
                if (!ended) throw new IOException(L.T("توقف جزء التثبيت قبل أن ينتهي", "The installer part stopped before it finished"));
            }
        }
    }

    void OnClosing(object s, CancelEventArgs e)
    {
        if (Removing && !demo) { e.Cancel = true; return; } // the program's uninstaller is still working
        if (tray != null && !exiting) { e.Cancel = true; W.Hide(); return; } // stays next to the clock, updates carry on
        if (!Running || demo && AskClose == null) { closing = true; return; }
        closing = true;
        var opt = L.Ar ? MessageBoxOptions.RtlReading | MessageBoxOptions.RightAlign : MessageBoxOptions.None;
        e.Cancel = !(AskClose != null ? AskClose() : MessageBox.Show(W, L.T("التحديث ما زال يعمل. إذا أغلقت النافذة سينتهي التحديث الحالي ثم يتوقف الباقي. هل تريد الإغلاق؟", "Updates are still running. If you close, the current one finishes and the rest stop. Close?"),
            W.Title, MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No, opt) == MessageBoxResult.Yes);
        closing = !e.Cancel;
    }

    public void Fill(List<Update> list) { rows = list.Select(u => new Row(u, this)).ToList(); scanned = drvReady = appsReady = true; scanTime = DateTime.Now; Refresh(); }
    public void ShowState(string id, string state, string detail = "") { rows.First(r => r.U.Id == id).Set(state, -1, detail); }
    public void AllowClosing() { Get<CheckBox>("CloseOpen").IsChecked = true; }
    public void SelectTab() { foreach (var r in rows) if (!r.Storage) r.Check(true); Texts(); }
    public void Tab(string t) { Get<RadioButton>(t == "apps" ? "TabApps" : t == "remove" ? "TabRemove" : t == "ignored" ? "TabIgnored" : t == "options" ? "TabOptions" : "TabDrivers").IsChecked = true; }
    public string Summary() { return Get<TextBlock>("Headline").Text + " | " + Get<TextBlock>("Sub").Text + " | " + string.Join(",", rows.Select(r => r.State ?? "-")); }
    // Asks the administrator part who it is and what winget it sees.
    public static int Probe(string file)
    {
        string name = "AppDriverManager-" + Guid.NewGuid().ToString("N"); var sw = Stopwatch.StartNew();
        using (var pipe = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous))
        {
            var wait = pipe.WaitForConnectionAsync();
            if (!Setup.StartTask(name)) { File.WriteAllText(file, "no task"); return 1; }
            if (!wait.Wait(20000)) { File.WriteAllText(file, "task did not connect"); return 2; }
            var w = new StreamWriter(pipe, new UTF8Encoding(false)) { AutoFlush = true }; var r = new StreamReader(pipe, new UTF8Encoding(false));
            w.WriteLine("PROBE");
            File.WriteAllText(file, "window administrator: " + Native.IsAdmin() + "\r\nstarted in " + sw.ElapsedMilliseconds + " ms\r\n" + r.ReadToEnd());
            return 0;
        }
    }
    public void Shot(string file) { Shot(W, file); }
    public static void Shot(Window w, string file)
    {
        w.UpdateLayout();
        var root = (FrameworkElement)w.Content; var b = new RenderTargetBitmap((int)(root.ActualWidth * 1.5), (int)(root.ActualHeight * 1.5), 144, 144, PixelFormats.Pbgra32);
        var v = new DrawingVisual();
        using (var dc = v.RenderOpen())
        {
            var size = new Rect(0, 0, root.ActualWidth, root.ActualHeight);
            // An RTL window is mirrored as a whole when drawn on its own, so mirror it back.
            if (L.Ar) dc.PushTransform(new ScaleTransform(-1, 1, root.ActualWidth / 2, 0));
            dc.DrawRectangle(new VisualBrush(root), null, size);
        }
        b.Render(v);
        var enc = new PngBitmapEncoder(); enc.Frames.Add(BitmapFrame.Create(b));
        using (var f = File.Create(file)) enc.Save(f);
    }
}

static class Entry
{
    [STAThread]
    static int Main(string[] args)
    {
        if (args.Length >= 2 && args[0] == "--worker") return Worker.Serve(args[1], args.Contains("--dry"));
        // Settings from when the program was called PC Updater.
        string oldDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "PC Updater"), newDir = Path.GetDirectoryName(MainUi.SettingsFile);
        try { if (Directory.Exists(oldDir) && !Directory.Exists(newDir)) Directory.Move(oldDir, newDir); } catch (Exception) { }
        MainUi.LoadLanguage();
        if (args.Length >= 2 && args[0] == "--install") return Setup.Install(args[1], args.Contains("--desktop"), args.Contains("--start"));
        if (args.Length >= 1 && args[0] == "--remove") return Setup.Remove();
        if (args.Length >= 2 && args[0] == "--testupdate") return Checks.OwnUpdate(args[1]);
        if (args.Length >= 2 && args[0] == "--probe") return MainUi.Probe(args[1]);
        if (args.Length >= 2 && args[0] == "--test") return Checks.Run(args[1]);
        if (args.Length >= 2 && args[0] == "--testremove") return Checks.Removal(args[1]);
        if (args.Length >= 2 && args[0] == "--leftovers") return Checks.ListLeftovers(args[1]);
        if (args.Length >= 2 && args[0] == "--testwindow") return Checks.Closing(new Application(), args[1]);
        if (args.Length >= 2 && args[0] == "--testahead") return Checks.AheadOfTime(args[1]);
        if (args.Length >= 2 && args[0] == "--testclose") return Checks.Close(args[1]);
        if (args.Length >= 2 && (args[0] == "--scan" || args[0] == "--fetch")) return Checks.Scan(args[1], args[0] == "--fetch");
        if (args.Length >= 1 && args[0] == "--uninstall") return Setup.Uninstall();
        bool shot = args.Length >= 2 && args[0] == "--shot", setup = args.Length == 0 && !Setup.IsInstalledCopy, background = args.Length == 1 && args[0] == "--background", first;
        using (var one = new Mutex(true, shot ? "AppDriverManager.Shot" + Process.GetCurrentProcess().Id : setup ? "AppDriverManager.Setup" : Signals.Mine + "OneInstance", out first))
        {
            if (!first) { if (!background) Signals.ShowOther(); return 0; }
            var app = new Application();
            if (shot && args.Contains("--setup")) { Checks.ShotSetup(app, args); return 0; }
            if (setup)
            {
                string next = null;
                app.Run(Setup.Window(MainUi.SystemDark(), delegate(string exe) { next = exe; }));
                if (next == Setup.Exe) Signals.QuitInstalled(); // the version that was there before
                if (next != null) Process.Start(new ProcessStartInfo(next, "--open") { UseShellExecute = false });
                return 0;
            }
            var ui = new MainUi(shot, shot ? args.Contains("--dark") : (bool?)null);
            if (shot) { Checks.Shot(ui, args); app.Run(ui.W); return 0; }
            ui.Listen();
            if (background) { app.ShutdownMode = ShutdownMode.OnExplicitShutdown; ui.StartTray(); app.Run(); }
            else { ui.W.ContentRendered += delegate { var t = ui.Start(); }; app.Run(ui.W); }
            one.Dispose(); // so that the program started here is the first one
            if (ui.Next != null) Process.Start(new ProcessStartInfo(Setup.Exe, ui.Next) { UseShellExecute = false });
            return 0;
        }
    }
}
