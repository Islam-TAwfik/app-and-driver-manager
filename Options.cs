// The Options tab, starting with Windows, updating itself, and the restart button.
using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Markup;
using System.Windows.Threading;
using Microsoft.Win32;

// The person's own list of programs that start with Windows.
static class AutoStart
{
    const string Run = @"Software\Microsoft\Windows\CurrentVersion\Run", Approved = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";
    public static bool On
    {
        get
        {
            using (var k = Registry.CurrentUser.OpenSubKey(Run)) if (k == null || k.GetValue(Setup.KeyName) == null) return false;
            // Task Manager keeps its own switch. An odd first byte means off.
            using (var k = Registry.CurrentUser.OpenSubKey(Approved)) { var b = k == null ? null : k.GetValue(Setup.KeyName) as byte[]; return b == null || b.Length == 0 || b[0] % 2 == 0; }
        }
        set
        {
            using (var k = Registry.CurrentUser.CreateSubKey(Run)) if (value) k.SetValue(Setup.KeyName, "\"" + Setup.Exe + "\" --background"); else k.DeleteValue(Setup.KeyName, false);
            using (var k = Registry.CurrentUser.OpenSubKey(Approved, true)) if (k != null) k.DeleteValue(Setup.KeyName, false);
        }
    }
}

partial class MainUi
{
    public string Next; // what to start after closing, set when a new version was put in place
    ScrollViewer options; Tray tray; Release newer;
    bool autoSelf = true, selfBusy, starting, exiting, needRestart; string selfNote; DateTime lastCheck, lastSelf;
    bool OptionsTab { get { return Get<RadioButton>("TabOptions").IsChecked == true; } }
    T Opt<T>(string name) where T : class { return (T)options.FindName(name); }

