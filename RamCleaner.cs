// RamCleaner — иконка в трее с загрузкой RAM в реальном времени.
// ЛКМ по иконке — очистить память. ПКМ — меню.
using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

static class RamCleaner
{
    // ---------- WinAPI ----------
    [StructLayout(LayoutKind.Sequential)]
    struct MEMORYSTATUSEX
    {
        public uint dwLength, dwMemoryLoad;
        public ulong ullTotalPhys, ullAvailPhys, ullTotalPageFile, ullAvailPageFile,
                     ullTotalVirtual, ullAvailVirtual, ullAvailExtendedVirtual;
    }
    [DllImport("kernel32.dll")] static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX m);
    [DllImport("kernel32.dll")] static extern IntPtr OpenProcess(uint access, bool inherit, int pid);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);
    [DllImport("psapi.dll")] static extern bool EmptyWorkingSet(IntPtr h);
    [DllImport("user32.dll")] static extern bool DestroyIcon(IntPtr h);
    [DllImport("ntdll.dll")] static extern int NtSetSystemInformation(int cls, ref int info, int len);
    [DllImport("kernel32.dll")] static extern bool SetSystemFileCacheSize(IntPtr min, IntPtr max, int flags);

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    struct LUID { public uint Low; public int High; }
    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    struct TOKEN_PRIVILEGES { public int Count; public LUID Luid; public int Attr; }
    [DllImport("advapi32.dll", SetLastError = true)] static extern bool OpenProcessToken(IntPtr p, int acc, out IntPtr tok);
    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)] static extern bool LookupPrivilegeValue(string sys, string name, out LUID luid);
    [DllImport("advapi32.dll", SetLastError = true)] static extern bool AdjustTokenPrivileges(IntPtr tok, bool dis, ref TOKEN_PRIVILEGES np, int len, IntPtr prev, IntPtr retLen);
    [DllImport("kernel32.dll")] static extern IntPtr GetCurrentProcess();

    const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000, PROCESS_SET_QUOTA = 0x0100;
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    const string AppName = "RamCleaner";

    static NotifyIcon tray;
    static Control ui;
    static IntPtr lastIcon = IntPtr.Zero;
    static bool cleaning;
    static bool isAdmin;

    [STAThread]
    static void Main()
    {
        using (var mutex = new Mutex(false, "RamCleaner_SingleInstance"))
        {
            bool got;
            try { got = mutex.WaitOne(3000); } // ждём, если старая копия перезапускается от админа
            catch (AbandonedMutexException) { got = true; }
            if (!got) return; // уже запущена

            isAdmin = new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator);
            Application.EnableVisualStyles();
            ui = new Control();
            var forceHandle = ui.Handle; // невидимый контрол для возврата в UI-поток

            tray = new NotifyIcon { Visible = true };
            tray.MouseClick += (s, e) => { if (e.Button == MouseButtons.Middle) Clean(); };
            tray.ContextMenuStrip = BuildMenu();

            var timer = new System.Windows.Forms.Timer { Interval = 1500 };
            timer.Tick += (s, e) => UpdateIcon();
            timer.Start();
            UpdateIcon();
            if (Array.IndexOf(Environment.GetCommandLineArgs(), "--clean-now") >= 0) Clean();

            Application.Run();
            tray.Visible = false;
        }
    }

    static ContextMenuStrip BuildMenu()
    {
        var m = new ContextMenuStrip();
        m.Items.Add("Очистить память", null, (s, e) => Clean());

        var auto = new ToolStripMenuItem("Запускать вместе с Windows") { Checked = IsAutostart() };
        auto.Click += (s, e) => { SetAutostart(!auto.Checked); auto.Checked = IsAutostart(); };
        m.Items.Add(auto);

        if (!isAdmin)
            m.Items.Add("Перезапустить от администратора (глубже чистит)", null, (s, e) => RestartAsAdmin());

        m.Items.Add(new ToolStripSeparator());
        m.Items.Add("Выход", null, (s, e) => { tray.Visible = false; Application.Exit(); });
        return m;
    }

    static MEMORYSTATUSEX GetMem()
    {
        var m = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf(typeof(MEMORYSTATUSEX)) };
        GlobalMemoryStatusEx(ref m);
        return m;
    }

    static void UpdateIcon()
    {
        var m = GetMem();
        int load = (int)m.dwMemoryLoad;
        double usedGb = (m.ullTotalPhys - m.ullAvailPhys) / 1073741824.0;
        double totalGb = m.ullTotalPhys / 1073741824.0;

        Color c = load < 60 ? Color.FromArgb(80, 220, 120) : load < 80 ? Color.FromArgb(255, 200, 60) : Color.FromArgb(255, 80, 80);
        using (var bmp = new Bitmap(32, 32))
        using (var g = Graphics.FromImage(bmp))
        {
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            g.Clear(Color.Transparent);
            // полоска заполнения снизу
            int h = Math.Max(2, load * 32 / 100);
            using (var bar = new SolidBrush(Color.FromArgb(110, c))) g.FillRectangle(bar, 0, 32 - h, 32, h);
            string txt = cleaning ? "…" : load.ToString();
            float size = txt.Length >= 3 ? 13f : 18f;
            using (var f = new Font("Segoe UI", size, FontStyle.Bold, GraphicsUnit.Pixel))
            using (var br = new SolidBrush(Color.White))
            {
                var sz = g.MeasureString(txt, f);
                g.DrawString(txt, f, br, (32 - sz.Width) / 2, (32 - sz.Height) / 2);
            }
            IntPtr hIcon = bmp.GetHicon();
            tray.Icon = Icon.FromHandle(hIcon);
            if (lastIcon != IntPtr.Zero) DestroyIcon(lastIcon);
            lastIcon = hIcon;
        }
        tray.Text = string.Format("RAM: {0}%  ({1:0.0} / {2:0.0} ГБ)\nКолесико — очистить", load, usedGb, totalGb);
    }

    static void Clean()
    {
        if (cleaning) return;
        cleaning = true;
        UpdateIcon();
        ulong before = GetMem().ullAvailPhys;

        ThreadPool.QueueUserWorkItem(_ =>
        {
            int count = 0;
            foreach (var p in Process.GetProcesses())
            {
                try
                {
                    IntPtr h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION | PROCESS_SET_QUOTA, false, p.Id);
                    if (h != IntPtr.Zero)
                    {
                        if (EmptyWorkingSet(h)) count++;
                        CloseHandle(h);
                    }
                }
                catch { }
                finally { p.Dispose(); }
            }

            if (isAdmin)
            {
                try
                {
                    // Сброс системного файлового кэша
                    EnablePrivilege("SeIncreaseQuotaPrivilege");
                    SetSystemFileCacheSize(new IntPtr(-1), new IntPtr(-1), 0);
                    // Очистка standby-списка (как в RAMMap / ISLC)
                    EnablePrivilege("SeProfileSingleProcessPrivilege");
                    int cmd = 4; // MemoryPurgeStandbyList
                    NtSetSystemInformation(80, ref cmd, 4); // SystemMemoryListInformation
                }
                catch { }
            }

            Thread.Sleep(300);
            ulong after = GetMem().ullAvailPhys;
            long freedMb = ((long)after - (long)before) / 1048576;

            ui.BeginInvoke((Action)(() =>
            {
                cleaning = false;
                UpdateIcon();
                tray.ShowBalloonTip(2500, "RAM очищена",
                    string.Format("Освобождено: {0} МБ\nОбработано процессов: {1}{2}",
                        Math.Max(0, freedMb), count, isAdmin ? "" : "\n(без админа — только ваши процессы)"),
                    ToolTipIcon.Info);
            }));
        });
    }

    static void EnablePrivilege(string name)
    {
        IntPtr tok;
        if (!OpenProcessToken(GetCurrentProcess(), 0x20 | 0x8, out tok)) return; // ADJUST_PRIVILEGES | QUERY
        var tp = new TOKEN_PRIVILEGES { Count = 1, Attr = 2 }; // SE_PRIVILEGE_ENABLED
        if (LookupPrivilegeValue(null, name, out tp.Luid))
            AdjustTokenPrivileges(tok, false, ref tp, 0, IntPtr.Zero, IntPtr.Zero);
        CloseHandle(tok);
    }

    // Автозапуск через ярлык в папке «Автозагрузка» — раздел Run в реестре на этом ПК не срабатывает
    static string StartupLink
    {
        get { return System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Startup), AppName + ".lnk"); }
    }

    static bool IsAutostart() { return System.IO.File.Exists(StartupLink); }

    static void SetAutostart(bool on)
    {
        using (var k = Registry.CurrentUser.OpenSubKey(RunKey, true))
            if (k != null) k.DeleteValue(AppName, false); // убираем старую запись из реестра
        if (!on) { if (System.IO.File.Exists(StartupLink)) System.IO.File.Delete(StartupLink); return; }
        var flags = System.Reflection.BindingFlags.InvokeMethod;
        var set = System.Reflection.BindingFlags.SetProperty;
        var t = Type.GetTypeFromProgID("WScript.Shell");
        object sh = Activator.CreateInstance(t);
        object lnk = t.InvokeMember("CreateShortcut", flags, null, sh, new object[] { StartupLink });
        var lt = lnk.GetType();
        lt.InvokeMember("TargetPath", set, null, lnk, new object[] { Application.ExecutablePath });
        lt.InvokeMember("WorkingDirectory", set, null, lnk, new object[] { System.IO.Path.GetDirectoryName(Application.ExecutablePath) });
        lt.InvokeMember("Save", flags, null, lnk, null);
    }

    static void RestartAsAdmin()
    {
        try
        {
            Process.Start(new ProcessStartInfo(Application.ExecutablePath) { Verb = "runas", UseShellExecute = true });
            tray.Visible = false;
            Environment.Exit(0);
        }
        catch { } // пользователь отменил UAC
    }
}
