// The icon next to the clock, for when App and Driver Manager starts with Windows, and the signals between two copies of it.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using Forms = System.Windows.Forms;

class Tray : IDisposable
{
    readonly Forms.NotifyIcon icon;
    public Tray(Action open, Action exit)
    {
        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("", null, delegate { open(); }); menu.Items.Add("", null, delegate { exit(); });
        menu.Opening += delegate
        {
            menu.RightToLeft = L.Ar ? Forms.RightToLeft.Yes : Forms.RightToLeft.No;
            menu.Items[0].Text = L.T("فتح", "Open"); menu.Items[1].Text = L.T("إنهاء", "Exit");
        };
        icon = new Forms.NotifyIcon { ContextMenuStrip = menu, Text = L.T("مدير البرامج والتعريفات", "App and Driver Manager") };
        using (var s = Assembly.GetExecutingAssembly().GetManifestResourceStream("app.ico")) icon.Icon = new Icon(s, Forms.SystemInformation.SmallIconSize);
        icon.MouseClick += delegate(object s, Forms.MouseEventArgs e) { if (e.Button == Forms.MouseButtons.Left) open(); };
        icon.BalloonTipClicked += delegate { open(); };
        icon.Visible = true;
    }
    public void Tell(string title, string text) { icon.ShowBalloonTip(10000, title, text, Forms.ToolTipIcon.None); }
    public void Dispose() { icon.Visible = false; icon.Dispose(); }
}

// One window at a time. The installed copy and a copy that runs without installing do not count as the same one.
static class Signals
{
    [DllImport("user32.dll")] static extern bool AllowSetForegroundWindow(int process);
    static readonly List<object> keep = new List<object>(); // or they would be collected
    const string Base = "AppDriverManager.";
    public static string Mine { get { return Base + (Setup.IsInstalledCopy ? "" : "Portable."); } }

    public static void Listen(Action show, Action quit)
    {
        foreach (var p in new[] { new { N = "Show", A = show }, new { N = "Quit", A = quit } })
        {
            var act = p.A;
            var e = new EventWaitHandle(false, EventResetMode.AutoReset, Mine + p.N);
            keep.Add(e); keep.Add(ThreadPool.RegisterWaitForSingleObject(e, delegate { act(); }, null, -1, false));
        }
    }
    static bool Send(string name)
    {
        EventWaitHandle h;
        if (!EventWaitHandle.TryOpenExisting(name, out h)) return false;
        using (h) { AllowSetForegroundWindow(-1); return h.Set(); }
    }
    public static void ShowOther() { Send(Mine + "Show"); }
    // Asks the installed copy to close, which it does unless it is working. False when it is still open.
    public static bool QuitInstalled()
    {
        Send(Base + "Quit");
        for (int i = 0; i < 50; i++)
        {
            Mutex m;
            if (!Mutex.TryOpenExisting(Base + "OneInstance", out m)) return true;
            m.Dispose(); Thread.Sleep(100);
        }
        return false;
    }
}
