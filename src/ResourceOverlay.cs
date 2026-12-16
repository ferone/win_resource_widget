// ResourceOverlay - a tiny always-on-top, click-through resource readout for Windows.
// Builds with the C# 5 compiler that ships with Windows (.NET Framework 4.x); see build.ps1.

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Text;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;
using Microsoft.Win32;

namespace ResourceOverlay
{
    internal static class Native
    {
        public const uint PDH_FMT_DOUBLE = 0x00000200;
        public const uint PDH_FMT_NOCAP100 = 0x00008000;
        public const int PDH_MORE_DATA = unchecked((int)0x800007D2);

        [StructLayout(LayoutKind.Explicit, Size = 16)]
        public struct PDH_FMT_COUNTERVALUE
        {
            [FieldOffset(0)] public uint CStatus;
            [FieldOffset(8)] public double DoubleValue;
        }

        [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
        public static extern int PdhOpenQueryW(string dataSource, IntPtr userData, out IntPtr query);

        [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
        public static extern int PdhAddEnglishCounterW(IntPtr query, string path, IntPtr userData, out IntPtr counter);

        [DllImport("pdh.dll")]
        public static extern int PdhCollectQueryData(IntPtr query);

        [DllImport("pdh.dll")]
        public static extern int PdhGetFormattedCounterValue(IntPtr counter, uint format, IntPtr type, out PDH_FMT_COUNTERVALUE value);

        [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
        public static extern int PdhGetFormattedCounterArrayW(IntPtr counter, uint format, ref uint bufferSize, out uint itemCount, IntPtr buffer);

        [StructLayout(LayoutKind.Sequential)]
        public struct MEMORYSTATUSEX
        {
            public uint dwLength;
            public uint dwMemoryLoad;
            public ulong ullTotalPhys;
            public ulong ullAvailPhys;
            public ulong ullTotalPageFile;
            public ulong ullAvailPageFile;
            public ulong ullTotalVirtual;
            public ulong ullAvailVirtual;
            public ulong ullAvailExtendedVirtual;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX buffer);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool GetPhysicallyInstalledSystemMemory(out ulong totalKilobytes);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool GetSystemTimes(out long idle, out long kernel, out long user);

        [DllImport("dxgi.dll")]
        public static extern int CreateDXGIFactory1(ref Guid riid, out IntPtr factory);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        public delegate int EnumAdapters1Fn(IntPtr self, uint index, out IntPtr adapter);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        public delegate int GetDesc1Fn(IntPtr self, IntPtr desc);

        public static readonly IntPtr HWND_TOPMOST = new IntPtr(-1);
        public const uint SWP_NOSIZE = 0x0001, SWP_NOMOVE = 0x0002, SWP_NOACTIVATE = 0x0010;

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool SetWindowPos(IntPtr hwnd, IntPtr insertAfter, int x, int y, int cx, int cy, uint flags);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool DestroyIcon(IntPtr icon);
    }

    internal struct Sample
    {
        public double Cpu;          // percent
        public double RamUsed;      // bytes
        public double RamTotal;     // bytes visible to Windows
        public double Gpu;          // percent
        public double VramDedUsed;  // bytes
        public double VramShrUsed;  // bytes
        public double VramDedLimit; // bytes
        public double VramShrLimit; // bytes
        public double Installed;    // bytes of all memory: installed RAM, plus VRAM for a discrete GPU

        public double VramUsed { get { return VramDedUsed + VramShrUsed; } }
        public double VramTotal { get { return VramDedLimit + VramShrLimit; } }
        // Shared GPU memory is ordinary RAM and is already inside RamUsed, so only dedicated is added.
        public double TotUsed { get { return RamUsed + VramDedUsed; } }
    }

    internal sealed class Sampler
    {
        private IntPtr _query, _cpu, _gpuEngine, _gpuDed, _gpuShr;
        private string _luidTag;          // e.g. "luid_0x00000000_0x00014c47"
        private double _dedLimit, _shrLimit, _installed;
        private long _prevIdle, _prevKernel, _prevUser;
        private bool _havePrevTimes;

        public string AdapterName = "(none)";
        public readonly Dictionary<string, double> Engines = new Dictionary<string, double>();
        public int EngineInstances;
        public List<string> InstanceNames; // filled only when non-null (diagnostics)

        public Sampler()
        {
            FindAdapter();

            ulong kb;
            if (Native.GetPhysicallyInstalledSystemMemory(out kb)) _installed = kb * 1024.0;

            if (Native.PdhOpenQueryW(null, IntPtr.Zero, out _query) == 0)
            {
                _cpu = Add(@"\Processor Information(_Total)\% Processor Utility");
                _gpuEngine = Add(@"\GPU Engine(*)\Utilization Percentage");
                _gpuDed = Add(@"\GPU Adapter Memory(*)\Dedicated Usage");
                _gpuShr = Add(@"\GPU Adapter Memory(*)\Shared Usage");
                Native.PdhCollectQueryData(_query);
            }
            long i, k, u;
            if (Native.GetSystemTimes(out i, out k, out u))
            {
                _prevIdle = i; _prevKernel = k; _prevUser = u; _havePrevTimes = true;
            }
        }

        private IntPtr Add(string path)
        {
            IntPtr h;
            return Native.PdhAddEnglishCounterW(_query, path, IntPtr.Zero, out h) == 0 ? h : IntPtr.Zero;
        }

        // Picks the hardware adapter with the most dedicated memory and records its LUID and memory limits.
        private void FindAdapter()
        {
            Guid iid = new Guid("770aae78-f26f-4dba-a829-253c83d1b387"); // IDXGIFactory1
            IntPtr factory;
            if (Native.CreateDXGIFactory1(ref iid, out factory) != 0 || factory == IntPtr.Zero) return;
            IntPtr desc = Marshal.AllocHGlobal(320);
            try
            {
                var enumAdapters = (Native.EnumAdapters1Fn)Marshal.GetDelegateForFunctionPointer(
                    VTable(factory, 12), typeof(Native.EnumAdapters1Fn));
                double best = -1;
                for (uint n = 0; n < 16; n++)
                {
                    IntPtr adapter;
                    if (enumAdapters(factory, n, out adapter) != 0 || adapter == IntPtr.Zero) break;
                    try
                    {
                        var getDesc = (Native.GetDesc1Fn)Marshal.GetDelegateForFunctionPointer(
                            VTable(adapter, 10), typeof(Native.GetDesc1Fn));
                        if (getDesc(adapter, desc) != 0) continue;

                        // DXGI_ADAPTER_DESC1 (x64): Description[128] @0, DedicatedVideoMemory @272,
                        // SharedSystemMemory @288, AdapterLuid @296 (low, high), Flags @304.
                        uint flags = (uint)Marshal.ReadInt32(desc, 304);
                        if ((flags & 2) != 0) continue; // software adapter
                        double ded = (ulong)Marshal.ReadInt64(desc, 272);
                        double shr = (ulong)Marshal.ReadInt64(desc, 288);
                        if (ded <= best) continue;
                        best = ded;
                        _dedLimit = ded;
                        _shrLimit = shr;
                        uint low = (uint)Marshal.ReadInt32(desc, 296);
                        uint high = (uint)Marshal.ReadInt32(desc, 300);
                        _luidTag = string.Format(CultureInfo.InvariantCulture, "luid_0x{0:x8}_0x{1:x8}", high, low);
                        AdapterName = Marshal.PtrToStringUni(desc, 128).TrimEnd('\0');
                        int nul = AdapterName.IndexOf('\0');
                        if (nul >= 0) AdapterName = AdapterName.Substring(0, nul);
                    }
                    finally { Marshal.Release(adapter); }
                }
            }
            finally
            {
                Marshal.FreeHGlobal(desc);
                Marshal.Release(factory);
            }
        }

        private static IntPtr VTable(IntPtr obj, int index)
        {
            return Marshal.ReadIntPtr(Marshal.ReadIntPtr(obj), index * IntPtr.Size);
        }

        private bool IsOurAdapter(string instance)
        {
            return _luidTag == null || instance.IndexOf(_luidTag, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static List<KeyValuePair<string, double>> ReadArray(IntPtr counter)
        {
            var result = new List<KeyValuePair<string, double>>();
            if (counter == IntPtr.Zero) return result;
            uint size = 0, count;
            uint fmt = Native.PDH_FMT_DOUBLE | Native.PDH_FMT_NOCAP100;
            if (Native.PdhGetFormattedCounterArrayW(counter, fmt, ref size, out count, IntPtr.Zero) != Native.PDH_MORE_DATA || size == 0)
                return result;
            IntPtr buf = Marshal.AllocHGlobal((int)size);
            try
            {
                if (Native.PdhGetFormattedCounterArrayW(counter, fmt, ref size, out count, buf) != 0) return result;
                // PDH_FMT_COUNTERVALUE_ITEM_W (x64): name ptr @0, CStatus @8, value @16; 24 bytes.
                for (int n = 0; n < count; n++)
                {
                    IntPtr item = IntPtr.Add(buf, n * 24);
                    uint status = (uint)Marshal.ReadInt32(item, 8);
                    if (status > 1) continue; // not VALID_DATA / NEW_DATA
                    string name = Marshal.PtrToStringUni(Marshal.ReadIntPtr(item));
                    double value = BitConverter.Int64BitsToDouble(Marshal.ReadInt64(item, 16));
                    if (name != null && !double.IsNaN(value)) result.Add(new KeyValuePair<string, double>(name, value));
                }
            }
            finally { Marshal.FreeHGlobal(buf); }
            return result;
        }

        private double SumForAdapter(IntPtr counter)
        {
            double sum = 0;
            foreach (var kv in ReadArray(counter))
                if (IsOurAdapter(kv.Key)) sum += kv.Value;
            return sum;
        }

        public Sample Read()
        {
            var s = new Sample();
            if (_query != IntPtr.Zero) Native.PdhCollectQueryData(_query);

            // CPU: Task Manager's "processor utility"; fall back to plain busy time.
            double busy = -1;
            long idle, kernel, user;
            if (Native.GetSystemTimes(out idle, out kernel, out user))
            {
                if (_havePrevTimes)
                {
                    double total = (kernel - _prevKernel) + (user - _prevUser);
                    if (total > 0) busy = 100.0 * (total - (idle - _prevIdle)) / total;
                }
                _prevIdle = idle; _prevKernel = kernel; _prevUser = user; _havePrevTimes = true;
            }
            double cpu = -1;
            if (_cpu != IntPtr.Zero)
            {
                Native.PDH_FMT_COUNTERVALUE v;
                if (Native.PdhGetFormattedCounterValue(_cpu, Native.PDH_FMT_DOUBLE | Native.PDH_FMT_NOCAP100, IntPtr.Zero, out v) == 0 && v.CStatus <= 1)
                    cpu = v.DoubleValue;
            }
            if (cpu < 0) cpu = busy;
            s.Cpu = Clamp(cpu);

            var mem = new Native.MEMORYSTATUSEX();
            mem.dwLength = (uint)Marshal.SizeOf(typeof(Native.MEMORYSTATUSEX));
            if (Native.GlobalMemoryStatusEx(ref mem))
            {
                s.RamTotal = mem.ullTotalPhys;
                s.RamUsed = mem.ullTotalPhys - mem.ullAvailPhys;
            }

            // GPU: add up all processes per engine, then report the busiest engine.
            Engines.Clear();
            EngineInstances = 0;
            if (InstanceNames != null) InstanceNames.Clear();
            foreach (var kv in ReadArray(_gpuEngine))
            {
                if (!IsOurAdapter(kv.Key)) continue;
                EngineInstances++;
                if (InstanceNames != null) InstanceNames.Add(kv.Key);
                int at = kv.Key.IndexOf("_eng_", StringComparison.OrdinalIgnoreCase);
                string key = at >= 0 ? kv.Key.Substring(at + 1) : kv.Key;
                double cur;
                Engines.TryGetValue(key, out cur);
                Engines[key] = cur + kv.Value;
            }
            double max = 0;
            foreach (double v in Engines.Values) if (v > max) max = v;
            s.Gpu = Clamp(max);

            s.VramDedUsed = SumForAdapter(_gpuDed);
            s.VramShrUsed = SumForAdapter(_gpuShr);
            s.VramDedLimit = _dedLimit;
            s.VramShrLimit = _shrLimit;
            // Integrated GPU: the dedicated carve-out comes out of installed RAM, so installed RAM is the total.
            // Discrete GPU: its VRAM is extra, so visible RAM + VRAM is larger and becomes the total.
            s.Installed = Math.Max(_installed, s.RamTotal + _dedLimit);
            return s;
        }

        private static double Clamp(double v)
        {
            return v < 0 ? 0 : (v > 100 ? 100 : v);
        }

        public string Dump(Sample s)
        {
            var sb = new StringBuilder();
            CultureInfo c = CultureInfo.InvariantCulture;
            sb.AppendLine("adapter           = " + AdapterName + "  [" + (_luidTag ?? "no luid") + "]");
            sb.AppendLine(string.Format(c, "cpu_pct           = {0:0.0}", s.Cpu));
            sb.AppendLine(string.Format(c, "ram_used_bytes    = {0:0}", s.RamUsed));
            sb.AppendLine(string.Format(c, "ram_total_bytes   = {0:0}", s.RamTotal));
            sb.AppendLine(string.Format(c, "gpu_pct           = {0:0.0}", s.Gpu));
            sb.AppendLine(string.Format(c, "vram_ded_used     = {0:0}", s.VramDedUsed));
            sb.AppendLine(string.Format(c, "vram_shr_used     = {0:0}", s.VramShrUsed));
            sb.AppendLine(string.Format(c, "vram_ded_limit    = {0:0}", s.VramDedLimit));
            sb.AppendLine(string.Format(c, "vram_shr_limit    = {0:0}", s.VramShrLimit));
            sb.AppendLine(string.Format(c, "installed_bytes   = {0:0}", s.Installed));
            sb.AppendLine(string.Format(c, "tot_used_bytes    = {0:0}", s.TotUsed));
            foreach (var kv in Engines)
                if (kv.Value >= 0.05) sb.AppendLine(string.Format(c, "engine {0,-28} = {1:0.0}", kv.Key, kv.Value));
            sb.AppendLine("engine_instances  = " + EngineInstances);
            if (InstanceNames != null)
                foreach (string name in InstanceNames) sb.AppendLine("instance " + name);
            sb.AppendLine("--- as displayed ---");
            foreach (var line in Lines.Build(s)) sb.AppendLine(line.Label.PadRight(5) + line.Value);
            return sb.ToString();
        }
    }

    internal struct Line
    {
        public string Label, Value;
        public double Percent;
    }

    internal static class Lines
    {
        private const double GB = 1024.0 * 1024.0 * 1024.0;

        public static Line[] Build(Sample s)
        {
            return new[]
            {
                Pct("CPU", s.Cpu),
                Mem("RAM", s.RamUsed, s.RamTotal),
                Pct("GPU", s.Gpu),
                Mem("VRAM", s.VramUsed, s.VramTotal),
                Mem("TOT", s.TotUsed, s.Installed)
            };
        }

        private static Line Pct(string label, double pct)
        {
            var l = new Line();
            l.Label = label;
            l.Percent = pct;
            l.Value = pct.ToString("0", CultureInfo.InvariantCulture) + "%";
            return l;
        }

        private static Line Mem(string label, double used, double total)
        {
            var l = new Line();
            l.Label = label;
            l.Percent = total > 0 ? 100.0 * used / total : 0;
            l.Value = string.Format(CultureInfo.InvariantCulture, "{0:0.0}/{1:0.#}G {2:0}%", used / GB, total / GB, l.Percent);
            return l;
        }
    }

    internal static class Settings
    {
        private const string AppKey = @"Software\ResourceOverlay";
        private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        private const string RunName = "ResourceOverlay";
        private const int DefaultCorner = 2; // bottom right, just above the taskbar clock

        public static int Corner
        {
            get
            {
                try
                {
                    using (RegistryKey k = Registry.CurrentUser.OpenSubKey(AppKey))
                    {
                        object v = k == null ? null : k.GetValue("Corner");
                        return v is int ? Math.Max(0, Math.Min(3, (int)v)) : DefaultCorner;
                    }
                }
                catch { return DefaultCorner; }
            }
            set
            {
                try
                {
                    using (RegistryKey k = Registry.CurrentUser.CreateSubKey(AppKey))
                        k.SetValue("Corner", value, RegistryValueKind.DWord);
                }
                catch { }
            }
        }

        public static bool Autostart
        {
            get
            {
                try
                {
                    using (RegistryKey k = Registry.CurrentUser.OpenSubKey(RunKey))
                        return k != null && k.GetValue(RunName) != null;
                }
                catch { return false; }
            }
            set
            {
                using (RegistryKey k = Registry.CurrentUser.CreateSubKey(RunKey))
                {
                    if (value) k.SetValue(RunName, "\"" + Application.ExecutablePath + "\"");
                    else k.DeleteValue(RunName, false);
                }
            }
        }
    }

    internal sealed class OverlayForm : Form
    {
        private static readonly string[] CornerNames = { "Top right", "Top left", "Bottom right (above clock)", "Bottom left" };
        private const int Margin_ = 8;

        private readonly Sampler _sampler = new Sampler();
        private readonly System.Windows.Forms.Timer _timer = new System.Windows.Forms.Timer();
        private readonly NotifyIcon _tray = new NotifyIcon();
        private readonly Font _font = new Font("Consolas", 10f, FontStyle.Bold);
        private readonly Brush _labelBrush = new SolidBrush(Color.FromArgb(160, 160, 160));
        private readonly Brush _okBrush = new SolidBrush(Color.FromArgb(120, 255, 120));
        private readonly Brush _warnBrush = new SolidBrush(Color.FromArgb(255, 220, 60));
        private readonly Brush _hotBrush = new SolidBrush(Color.FromArgb(255, 90, 90));
        private Line[] _lines = new Line[0];
        private int _corner = Settings.Corner;
        private int _pad, _labelWidth, _lineHeight;
        private Icon _icon;

        public OverlayForm()
        {
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            TopMost = true;
            BackColor = Color.Black;
            Opacity = 0.8;
            DoubleBuffered = true;

            BuildTray();
            LayoutWindow();
            _lines = Lines.Build(_sampler.Read());

            _timer.Interval = 1000;
            _timer.Tick += delegate { OnTick(); };
            _timer.Start();
            SystemEvents.DisplaySettingsChanged += OnDisplayChanged;
        }

        protected override CreateParams CreateParams
        {
            get
            {
                // layered | click-through | never activates | hidden from Alt-Tab | topmost
                CreateParams cp = base.CreateParams;
                cp.ExStyle |= 0x00080000 | 0x00000020 | 0x08000000 | 0x00000080 | 0x00000008;
                return cp;
            }
        }

        protected override bool ShowWithoutActivation { get { return true; } }

        private void BuildTray()
        {
            using (var bmp = new Bitmap(16, 16))
            {
                using (Graphics g = Graphics.FromImage(bmp))
                {
                    g.Clear(Color.Black);
                    g.FillRectangle(Brushes.LimeGreen, 2, 9, 3, 5);
                    g.FillRectangle(Brushes.Gold, 6, 5, 3, 9);
                    g.FillRectangle(Brushes.Tomato, 10, 2, 3, 12);
                }
                IntPtr h = bmp.GetHicon();
                _icon = (Icon)Icon.FromHandle(h).Clone();
                Native.DestroyIcon(h);
            }

            var menu = new ContextMenuStrip();
            var position = new ToolStripMenuItem("Position");
            for (int n = 0; n < CornerNames.Length; n++)
            {
                int corner = n;
                var item = new ToolStripMenuItem(CornerNames[n]);
                item.Checked = corner == _corner;
                item.Click += delegate
                {
                    _corner = corner;
                    Settings.Corner = corner;
                    foreach (ToolStripMenuItem other in position.DropDownItems) other.Checked = other == item;
                    LayoutWindow();
                };
                position.DropDownItems.Add(item);
            }
            var autostart = new ToolStripMenuItem("Start with Windows");
            autostart.Checked = Settings.Autostart;
            autostart.Click += delegate
            {
                try { Settings.Autostart = !autostart.Checked; } catch { }
                autostart.Checked = Settings.Autostart;
            };
            var exit = new ToolStripMenuItem("Exit");
            exit.Click += delegate { Close(); };
            menu.Items.Add(position);
            menu.Items.Add(autostart);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(exit);

            _tray.Icon = _icon;
            _tray.Text = "Resource Overlay";
            _tray.ContextMenuStrip = menu;
            _tray.Visible = true;
        }

        private void LayoutWindow()
        {
            using (Graphics g = CreateGraphics())
            {
                StringFormat fmt = StringFormat.GenericTypographic;
                fmt.FormatFlags |= StringFormatFlags.MeasureTrailingSpaces;
                _labelWidth = (int)Math.Ceiling(g.MeasureString("VRAM ", _font, 10000, fmt).Width);
                int valueWidth = (int)Math.Ceiling(g.MeasureString("888.8/888.8G 100%", _font, 10000, fmt).Width);
                _lineHeight = (int)Math.Ceiling(_font.GetHeight(g));
                _pad = Math.Max(3, _lineHeight / 4);
                Size = new Size(_pad * 2 + _labelWidth + valueWidth, _pad * 2 + _lineHeight * 5);
            }
            Rectangle area = Screen.PrimaryScreen.WorkingArea;
            // The working area excludes the taskbar, so the bottom corners sit just above it.
            bool right = _corner == 0 || _corner == 2;
            bool top = _corner == 0 || _corner == 1;
            Location = new Point(
                right ? area.Right - Width - Margin_ : area.Left + Margin_,
                top ? area.Top + Margin_ : area.Bottom - Height - Margin_);
        }

        private void OnDisplayChanged(object sender, EventArgs e)
        {
            if (IsHandleCreated) BeginInvoke((MethodInvoker)LayoutWindow);
        }

        private void OnTick()
        {
            _lines = Lines.Build(_sampler.Read());
            Invalidate();
            Native.SetWindowPos(Handle, Native.HWND_TOPMOST, 0, 0, 0, 0,
                Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            StringFormat fmt = StringFormat.GenericTypographic;
            for (int n = 0; n < _lines.Length; n++)
            {
                Line line = _lines[n];
                float y = _pad + n * _lineHeight;
                Brush brush = line.Percent >= 90 ? _hotBrush : (line.Percent >= 80 ? _warnBrush : _okBrush);
                g.DrawString(line.Label, _font, _labelBrush, _pad, y, fmt);
                g.DrawString(line.Value, _font, brush, _pad + _labelWidth, y, fmt);
            }
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            SystemEvents.DisplaySettingsChanged -= OnDisplayChanged;
            _timer.Stop();
            _tray.Visible = false;
            _tray.Dispose();
            if (_icon != null) _icon.Dispose();
            base.OnFormClosed(e);
        }
    }

    internal static class Program
    {
        [STAThread]
        private static int Main(string[] args)
        {
            if (args.Length >= 2 && args[0] == "--dump")
            {
                // Optional third argument: seconds to keep sampling before the dump.
                int seconds = 1;
                if (args.Length >= 3) int.TryParse(args[2], out seconds);
                var sampler = new Sampler();
                sampler.InstanceNames = new List<string>();
                Sample s = new Sample();
                for (int n = 0; n < Math.Max(1, seconds); n++)
                {
                    System.Threading.Thread.Sleep(1000);
                    s = sampler.Read();
                }
                File.WriteAllText(args[1], sampler.Dump(s));
                return 0;
            }
            if (args.Length >= 2 && args[0] == "--autostart")
            {
                Settings.Autostart = args[1] == "on";
                return 0;
            }

            bool created;
            using (var mutex = new System.Threading.Mutex(true, @"Local\ResourceOverlay_SingleInstance", out created))
            {
                if (!created) return 0;
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Application.Run(new OverlayForm());
                GC.KeepAlive(mutex);
            }
            return 0;
        }
    }
}