    void MakeOptions()
    {
        using (var s = new StreamReader(Assembly.GetExecutingAssembly().GetManifestResourceStream("Options.xaml"))) options = (ScrollViewer)XamlReader.Parse(s.ReadToEnd());
        Grid.SetRow(options, 3); Get<Grid>("Root").Children.Add(options);
        Opt<Image>("Logo").Source = W.Icon;
        Opt<RadioButton>("Arabic").Click += delegate { SetLanguage(true); }; Opt<RadioButton>("English").Click += delegate { SetLanguage(false); };
        var with = Opt<CheckBox>("WithWindows"); var auto = Opt<CheckBox>("AutoSelf");
        with.Click += delegate { try { AutoStart.On = with.IsChecked == true; } catch (Exception e) { selfNote = e.Message; } Texts(); };
        auto.Click += delegate { autoSelf = auto.IsChecked == true; SaveSettings(); };
        Opt<Button>("Check").Click += async delegate { if (newer != null) await UpdateSelf(false); else await CheckSelf(true); };
        Opt<Button>("ProjectLink").Click += delegate { OpenPage(SelfUpdate.Project); }; Opt<Button>("MakerLink").Click += delegate { OpenPage(SelfUpdate.Developer); };
        Get<Button>("Restart").Click += delegate { Restart(); };
    }
    void SetLanguage(bool ar) { L.Ar = ar; SaveSettings(); Refresh(); }
    static void OpenPage(string url) { try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }).Dispose(); } catch (Exception) { } }

    void OptionTexts()
    {
        bool installed = demo || Setup.IsInstalledCopy; string later = L.T("متاح بعد تثبيت البرنامج.", "Available once the program is installed.");
        Opt<TextBlock>("LangTitle").Text = L.T("اللغة", "Language");
        Opt<RadioButton>("Arabic").IsChecked = L.Ar; Opt<RadioButton>("English").IsChecked = !L.Ar;
        Opt<TextBlock>("WorkTitle").Text = L.T("التشغيل والتحديث", "Startup and updates");
        var with = Opt<CheckBox>("WithWindows"); with.Content = L.T("التشغيل مع بدء ويندوز", "Start with Windows"); with.IsEnabled = installed; with.IsChecked = !demo && installed && AutoStart.On;
        Opt<TextBlock>("WithWindowsNote").Text = installed ? L.T("يعمل بجانب الساعة، ويفحص مرة كل يوم، ويُعلمك عند وجود تحديثات. لا يثبّت تعريفات أو برامج من تلقاء نفسه.", "Stays next to the clock, looks once a day and tells you when there are updates. It never installs drivers or programs on its own.") : later;
        var auto = Opt<CheckBox>("AutoSelf"); auto.Content = L.T("تحديث هذا البرنامج تلقائيًا", "Update this program automatically"); auto.IsEnabled = installed; auto.IsChecked = installed && autoSelf;
        Opt<TextBlock>("AutoSelfNote").Text = installed ? L.T("عند صدور نسخة جديدة على GitHub تُثبَّت عند فتح البرنامج أو الرجوع إليه، ثم يُعاد فتحه.", "When a new version is released on GitHub, it is installed when you open the program or come back to it, and the program opens again.") : later;
        Opt<TextBlock>("AboutTitle").Text = L.T("حول البرنامج", "About");
        Opt<TextBlock>("AppTitle").Text = L.T("مدير البرامج والتعريفات", "App and Driver Manager");
        Opt<TextBlock>("AppVersion").Text = L.T("الإصدار ", "Version ") + SelfUpdate.Own;
        Opt<TextBlock>("AboutText").Text = L.T("يحدّث تعريفات الكمبيوتر والبرامج المثبتة على ويندوز 11، ويزيل البرامج مع بواقيها. التعريفات من مايكروسوفت، والبرامج عن طريق winget.", "Updates drivers and installed programs on Windows 11, and removes programs with what they leave behind. Drivers come from Microsoft, programs through winget.");
        Opt<TextBlock>("Maker").Text = L.T("المطوّر: ", "Developer: ") + Row.Ltr("Islam Tawfik");
        Opt<Button>("ProjectLink").Content = L.T("صفحة المشروع", "Project page"); Opt<Button>("MakerLink").Content = L.T("صفحة المطوّر", "Developer page");
        var check = Opt<Button>("Check"); check.IsEnabled = !selfBusy && !Running && !Removing && !scanning && !starting;
        check.Content = newer != null ? L.T("تحديث إلى ", "Update to ") + newer.Version : L.T("البحث عن نسخة جديدة", "Check for a new version");
        Opt<TextBlock>("SelfNote").Text = selfNote ?? "";
    }

    // Looks for a newer version. Only says something went wrong when the person asked.
    async Task CheckSelf(bool asked)
    {
        if (selfBusy) return;
        lastSelf = DateTime.Now;
        selfBusy = true; if (asked) selfNote = L.T("جاري البحث", "Checking"); Texts();
        try
        {
            var look = SelfUpdate.Latest();
            if (await Task.WhenAny(look, Task.Delay(asked ? 30000 : 12000)) != look) { var seen = look.ContinueWith(t => t.Exception, TaskContinuationOptions.OnlyOnFaulted); throw new TimeoutException(L.State(St.Network, -1)); }
            var r = await look; newer = r.Version > SelfUpdate.Own ? r : null;
            selfNote = newer != null ? L.T("نسخة جديدة متاحة: ", "New version available: ") + newer.Version : asked ? L.T("لديك أحدث نسخة.", "You have the latest version.") : null;
        }
        catch (Exception e) { if (asked) selfNote = L.T("تعذّر البحث: ", "Could not check: ") + e.GetBaseException().Message; }
        selfBusy = false; Texts();
    }

    // True when the new version is in place and this one is closing.
    async Task<bool> UpdateSelf(bool quiet)
    {
        if (selfBusy || Running || Removing || scanning) return false;
        if (!Setup.IsInstalledCopy) { if (!quiet) OpenPage(SelfUpdate.Page); return false; }
        selfBusy = installingSelf = true; selfNote = L.T("جاري تثبيت النسخة الجديدة", "Installing the new version"); Refresh();
        string res;
        try { res = await Task.Run(delegate { return AskWorker(new[] { "SELFUPDATE" }, 1, quiet).FirstOrDefault() ?? "ERROR\t" + L.T("توقف جزء التثبيت قبل أن ينتهي", "The installer part stopped before it finished"); }); }
        catch (Win32Exception e) { res = "ERROR\t" + (e.NativeErrorCode == 1223 ? L.T("رُفض إذن ويندوز.", "The Windows permission was declined.") : e.Message); }
        catch (Exception e) { res = "ERROR\t" + e.Message; }
        selfBusy = installingSelf = false;
        if (res == "OK") { Next = tray != null && !W.IsVisible ? "--background" : "--open"; Leave(); return true; }
        if (res == "SAME") { newer = null; selfNote = L.T("لديك أحدث نسخة.", "You have the latest version."); }
        else selfNote = L.T("لم تُثبَّت النسخة الجديدة: ", "The new version was not installed: ") + res.Substring(res.IndexOf('\t') + 1);
        Refresh(); return false;
    }

    // For a program that stays open: looks again when the person comes back to it, and every hour.
    // It only installs when they come back, and nothing they chose or still have to do would be lost.
    public static bool MayReplace(bool back, bool auto, bool restartWaiting, int chosen) { return back && auto && !restartWaiting && chosen == 0; }
    async void LookAgain(bool back)
    {
        if (demo || !Setup.IsInstalledCopy || closing || starting || scanning || Running || Removing || selfBusy) return;
        if (newer == null) { if (DateTime.Now - lastSelf < TimeSpan.FromMinutes(back ? 10 : 60)) return; await CheckSelf(false); }
        if (closing || newer == null || starting || scanning || Running || Removing || selfBusy) return;
        if (MayReplace(back && W.IsActive && OwnedWindowsClosed, autoSelf, needRestart, rows.Count(r => r.Active)) && DateTime.Now - lastTry > TimeSpan.FromMinutes(10)) { lastTry = DateTime.Now; await UpdateSelf(true); }
    }
    DateTime lastTry; bool OwnedWindowsClosed { get { return W.OwnedWindows.Count == 0; } }

    // Its own new version first, so that a scan is not cut off by it.
    public async Task Start()
    {
        if (starting || scanning || Running || Removing || selfBusy) return;
        starting = true; lastCheck = DateTime.Now; Texts();
        await CheckSelf(false);
        if (exiting) return;
        if (newer != null && autoSelf && await UpdateSelf(true)) return;
        starting = false;
        await Scan();
    }

    // ---- Next to the clock

    public void Listen()
    {
        Signals.Listen(delegate { W.Dispatcher.BeginInvoke(new Action(Open)); }, delegate { W.Dispatcher.BeginInvoke(new Action(Quit)); });
        W.Activated += delegate { LookAgain(true); };
        var hourly = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMinutes(15) }; hourly.Tick += delegate { LookAgain(false); }; hourly.Start();
        W.Closed += delegate { hourly.Stop(); if (ahead != null) ahead.Clean(i => running != null && i < running.Count && (running[i].State == St.Installing || running[i].State == St.Preparing)); if (tray != null) tray.Dispose(); Application.Current.Shutdown(); };
    }
    // Windows refuses to show or close a window that is already closing, also while it asks "Close?".
    bool closing, installingSelf;
    public Func<bool> AskClose; // stands in for the question in the checks
    public void Quit() { if (!Running && !Removing && !installingSelf) Leave(); }
    void Leave() { if (closing) return; exiting = true; W.Close(); exiting = closing; }
    public void Open()
    {
        if (closing) return;
        W.Show(); if (W.WindowState == WindowState.Minimized) W.WindowState = WindowState.Normal;
        W.Activate();
        if (!scanned) { var t = Start(); }
    }
    public async void StartTray()
    {
        tray = new Tray(Open, Leave);
        await Task.Delay(60000); // let Windows finish starting
        while (!exiting)
        {
            if (DateTime.Now - lastCheck > TimeSpan.FromHours(24) && !W.IsVisible && !Running && !Removing)
            {
                await Start();
                int n = rows.Count(r => !r.Ignored && !St.IsOk(r.State ?? ""));
                if (Next == null && n > 0 && !W.IsVisible) tray.Tell(L.T("متاح ", "") + L.Updates(n) + L.T("", " available"), L.T("اضغط هنا لاختيار ما تريد تحديثه.", "Click here to choose what to update."));
            }
            await Task.Delay(TimeSpan.FromMinutes(30));
        }
    }

    // ---- Restart

    void Restart()
    {
        if (MessageBox.Show(W, L.T("سيُعاد تشغيل الكمبيوتر الآن لإكمال التحديث. احفظ عملك أولًا. هل تريد المتابعة؟", "The PC restarts now to finish the updates. Save your work first. Continue?"), W.Title, MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No, Rtl) != MessageBoxResult.Yes) return;
        // No waiting time: with one, Windows would close programs by force and unsaved work would be lost.
        try { Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "shutdown.exe"), "/r /t 0") { UseShellExecute = false, CreateNoWindow = true }).Dispose(); }
        catch (Win32Exception e) { MessageBox.Show(W, e.Message, W.Title, MessageBoxButton.OK, MessageBoxImage.Error, MessageBoxResult.OK, Rtl); }
    }
    public void ShowRestart(string id) { ShowState(id, St.DoneRestart); needRestart = true; Texts(); }
}
