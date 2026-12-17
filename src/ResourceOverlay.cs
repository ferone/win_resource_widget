// ResourceOverlay - a tiny always-on-top, click-through resource readout for Windows.
// Builds with the C# 5 compiler that ships with Windows (.NET Framework 4.x); see build.ps1.

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Globalization;
using System.IO;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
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

        [DllImport("pdh.dll")]
        public static extern int PdhCloseQuery(IntPtr query);

        public const int STATUS_INFO_LENGTH_MISMATCH = unchecked((int)0xC0000004);
        public const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000, PROCESS_VM_READ = 0x0010;

        [DllImport("ntdll.dll")]
        public static extern int NtQuerySystemInformation(int infoClass, IntPtr buffer, int length, out int returnLength);

        [DllImport("ntdll.dll")]
        public static extern int NtQueryInformationProcess(IntPtr process, int infoClass, IntPtr buffer, int length, out int returnLength);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern IntPtr OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, int pid);

        [DllImport("kernel32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool CloseHandle(IntPtr handle);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool QueryFullProcessImageNameW(IntPtr process, uint flags, StringBuilder name, ref int size);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool ReadProcessMemory(IntPtr process, IntPtr address, IntPtr buffer, IntPtr size, out IntPtr read);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool IsWow64Process(IntPtr process, [MarshalAs(UnmanagedType.Bool)] out bool wow64);

        [DllImport("iphlpapi.dll")]
        public static extern uint GetExtendedTcpTable(IntPtr table, ref int size, [MarshalAs(UnmanagedType.Bool)] bool order, int af, int tableClass, uint reserved);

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
        private int _misses;              // samples in a row in which no counter matched our LUID
        private long _prevIdle, _prevKernel, _prevUser;
        private bool _havePrevTimes;

        public string AdapterName = "(none)";
        public string LuidTag { get { return _luidTag; } }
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

        internal static List<KeyValuePair<string, double>> ReadArray(IntPtr counter)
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

        private double SumForAdapter(IntPtr counter, ref bool matched)
        {
            double sum = 0;
            foreach (var kv in ReadArray(counter))
                if (IsOurAdapter(kv.Key)) { sum += kv.Value; matched = true; }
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

            bool matched = false;
            s.VramDedUsed = SumForAdapter(_gpuDed, ref matched);
            s.VramShrUsed = SumForAdapter(_gpuShr, ref matched);
            // A driver update or reset gives the GPU a new LUID, and then no counter matches ours any more
            // (every GPU figure reads 0). Look the adapter up again: after 3 s, then once a minute.
            if (matched || _gpuDed == IntPtr.Zero) _misses = 0;
            else if (++_misses == 3 || _misses % 60 == 0) FindAdapter();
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

    // ---- Memory by app: collected only while the list is open ----

    internal enum ProcKind { App, Shell, Runtime, Helper, Boundary, Claude, Ollama, ModelServer }

    // One process from the latest scan. Path, command line and working directory are read once, when it first appears.
    internal sealed class ProcInfo
    {
        public long Pid, ParentPid, CreateTime;
        public string Name;           // image name as Windows reports it, e.g. "python.exe"
        public string Base;           // lower case, without ".exe"
        public int Session;
        public double PrivateWs;      // bytes: private working set, Task Manager's "Memory" column
        public double WorkingSet, PrivateBytes;
        public double GpuDed, GpuShr; // bytes on our adapter
        public int Scan;
        public bool Accessible;       // could be opened without elevation
        public string ExePath, CommandLine, Cwd, ModelFile;
        public ProcKind Kind;
        public readonly List<string> Endpoints = new List<string>(); // listening "host:port", reachable over loopback

        public double Gpu { get { return GpuDed + GpuShr; } }
        public string Key { get { return Pid.ToString(CultureInfo.InvariantCulture) + "/" + CreateTime.ToString(CultureInfo.InvariantCulture); } }

        // RAM shown for the process: its private working set, plus shareable pages beyond 256 MB. That catches
        // model files a server maps into memory, but not the shared DLLs every process has (100-200 MB each),
        // which would be counted once per process.
        public double Ram
        {
            get { return PrivateWs + Math.Max(0, WorkingSet - PrivateWs - SharedAllowance); }
        }

        public const double SharedAllowance = 256.0 * 1024 * 1024;
    }

    internal sealed class AppRow
    {
        public string Label;
        public double Ram, Gpu, GpuShared;
        public int Processes;
        public double Size { get { return Math.Max(Ram, Gpu); } }
    }

    // Which processes are which, and the friendly names shown for them.
    internal static class Names
    {
        private static HashSet<string> Set(params string[] items)
        {
            return new HashSet<string>(items, StringComparer.OrdinalIgnoreCase);
        }

        // Processes that start programs without owning them: walking up the parent chain stops below them.
        private static readonly HashSet<string> Boundaries = Set("system", "registry", "smss", "csrss", "wininit", "winlogon",
            "services", "lsass", "svchost", "explorer", "sihost", "userinit", "windowsterminal", "taskhostw", "runtimebroker",
            "dllhost", "wmiprvse", "applicationframehost", "shellexperiencehost", "startmenuexperiencehost", "searchhost");
        private static readonly HashSet<string> Shells = Set("cmd", "powershell", "pwsh", "bash", "sh", "zsh", "dash", "fish",
            "nohup", "env", "mintty", "wsl", "busybox");
        private static readonly HashSet<string> Runtimes = Set("node", "bun", "deno", "python", "pythonw", "py", "uv",
            "java", "javaw", "dotnet", "ruby", "perl", "php");
        private static readonly HashSet<string> Helpers = Set("conhost", "openconsole", "msedgewebview2", "crashpad_handler",
            "git", "rg", "ssh");
        private static readonly HashSet<string> ModelServers = Set("llama-server", "llama-cli", "lms", "llmster", "lm studio",
            "jan", "msty", "gpt4all", "localai");
        // Windows processes whose path can't be read without elevation.
        private static readonly HashSet<string> WindowsNames = Set("idle", "secure system", "memory compression", "lsaiso",
            "dwm", "fontdrvhost", "spoolsv", "searchindexer", "audiodg", "wudfhost", "sgrmbroker", "securityhealthservice",
            "smartscreen", "dashost", "wlanext", "lsm", "unsecapp", "ctfmon", "textinputhost");
        private static readonly HashSet<string> ScriptExts = Set(".py", ".js", ".mjs", ".cjs", ".ts", ".mts", ".tsx",
            ".rb", ".pl", ".php", ".ps1", ".jar");
        private static readonly Dictionary<string, string> Descriptions = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        private static readonly Dictionary<string, bool> WindowsProducts = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        private static readonly string WinDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows).TrimEnd('\\');

        private static bool Has(string text, string part)
        {
            return text != null && text.IndexOf(part, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        // Only these get their command line and working directory read.
        public static bool NeedsDetails(string b)
        {
            return Runtimes.Contains(b) || Shells.Contains(b) || ModelServers.Contains(b) || b == "claude"
                || b.StartsWith("ollama", StringComparison.Ordinal) || b.StartsWith("koboldcpp", StringComparison.Ordinal);
        }

        public static ProcKind KindOf(string b, string cmd)
        {
            if (b == "claude") return ProcKind.Claude;
            if (b.StartsWith("ollama", StringComparison.Ordinal)) return ProcKind.Ollama;
            if (ModelServers.Contains(b) || b.StartsWith("koboldcpp", StringComparison.Ordinal)) return ProcKind.ModelServer;
            if (Runtimes.Contains(b))
            {
                if (Has(cmd, "claude-code")) return ProcKind.Claude;
                if (Has(cmd, "vllm") || Has(cmd, "llama_cpp.server") || Has(cmd, "sglang")) return ProcKind.ModelServer;
                return ProcKind.Runtime;
            }
            if (Shells.Contains(b)) return ProcKind.Shell;
            if (Helpers.Contains(b)) return ProcKind.Helper;
            if (Boundaries.Contains(b)) return ProcKind.Boundary;
            return ProcKind.App;
        }

        public static string Friendly(ProcInfo p)
        {
            switch (p.Base)
            {
                case "node": return "Node";
                case "bun": return "Bun";
                case "deno": return "Deno";
                case "python": case "pythonw": case "py": case "uv": return Has(p.CommandLine, "vllm") ? "vLLM" : "Python";
                case "java": case "javaw": return "Java";
                case "dotnet": return ".NET";
                case "ruby": return "Ruby";
                case "perl": return "Perl";
                case "php": return "PHP";
                case "cmd": return "Command Prompt";
                case "powershell": case "pwsh": return "PowerShell";
                case "llama-server": case "llama-cli": return "llama.cpp";
                case "lms": case "llmster": case "lm studio": return "LM Studio";
            }
            if (p.Base.StartsWith("koboldcpp", StringComparison.Ordinal)) return "KoboldCpp";
            return Description(p.ExePath) ?? StripExe(p.Name);
        }

        public static string StripExe(string name)
        {
            return name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? name.Substring(0, name.Length - 4) : name;
        }

        private const string WindowsProduct = "Microsoft Windows Operating System";

        // The exe's description, else its product name; skipped when either is just the file name.
        public static string Description(string exe)
        {
            if (exe == null) return null;
            string d;
            if (Descriptions.TryGetValue(exe, out d)) return d;
            try
            {
                var info = System.Diagnostics.FileVersionInfo.GetVersionInfo(exe);
                d = Clean(info.FileDescription) ?? Clean(info.ProductName);
                // Store apps such as "WhatsApp.Root.exe" describe themselves by file name: keep the part before the dot.
                string bare = StripExe(System.IO.Path.GetFileName(exe));
                int dot = bare.IndexOf('.');
                if ((d == null || d.Equals(bare, StringComparison.OrdinalIgnoreCase)) && dot >= 3) d = bare.Substring(0, dot);
            }
            catch { d = null; }
            Descriptions[exe] = d;
            return d;
        }

        private static string Clean(string s)
        {
            if (s == null) return null;
            s = s.Replace("®", "").Replace("™", "").Trim();
            if (s.Length == 0 || s.IndexOf('\\') >= 0 || s == WindowsProduct) return null;
            return s.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? null : s;
        }

        public static bool IsWindows(ProcInfo p)
        {
            if (p.Pid <= 4) return true;
            if (p.ExePath == null) return WindowsNames.Contains(p.Base) || Boundaries.Contains(p.Base);
            if (p.ExePath.StartsWith(WinDir + "\\", StringComparison.OrdinalIgnoreCase)) return true;
            // Windows parts shipped as Store packages, e.g. Widgets.
            bool windows;
            if (WindowsProducts.TryGetValue(p.ExePath, out windows)) return windows;
            try
            {
                string product = System.Diagnostics.FileVersionInfo.GetVersionInfo(p.ExePath).ProductName;
                windows = product != null && product.Replace("®", "").Trim() == WindowsProduct;
            }
            catch { windows = false; }
            WindowsProducts[p.ExePath] = windows;
            return windows;
        }

        public static string Known(string b)
        {
            if (b == "dwm") return "Windows desktop (dwm)";
            if (b.StartsWith("vmmem", StringComparison.Ordinal)) return "WSL & virtual machines";
            if (b == "msmpeng" || b == "nissrv" || b == "mpdefendercoreservice") return "Microsoft Defender";
            return null;
        }

        // Default ports of local AI servers, for processes we can't open and that didn't answer a probe.
        public static string KnownPort(List<ProcInfo> members)
        {
            foreach (ProcInfo m in members)
                foreach (string ep in m.Endpoints)
                {
                    if (ep.EndsWith(":8188", StringComparison.Ordinal)) return "ComfyUI";
                    if (ep.EndsWith(":11434", StringComparison.Ordinal)) return "Ollama";
                    if (ep.EndsWith(":1234", StringComparison.Ordinal)) return "LM Studio";
                }
            return null;
        }

        // The project a process works in: its working directory, else the folder holding its venv, else its script.
        public static string Folder(ProcInfo p)
        {
            string d = ProjectDir(p.Cwd);
            if (d != null) return d;
            if (p.ExePath != null)
            {
                foreach (string venv in new[] { "\\venv\\", "\\.venv\\" })
                {
                    int at = p.ExePath.IndexOf(venv, StringComparison.OrdinalIgnoreCase);
                    if (at > 0)
                    {
                        d = ProjectDir(p.ExePath.Substring(0, at));
                        if (d != null) return d;
                    }
                }
            }
            return Script(p.CommandLine);
        }

        private static string ProjectDir(string dir)
        {
            if (string.IsNullOrEmpty(dir)) return null;
            dir = dir.TrimEnd('\\', '/');
            if (dir.Length <= 2) return null; // drive root
            if (dir.Equals(WinDir, StringComparison.OrdinalIgnoreCase)
                || dir.StartsWith(WinDir + "\\", StringComparison.OrdinalIgnoreCase)) return null;
            foreach (Environment.SpecialFolder f in new[] { Environment.SpecialFolder.UserProfile, Environment.SpecialFolder.ProgramFiles,
                Environment.SpecialFolder.ProgramFilesX86, Environment.SpecialFolder.CommonApplicationData })
                if (dir.Equals(Environment.GetFolderPath(f).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)) return null;
            int slash = dir.LastIndexOfAny(new[] { '\\', '/' });
            string name = slash >= 0 ? dir.Substring(slash + 1) : dir;
            return name.Length == 0 ? null : name;
        }

        // The script a runtime runs: "node bin/serve.mjs" gives "serve.mjs", "python -m pkg" gives "pkg".
        public static string Script(string cmd)
        {
            List<string> args = SplitArgs(cmd);
            for (int n = 1; n < args.Count; n++)
            {
                string a = args[n];
                if (a == "-m" && n + 1 < args.Count) return args[n + 1];
                if (a.StartsWith("-", StringComparison.Ordinal)) continue;
                int slash = a.LastIndexOfAny(new[] { '\\', '/' });
                string file = slash >= 0 ? a.Substring(slash + 1) : a;
                int dot = file.LastIndexOf('.');
                if (dot > 0 && ScriptExts.Contains(file.Substring(dot))) return file;
            }
            return null;
        }

        // The model file a server was started with: "-m", "--model" or any .gguf argument.
        public static string ModelArg(string b, string cmd)
        {
            List<string> args = SplitArgs(cmd);
            bool python = b.StartsWith("python", StringComparison.Ordinal) || b == "py" || b == "uv";
            for (int n = 1; n < args.Count; n++)
            {
                string a = args[n], v = null;
                if (((a == "-m" && !python) || a == "--model" || a == "--model-path" || a == "--model_path") && n + 1 < args.Count) v = args[n + 1];
                else if (a.StartsWith("--model=", StringComparison.Ordinal)) v = a.Substring(8);
                else if (a.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase)) v = a;
                if (v == null) continue;
                string m = ModelName(v);
                if (m != null) return m;
            }
            return null;
        }

        // "C:\models\Qwen3-32B-Q4_K_M.gguf" gives "Qwen3-32B-Q4_K_M"; "qwen/qwen3-32b" gives "qwen3-32b".
        public static string ModelName(string v)
        {
            v = v.Trim().TrimEnd('\\', '/');
            int slash = v.LastIndexOfAny(new[] { '\\', '/' });
            if (slash >= 0) v = v.Substring(slash + 1);
            foreach (string ext in new[] { ".gguf", ".safetensors", ".bin", ".ggml" })
                if (v.EndsWith(ext, StringComparison.OrdinalIgnoreCase)) v = v.Substring(0, v.Length - ext.Length);
            if (v.EndsWith(":latest", StringComparison.OrdinalIgnoreCase)) v = v.Substring(0, v.Length - 7);
            if (v.Length == 0 || v.StartsWith("sha256", StringComparison.OrdinalIgnoreCase)) return null;
            return v;
        }

        public static string JoinModels(List<string> models)
        {
            var names = new List<string>();
            foreach (string m in models)
            {
                string n = ModelName(m) ?? m;
                if (!names.Contains(n)) names.Add(n);
            }
            if (names.Count == 0) return "";
            string s = names[0];
            if (names.Count > 1) s += ", " + names[1];
            if (names.Count > 2) s += " +" + (names.Count - 2).ToString(CultureInfo.InvariantCulture);
            return s;
        }

        public static List<string> SplitArgs(string cmd)
        {
            var list = new List<string>();
            if (string.IsNullOrEmpty(cmd)) return list;
            var sb = new StringBuilder();
            bool quoted = false, any = false;
            foreach (char c in cmd)
            {
                if (c == '"') { quoted = !quoted; any = true; continue; }
                if (char.IsWhiteSpace(c) && !quoted)
                {
                    if (any || sb.Length > 0) { list.Add(sb.ToString()); sb.Length = 0; any = false; }
                    continue;
                }
                sb.Append(c);
            }
            if (any || sb.Length > 0) list.Add(sb.ToString());
            return list;
        }
    }

    // Reads another process's command line and working directory (x64 offsets; same user, or not protected).
    internal static class ProcessText
    {
        public static string CommandLine(IntPtr h)
        {
            int len;
            Native.NtQueryInformationProcess(h, 60, IntPtr.Zero, 0, out len); // ProcessCommandLineInformation
            if (len <= 16 || len > (1 << 20)) return null;
            IntPtr buf = Marshal.AllocHGlobal(len);
            try
            {
                if (Native.NtQueryInformationProcess(h, 60, buf, len, out len) != 0) return null;
                int bytes = (ushort)Marshal.ReadInt16(buf, 0);
                IntPtr text = Marshal.ReadIntPtr(buf, 8);
                return bytes > 0 && text != IntPtr.Zero ? Marshal.PtrToStringUni(text, bytes / 2) : null;
            }
            finally { Marshal.FreeHGlobal(buf); }
        }

        public static string Cwd(IntPtr h)
        {
            bool wow;
            if (Native.IsWow64Process(h, out wow) && wow) return null; // 32-bit process: different layout
            IntPtr pbi = Marshal.AllocHGlobal(48), tmp = Marshal.AllocHGlobal(16);
            try
            {
                int ret;
                // PROCESS_BASIC_INFORMATION: PebBaseAddress @8. PEB: ProcessParameters @0x20.
                // RTL_USER_PROCESS_PARAMETERS: CurrentDirectory.DosPath (UNICODE_STRING) @0x38: Length @0, Buffer @8.
                if (Native.NtQueryInformationProcess(h, 0, pbi, 48, out ret) != 0) return null;
                IntPtr peb = Marshal.ReadIntPtr(pbi, 8);
                if (peb == IntPtr.Zero || !Read(h, IntPtr.Add(peb, 0x20), tmp, 8)) return null;
                IntPtr parameters = Marshal.ReadIntPtr(tmp);
                if (parameters == IntPtr.Zero || !Read(h, IntPtr.Add(parameters, 0x38), tmp, 16)) return null;
                int bytes = (ushort)Marshal.ReadInt16(tmp, 0);
                IntPtr text = Marshal.ReadIntPtr(tmp, 8);
                if (bytes <= 0 || bytes > 4096 || text == IntPtr.Zero) return null;
                IntPtr str = Marshal.AllocHGlobal(bytes);
                try { return Read(h, text, str, bytes) ? Marshal.PtrToStringUni(str, bytes / 2) : null; }
                finally { Marshal.FreeHGlobal(str); }
            }
            finally
            {
                Marshal.FreeHGlobal(pbi);
                Marshal.FreeHGlobal(tmp);
            }
        }

        private static bool Read(IntPtr h, IntPtr address, IntPtr buffer, int size)
        {
            IntPtr read;
            return Native.ReadProcessMemory(h, address, buffer, new IntPtr(size), out read) && read.ToInt64() == size;
        }
    }

    // Scans all processes, adds their GPU memory, groups them into apps and names each app.
    internal sealed class ProcessMonitor : IDisposable
    {
        private const double MB = 1024.0 * 1024.0;
        private const double GB = 1024.0 * MB;
        private string _luidTag;
        private readonly Dictionary<long, ProcInfo> _procs = new Dictionary<long, ProcInfo>();
        private readonly Probes _probes = new Probes();
        private IntPtr _buf, _query, _gpuDed, _gpuShr;
        private int _bufSize = 1 << 20, _scan;
        private DateTime _portsAt = DateTime.MinValue;
        private Dictionary<ProcInfo, ProcInfo> _roots = new Dictionary<ProcInfo, ProcInfo>();
        private Dictionary<ProcInfo, string> _labels = new Dictionary<ProcInfo, string>();

        public ProcessMonitor(string luidTag, bool synchronous)
        {
            _luidTag = luidTag;
            _probes.Synchronous = synchronous;
            if (Native.PdhOpenQueryW(null, IntPtr.Zero, out _query) == 0)
            {
                _gpuDed = Add(@"\GPU Process Memory(*)\Dedicated Usage");
                _gpuShr = Add(@"\GPU Process Memory(*)\Shared Usage");
            }
        }

        // Follows the Sampler's LUID, which changes after a driver update or reset.
        public string LuidTag
        {
            get { return _luidTag; }
            set { _luidTag = value; }
        }

        private IntPtr Add(string path)
        {
            IntPtr h;
            return Native.PdhAddEnglishCounterW(_query, path, IntPtr.Zero, out h) == 0 ? h : IntPtr.Zero;
        }

        public void Dispose()
        {
            if (_query != IntPtr.Zero) { Native.PdhCloseQuery(_query); _query = IntPtr.Zero; }
            if (_buf != IntPtr.Zero) { Marshal.FreeHGlobal(_buf); _buf = IntPtr.Zero; }
            _procs.Clear();
        }

        // Every app, biggest first.
        public List<AppRow> Refresh()
        {
            _scan++;
            Scan();
            ReadGpu();
            if ((DateTime.UtcNow - _portsAt).TotalSeconds >= 10)
            {
                ReadPorts();
                _portsAt = DateTime.UtcNow;
            }

            var groups = new Dictionary<ProcInfo, List<ProcInfo>>();
            _roots = new Dictionary<ProcInfo, ProcInfo>();
            foreach (ProcInfo p in _procs.Values)
            {
                ProcInfo root = FindRoot(p);
                _roots[p] = root;
                List<ProcInfo> members;
                if (!groups.TryGetValue(root, out members)) { members = new List<ProcInfo>(); groups[root] = members; }
                members.Add(p);
            }

            // Ask local servers what they are. Answers arrive by a later refresh (in --dump, at once).
            var asked = new HashSet<string>();
            foreach (var g in groups)
            {
                if (!WantsProbe(g.Key, g.Value)) continue;
                int count = 0;
                foreach (ProcInfo m in g.Value)
                    foreach (string ep in m.Endpoints)
                    {
                        if (count++ >= 4) break;
                        string key = m.Key + "@" + ep;
                        asked.Add(key);
                        _probes.Request(key, ep);
                    }
            }
            _probes.Keep(asked);

            List<Part> ollama = OllamaParts(groups);
            _labels = new Dictionary<ProcInfo, string>();
            var rows = new Dictionary<string, AppRow>();
            foreach (var g in groups)
            {
                List<Part> parts = g.Key.Kind == ProcKind.Ollama ? ollama : new List<Part> { new Part(Label(g.Key, g.Value), 1, 1) };
                double ram = 0, gpu = 0, shared = 0;
                foreach (ProcInfo m in g.Value) { ram += m.Ram; gpu += m.Gpu; shared += m.GpuShr; }
                var names = new List<string>();
                for (int n = 0; n < parts.Count; n++)
                {
                    Part part = parts[n];
                    names.Add(part.Label);
                    AppRow row;
                    if (!rows.TryGetValue(part.Label, out row)) { row = new AppRow(); row.Label = part.Label; rows[part.Label] = row; }
                    row.Ram += ram * part.RamShare;
                    row.Gpu += gpu * part.GpuShare;
                    row.GpuShared += shared * part.GpuShare;
                    if (n == 0) row.Processes += g.Value.Count;
                }
                _labels[g.Key] = string.Join(" + ", names.ToArray());
            }
            var list = new List<AppRow>(rows.Values);
            list.Sort(delegate(AppRow a, AppRow b) { return b.Size.CompareTo(a.Size); });
            return list;
        }

        // SYSTEM_PROCESS_INFORMATION (x64): NextEntryOffset @0x00, WorkingSetPrivateSize @0x08, CreateTime @0x20,
        // ImageName @0x38 (Length @0x38, Buffer @0x40), UniqueProcessId @0x50, InheritedFromUniqueProcessId @0x58,
        // SessionId @0x64, WorkingSetSize @0x90, PagefileUsage (private bytes) @0xB8.
        private void Scan()
        {
            for (int attempt = 0; ; attempt++)
            {
                if (_buf == IntPtr.Zero) _buf = Marshal.AllocHGlobal(_bufSize);
                int needed;
                int status = Native.NtQuerySystemInformation(5, _buf, _bufSize, out needed);
                if (status == 0) break;
                if (status != Native.STATUS_INFO_LENGTH_MISMATCH || attempt >= 4) return;
                Marshal.FreeHGlobal(_buf);
                _buf = IntPtr.Zero;
                _bufSize = Math.Max(needed, _bufSize) + (256 << 10);
            }
            int offset = 0;
            while (true)
            {
                IntPtr e = IntPtr.Add(_buf, offset);
                long pid = Marshal.ReadIntPtr(e, 0x50).ToInt64();
                long created = Marshal.ReadInt64(e, 0x20);
                ProcInfo p;
                if (!_procs.TryGetValue(pid, out p) || p.CreateTime != created)
                {
                    p = new ProcInfo();
                    p.Pid = pid;
                    p.CreateTime = created;
                    int len = (ushort)Marshal.ReadInt16(e, 0x38);
                    IntPtr name = Marshal.ReadIntPtr(e, 0x40);
                    p.Name = pid == 0 ? "Idle" : (len > 0 && name != IntPtr.Zero ? Marshal.PtrToStringUni(name, len / 2) : "pid " + pid);
                    p.Base = Names.StripExe(p.Name).ToLowerInvariant();
                    p.ParentPid = Marshal.ReadIntPtr(e, 0x58).ToInt64();
                    p.Session = Marshal.ReadInt32(e, 0x64);
                    Identify(p);
                    _procs[pid] = p;
                }
                p.PrivateWs = Marshal.ReadInt64(e, 0x08);
                p.WorkingSet = Marshal.ReadInt64(e, 0x90);
                p.PrivateBytes = Marshal.ReadInt64(e, 0xB8);
                p.GpuDed = p.GpuShr = 0;
                p.Scan = _scan;
                int next = Marshal.ReadInt32(e, 0);
                if (next == 0) break;
                offset += next;
            }
            var gone = new List<long>();
            foreach (var kv in _procs) if (kv.Value.Scan != _scan) gone.Add(kv.Key);
            foreach (long pid in gone) _procs.Remove(pid);
        }

        private static void Identify(ProcInfo p)
        {
            bool details = Names.NeedsDetails(p.Base);
            if (p.Pid > 4)
            {
                IntPtr h = Native.OpenProcess(Native.PROCESS_QUERY_LIMITED_INFORMATION | (details ? Native.PROCESS_VM_READ : 0), false, (int)p.Pid);
                if (h == IntPtr.Zero && details) h = Native.OpenProcess(Native.PROCESS_QUERY_LIMITED_INFORMATION, false, (int)p.Pid);
                if (h != IntPtr.Zero)
                {
                    try
                    {
                        p.Accessible = true;
                        var sb = new StringBuilder(1024);
                        int size = sb.Capacity;
                        if (Native.QueryFullProcessImageNameW(h, 0, sb, ref size)) p.ExePath = sb.ToString(0, size);
                        if (details)
                        {
                            p.CommandLine = ProcessText.CommandLine(h);
                            p.Cwd = ProcessText.Cwd(h);
                        }
                    }
                    finally { Native.CloseHandle(h); }
                }
            }
            p.Kind = Names.KindOf(p.Base, p.CommandLine);
            p.ModelFile = Names.ModelArg(p.Base, p.CommandLine);
        }

        // Instances look like "pid_11240_luid_0x00000000_0x00014c47_phys_0".
        private void ReadGpu()
        {
            if (_query == IntPtr.Zero) return;
            Native.PdhCollectQueryData(_query);
            AddGpu(Sampler.ReadArray(_gpuDed), true);
            AddGpu(Sampler.ReadArray(_gpuShr), false);
        }

        private void AddGpu(List<KeyValuePair<string, double>> items, bool dedicated)
        {
            foreach (var kv in items)
            {
                if (_luidTag != null && kv.Key.IndexOf(_luidTag, StringComparison.OrdinalIgnoreCase) < 0) continue;
                if (!kv.Key.StartsWith("pid_", StringComparison.OrdinalIgnoreCase)) continue;
                int end = kv.Key.IndexOf('_', 4);
                long pid;
                ProcInfo p;
                if (end <= 4 || !long.TryParse(kv.Key.Substring(4, end - 4), NumberStyles.None, CultureInfo.InvariantCulture, out pid)) continue;
                if (!_procs.TryGetValue(pid, out p)) continue;
                if (dedicated) p.GpuDed += kv.Value; else p.GpuShr += kv.Value;
            }
        }

        // Listening TCP ports, kept only where a loopback request can reach them.
        private void ReadPorts()
        {
            foreach (ProcInfo p in _procs.Values) p.Endpoints.Clear();
            ReadPorts(2);  // IPv4
            ReadPorts(23); // IPv6
        }

        private void ReadPorts(int af)
        {
            const int TCP_TABLE_OWNER_PID_LISTENER = 3;
            int size = 0;
            Native.GetExtendedTcpTable(IntPtr.Zero, ref size, false, af, TCP_TABLE_OWNER_PID_LISTENER, 0);
            if (size <= 0) return;
            size += 4096;
            IntPtr buf = Marshal.AllocHGlobal(size);
            try
            {
                if (Native.GetExtendedTcpTable(buf, ref size, false, af, TCP_TABLE_OWNER_PID_LISTENER, 0) != 0) return;
                int count = Marshal.ReadInt32(buf);
                for (int n = 0; n < count; n++)
                {
                    string host;
                    int port;
                    long pid;
                    if (af == 2)
                    {
                        // MIB_TCPROW_OWNER_PID: state, local addr @4, local port @8, ..., pid @20; 24 bytes.
                        IntPtr row = IntPtr.Add(buf, 4 + n * 24);
                        uint addr = (uint)Marshal.ReadInt32(row, 4);
                        if (addr != 0 && addr != 0x0100007F) continue; // 0.0.0.0 or 127.0.0.1
                        port = Port(Marshal.ReadInt32(row, 8));
                        pid = (uint)Marshal.ReadInt32(row, 20);
                        host = "127.0.0.1";
                    }
                    else
                    {
                        // MIB_TCP6ROW_OWNER_PID: local addr[16] @0, scope @16, local port @20, ..., pid @52; 56 bytes.
                        IntPtr row = IntPtr.Add(buf, 4 + n * 56);
                        bool any = true, loopback = true;
                        for (int b = 0; b < 16; b++)
                        {
                            byte v = Marshal.ReadByte(row, b);
                            if (v != 0) any = false;
                            if (v != (b == 15 ? 1 : 0)) loopback = false;
                        }
                        if (!any && !loopback) continue;
                        port = Port(Marshal.ReadInt32(row, 20));
                        pid = (uint)Marshal.ReadInt32(row, 52);
                        host = "[::1]";
                    }
                    ProcInfo p;
                    if (!_procs.TryGetValue(pid, out p)) continue;
                    string suffix = ":" + port.ToString(CultureInfo.InvariantCulture);
                    bool seen = false;
                    foreach (string ep in p.Endpoints) if (ep.EndsWith(suffix, StringComparison.Ordinal)) seen = true;
                    if (!seen) p.Endpoints.Add(host + suffix);
                }
            }
            finally { Marshal.FreeHGlobal(buf); }
        }

        private static int Port(int raw)
        {
            return ((raw & 0xFF) << 8) | ((raw >> 8) & 0xFF);
        }

        private ProcInfo Parent(ProcInfo p)
        {
            ProcInfo parent;
            if (p.Pid <= 4 || !_procs.TryGetValue(p.ParentPid, out parent) || parent == p) return null;
            // A parent ID can be reused after the parent exits; the real parent started first.
            return parent.CreateTime <= p.CreateTime ? parent : null;
        }

        private static bool IsSticky(ProcInfo p)
        {
            return p.Kind == ProcKind.Claude || p.Kind == ProcKind.Ollama || p.Kind == ProcKind.ModelServer;
        }

        // Whether a child process counts as part of its parent's app.
        private static bool Attaches(ProcInfo child, ProcInfo parent)
        {
            if (parent.Kind == ProcKind.Boundary) return false;
            if (IsSticky(parent)) return true;             // Claude Code or a model server: everything it starts
            if (child.Base == parent.Base) return true;    // Chrome, Cursor and other multi-process apps
            if (child.Kind == ProcKind.Shell) return parent.Kind == ProcKind.Shell;
            return child.Kind == ProcKind.Runtime || child.Kind == ProcKind.Helper; // e.g. an editor's language servers
        }

        // The app a process belongs to: walk up while children attach, then take the topmost process that isn't a shell.
        private ProcInfo FindRoot(ProcInfo p)
        {
            var path = new List<ProcInfo>();
            path.Add(p);
            ProcInfo cur = p;
            while (!IsSticky(cur) && path.Count < 64)
            {
                ProcInfo parent = Parent(cur);
                if (parent == null || !Attaches(cur, parent)) break;
                cur = parent;
                path.Add(cur);
            }
            for (int n = path.Count - 1; n >= 0; n--)
                if (path[n].Kind != ProcKind.Shell) return path[n];
            return cur;
        }

        private static bool WantsProbe(ProcInfo root, List<ProcInfo> members)
        {
            if (root.Kind == ProcKind.Ollama || root.Kind == ProcKind.ModelServer) return true;
            if (root.Kind == ProcKind.Claude || root.Kind == ProcKind.Boundary) return false;
            if (root.Kind != ProcKind.Runtime && root.Kind != ProcKind.Shell && root.Accessible) return false;
            double ram = 0, gpu = 0;
            foreach (ProcInfo m in members) { ram += m.Ram; gpu += m.Gpu; }
            return Math.Max(ram, gpu) >= GB;
        }

        private ProbeResult BestProbe(List<ProcInfo> members)
        {
            ProbeResult best = null;
            foreach (ProcInfo m in members)
                foreach (string ep in m.Endpoints)
                {
                    ProbeResult r = _probes.Get(m.Key + "@" + ep);
                    if (r != null && (best == null || r.Type > best.Type)) best = r;
                }
            return best;
        }

        // A share of one app's memory shown as its own row.
        private struct Part
        {
            public readonly string Label;
            public readonly double RamShare, GpuShare;
            public Part(string label, double ramShare, double gpuShare) { Label = label; RamShare = ramShare; GpuShare = gpuShare; }
        }

        // One row per loaded Ollama model. Ollama doesn't say which runner process holds which model,
        // so the measured memory is split by the sizes Ollama reports: GPU by each model's VRAM size, RAM by the rest.
        private List<Part> OllamaParts(Dictionary<ProcInfo, List<ProcInfo>> groups)
        {
            var parts = new List<Part>();
            ProbeResult r = null;
            foreach (var g in groups)
            {
                if (g.Key.Kind != ProcKind.Ollama) continue;
                ProbeResult p = BestProbe(g.Value);
                if (p != null && p.Type == ProbeType.Ollama) { r = p; break; }
            }
            if (r == null) { parts.Add(new Part("Ollama", 1, 1)); return parts; }
            if (r.Models.Count == 0) { parts.Add(new Part("Ollama (no model loaded)", 1, 1)); return parts; }
            double size = 0, vram = 0;
            for (int n = 0; n < r.Models.Count; n++) { size += r.Sizes[n]; vram += r.VramSizes[n]; }
            double cpu = size - vram;
            int count = r.Models.Count;
            for (int n = 0; n < count; n++)
            {
                double even = size > 0 ? r.Sizes[n] / size : 1.0 / count;
                double ramShare = cpu > 0 ? (r.Sizes[n] - r.VramSizes[n]) / cpu : even;
                double gpuShare = vram > 0 ? r.VramSizes[n] / vram : even;
                parts.Add(new Part("Ollama · " + (Names.ModelName(r.Models[n]) ?? r.Models[n]), ramShare, gpuShare));
            }
            return parts;
        }

        // First rule that gives a name wins.
        private string Label(ProcInfo root, List<ProcInfo> members)
        {
            if (root.Kind == ProcKind.Claude)
            {
                string folder = Names.Folder(root);
                return folder == null ? "Claude Code" : "Claude Code · " + folder;
            }
            ProbeResult probe = BestProbe(members);
            if (probe != null && probe.Type == ProbeType.Models)
                return (probe.Server ?? Names.Friendly(root))
                    + (probe.Models.Count == 0 ? " (no model loaded)" : " · " + Names.JoinModels(probe.Models));
            foreach (ProcInfo m in members)
                if (m.ModelFile != null) return Names.Friendly(root) + " · " + m.ModelFile;
            if (probe != null && probe.Type == ProbeType.ComfyUI) return "ComfyUI";
            if (root.Kind == ProcKind.Runtime || root.Kind == ProcKind.Shell)
            {
                string folder = Names.Folder(root);
                if (folder != null) return Names.Friendly(root) + " · " + folder;
            }
            if (probe != null && probe.Type == ProbeType.Title) return probe.App;
            string name = Names.KnownPort(members) ?? Names.Known(root.Base);
            if (name != null) return name;
            if (Names.IsWindows(root)) return "Windows & services";
            name = Names.Friendly(root);
            return root.Accessible || root.Session != 0 ? name : name + " (service)";
        }

        // RAM Windows uses outside any process's working set, from its own counters (--dump only).
        private static double KernelAndCache()
        {
            IntPtr query;
            if (Native.PdhOpenQueryW(null, IntPtr.Zero, out query) != 0) return -1;
            try
            {
                var counters = new List<IntPtr>();
                foreach (string path in new[] { @"\Memory\Pool Nonpaged Bytes", @"\Memory\Pool Paged Resident Bytes",
                    @"\Memory\System Driver Resident Bytes", @"\Memory\System Code Resident Bytes",
                    @"\Memory\System Cache Resident Bytes", @"\Memory\Modified Page List Bytes" })
                {
                    IntPtr h;
                    if (Native.PdhAddEnglishCounterW(query, path, IntPtr.Zero, out h) == 0) counters.Add(h);
                }
                Native.PdhCollectQueryData(query);
                double sum = 0;
                foreach (IntPtr h in counters)
                {
                    Native.PDH_FMT_COUNTERVALUE v;
                    if (Native.PdhGetFormattedCounterValue(h, Native.PDH_FMT_DOUBLE, IntPtr.Zero, out v) == 0 && v.CStatus <= 1) sum += v.DoubleValue;
                }
                return sum;
            }
            finally { Native.PdhCloseQuery(query); }
        }

        public string Dump(List<AppRow> apps, Sample s)
        {
            CultureInfo c = CultureInfo.InvariantCulture;
            var sb = new StringBuilder();
            sb.AppendLine("--- processes (MB): pid parent root name ram(private ws + mapped beyond 256 MB) gpu_ded gpu_shr ws private access kind ports | app ---");
            var list = new List<ProcInfo>(_procs.Values);
            list.Sort(delegate(ProcInfo a, ProcInfo b)
            {
                int k = string.CompareOrdinal(_labels[_roots[a]], _labels[_roots[b]]);
                return k != 0 ? k : b.Ram.CompareTo(a.Ram);
            });
            double ram = 0, ded = 0, shr = 0;
            foreach (ProcInfo p in list)
            {
                ram += p.Ram;
                ded += p.GpuDed;
                shr += p.GpuShr;
                sb.AppendLine(string.Format(c, "{0,6} {1,6} {2,6} {3,-30} {4,7:0} {5,7:0} {6,7:0} {7,7:0} {8,7:0} {9,-8} {10,-11} {11} | {12}",
                    p.Pid, p.ParentPid, _roots[p].Pid, p.Name, p.Ram / MB, p.GpuDed / MB, p.GpuShr / MB, p.WorkingSet / MB,
                    p.PrivateBytes / MB, (p.Accessible ? "open" : "-") + (p.Cwd != null ? "+cwd" : ""), p.Kind,
                    string.Join(",", p.Endpoints.ToArray()), _labels[_roots[p]]));
            }
            sb.AppendLine("--- apps ---");
            foreach (AppRow a in apps)
                sb.AppendLine(string.Format(c, "{0,-44} ram={1,8:0} MB  gpu={2,8:0} MB  processes={3}", a.Label, a.Ram / MB, a.Gpu / MB, a.Processes));
            sb.AppendLine("--- totals (MB) ---");
            sb.AppendLine(string.Format(c, "sum_ram           = {0:0}  (ram_used {1:0})", ram / MB, s.RamUsed / MB));
            sb.AppendLine(string.Format(c, "sum_gpu_dedicated = {0:0}  (vram_ded_used {1:0})", ded / MB, s.VramDedUsed / MB));
            sb.AppendLine(string.Format(c, "sum_gpu_shared    = {0:0}  (vram_shr_used {1:0})", shr / MB, s.VramShrUsed / MB));
            // An independent check of the remainder row, which is computed as a residual.
            sb.AppendLine(string.Format(c, "remainder         = {0:0}  (kernel pools + drivers + system cache + modified list: {1:0})",
                Math.Max(0, s.RamUsed - ram - shr) / MB, KernelAndCache() / MB));
            sb.AppendLine("--- list as displayed ---");
            foreach (PanelRow r in Panel.Build(apps, s))
                sb.AppendLine(string.Format(c, "{0,-" + (Panel.NameChars + 1) + "}{1,7}{2,7}", Panel.Fit(r.Name), Panel.Size(r.Ram), Panel.Size(r.Gpu)));
            return sb.ToString();
        }
    }

    internal enum ProbeType { None, Title, ComfyUI, Models, Ollama } // higher wins

    internal sealed class ProbeResult
    {
        public ProbeType Type;
        public string App, Server, Path;
        public readonly List<string> Models = new List<string>();
        public readonly List<double> Sizes = new List<double>(), VramSizes = new List<double>(); // Ollama: bytes per model
    }

    // Asks local web servers what they are: Ollama, ComfyUI, an OpenAI-style model server, or any page with a title.
    // Only 127.0.0.1 and [::1], GET only, no redirects, 1 s timeouts, on the thread pool.
    internal sealed class Probes
    {
        private sealed class Entry
        {
            public ProbeResult Result;
            public bool Busy;
            public DateTime Next;
        }

        private readonly Dictionary<string, Entry> _entries = new Dictionary<string, Entry>();
        private readonly object _lock = new object();
        public bool Synchronous; // --dump: answer before returning

        public void Request(string key, string hostPort)
        {
            Entry e;
            ProbeResult last;
            lock (_lock)
            {
                if (!_entries.TryGetValue(key, out e)) { e = new Entry(); _entries[key] = e; }
                if (e.Busy || DateTime.UtcNow < e.Next) return;
                e.Busy = true;
                last = e.Result;
            }
            System.Threading.WaitCallback work = delegate
            {
                ProbeResult r = null;
                try { r = Run(hostPort, last); }
                catch { }
                if (r == null) r = new ProbeResult();
                lock (_lock)
                {
                    bool keepLast = r.Type == ProbeType.None && last != null && last.Type != ProbeType.None;
                    if (!keepLast) e.Result = r; // a model server that misses one poll keeps its name
                    ProbeType t = e.Result.Type;
                    e.Next = DateTime.UtcNow + (t == ProbeType.Ollama || t == ProbeType.Models || keepLast ? TimeSpan.FromSeconds(10)
                        : t == ProbeType.None ? TimeSpan.FromSeconds(60) : TimeSpan.FromDays(3650));
                    e.Busy = false;
                }
            };
            if (Synchronous) work(null);
            else System.Threading.ThreadPool.QueueUserWorkItem(work);
        }

        public ProbeResult Get(string key)
        {
            lock (_lock)
            {
                Entry e;
                return _entries.TryGetValue(key, out e) ? e.Result : null;
            }
        }

        public void Keep(HashSet<string> keys)
        {
            lock (_lock)
            {
                var drop = new List<string>();
                foreach (string k in _entries.Keys) if (!keys.Contains(k)) drop.Add(k);
                foreach (string k in drop) _entries.Remove(k);
            }
        }

        private static ProbeResult Run(string hostPort, ProbeResult last)
        {
            string root = "http://" + hostPort;
            ProbeType known = last == null ? ProbeType.None : last.Type;
            var r = new ProbeResult();
            string body;

            if (known == ProbeType.None || known == ProbeType.Ollama)
            {
                int status = Http.Get(root + "/api/ps", out body);
                if (status < 0) return r; // nothing speaks HTTP there
                var models = Json.Get(Json.Parse(body), "models") as List<object>;
                if (status == 200 && models != null)
                {
                    r.Type = ProbeType.Ollama;
                    foreach (object m in models)
                    {
                        string name = Json.Get(m, "name") as string;
                        if (name == null) continue;
                        object size = Json.Get(m, "size"), vram = Json.Get(m, "size_vram");
                        r.Models.Add(name);
                        r.Sizes.Add(size is double ? (double)size : 0);
                        r.VramSizes.Add(vram is double ? (double)vram : 0);
                    }
                    return r;
                }
                if (known == ProbeType.Ollama) return r;
            }
            if (known == ProbeType.None
                && Http.Get(root + "/system_stats", out body) == 200
                && Json.Get(Json.Get(Json.Parse(body), "system"), "comfyui_version") != null)
            {
                r.Type = ProbeType.ComfyUI;
                return r;
            }
            if (known == ProbeType.None || (known == ProbeType.Models && last.Path == "/api/v0/models"))
            {
                // LM Studio lists every downloaded model here and marks the loaded ones.
                if (Http.Get(root + "/api/v0/models", out body) == 200)
                {
                    var data = Json.Get(Json.Parse(body), "data") as List<object>;
                    if (data != null && data.Count > 0 && Json.Get(data[0], "state") != null)
                    {
                        r.Type = ProbeType.Models;
                        r.Server = "LM Studio";
                        r.Path = "/api/v0/models";
                        foreach (object m in data)
                        {
                            string id = Json.Get(m, "id") as string;
                            if (id != null && "loaded".Equals(Json.Get(m, "state"))) r.Models.Add(id);
                        }
                        return r;
                    }
                }
                if (known == ProbeType.Models) return r;
            }
            if (known == ProbeType.None || known == ProbeType.Models)
            {
                // llama.cpp's server, vLLM and other OpenAI-style servers.
                if (Http.Get(root + "/v1/models", out body) == 200)
                {
                    var data = Json.Get(Json.Parse(body), "data") as List<object>;
                    if (data != null)
                    {
                        r.Type = ProbeType.Models;
                        r.Path = "/v1/models";
                        foreach (object m in data)
                        {
                            string id = Json.Get(m, "id") as string;
                            if (id != null) r.Models.Add(id);
                            string owner = Json.Get(m, "owned_by") as string;
                            if (owner == "llamacpp") r.Server = "llama.cpp";
                            else if (owner == "vllm") r.Server = "vLLM";
                        }
                        return r;
                    }
                }
                if (known == ProbeType.Models) return r;
            }
            if (known == ProbeType.None && Http.Get(root + "/", out body) == 200 && body != null)
            {
                Match m = Regex.Match(body, @"<title[^>]*>\s*([^<]{1,80}?)\s*</title>", RegexOptions.IgnoreCase);
                if (m.Success)
                {
                    string title = WebUtility.HtmlDecode(m.Groups[1].Value).Trim();
                    if (title.Length > 0) { r.Type = ProbeType.Title; r.App = title; }
                }
            }
            return r;
        }
    }

    // A bare HTTP/1.0 GET over a socket. HttpWebRequest would load WinHTTP, proxy detection and DNS
    // for requests that only ever go to the loopback address, and could be sent through a system proxy.
    internal static class Http
    {
        private const int Limit = 256 * 1024;

        // url is "http://127.0.0.1:port/path" or "http://[::1]:port/path". Returns the HTTP status, or -1 when nothing answered.
        public static int Get(string url, out string body)
        {
            body = null;
            try
            {
                Match u = Regex.Match(url, @"^http://(127\.0\.0\.1|\[::1\]):(\d+)(/.*)$");
                if (!u.Success) return -1;
                IPAddress ip = u.Groups[1].Value == "[::1]" ? IPAddress.IPv6Loopback : IPAddress.Loopback;
                int port = int.Parse(u.Groups[2].Value, CultureInfo.InvariantCulture);
                using (var client = new System.Net.Sockets.TcpClient(ip.AddressFamily))
                {
                    IAsyncResult connect = client.BeginConnect(ip, port, null, null);
                    if (!connect.AsyncWaitHandle.WaitOne(1000)) return -1;
                    client.EndConnect(connect);
                    client.SendTimeout = 1000;
                    client.ReceiveTimeout = 1000;
                    var stream = client.GetStream();
                    byte[] request = Encoding.ASCII.GetBytes("GET " + u.Groups[3].Value + " HTTP/1.0\r\nHost: " + u.Groups[1].Value + ":" + port
                        + "\r\nUser-Agent: ResourceOverlay\r\nAccept: */*\r\nConnection: close\r\n\r\n");
                    stream.Write(request, 0, request.Length);
                    var ms = new MemoryStream();
                    var buf = new byte[8192];
                    int n;
                    try
                    {
                        while (ms.Length < Limit && (n = stream.Read(buf, 0, buf.Length)) > 0) ms.Write(buf, 0, n);
                    }
                    catch (IOException) { } // a server that keeps the connection open: use what arrived
                    return Parse(ms.GetBuffer(), (int)ms.Length, out body);
                }
            }
            catch (Exception) { return -1; }
        }

        private static int Parse(byte[] data, int length, out string body)
        {
            body = null;
            string head = Encoding.ASCII.GetString(data, 0, Math.Min(length, 8192));
            int end = head.IndexOf("\r\n\r\n", StringComparison.Ordinal);
            Match status = Regex.Match(head, @"^HTTP/\d\.\d (\d{3})");
            if (end < 0 || !status.Success) return -1;
            int start = end + 4;
            if (Regex.IsMatch(head.Substring(0, end), @"(?im)^transfer-encoding:\s*chunked"))
            {
                // Servers shouldn't send chunked replies to HTTP/1.0, but some do.
                var ms = new MemoryStream();
                int at = start;
                while (at < length)
                {
                    int eol = IndexOf(data, at, length);
                    if (eol < 0) break;
                    int size;
                    string hex = Encoding.ASCII.GetString(data, at, eol - at).Split(';')[0].Trim();
                    if (!int.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out size) || size <= 0) break;
                    at = eol + 2;
                    ms.Write(data, at, Math.Min(size, length - at));
                    at += size + 2;
                }
                body = Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
            }
            else body = Encoding.UTF8.GetString(data, start, length - start);
            return int.Parse(status.Groups[1].Value, CultureInfo.InvariantCulture);
        }

        private static int IndexOf(byte[] data, int from, int length)
        {
            for (int i = from; i + 1 < length; i++) if (data[i] == '\r' && data[i + 1] == '\n') return i;
            return -1;
        }
    }

    // Just enough JSON for the probes: objects become dictionaries, arrays lists. Bad input gives null.
    internal static class Json
    {
        public static object Parse(string s)
        {
            if (s == null) return null;
            try
            {
                int i = 0;
                return Value(s, ref i, 0);
            }
            catch (Exception) { return null; }
        }

        public static object Get(object obj, string key)
        {
            var d = obj as Dictionary<string, object>;
            object v;
            return d != null && d.TryGetValue(key, out v) ? v : null;
        }

        private static void Skip(string s, ref int i)
        {
            while (i < s.Length && char.IsWhiteSpace(s[i])) i++;
        }

        private static object Value(string s, ref int i, int depth)
        {
            if (depth > 32) throw new FormatException();
            Skip(s, ref i);
            char c = s[i];
            if (c == '{')
            {
                var d = new Dictionary<string, object>();
                i++;
                Skip(s, ref i);
                if (s[i] == '}') { i++; return d; }
                while (true)
                {
                    Skip(s, ref i);
                    string k = Str(s, ref i);
                    Skip(s, ref i);
                    if (s[i++] != ':') throw new FormatException();
                    d[k] = Value(s, ref i, depth + 1);
                    Skip(s, ref i);
                    char e = s[i++];
                    if (e == '}') return d;
                    if (e != ',') throw new FormatException();
                }
            }
            if (c == '[')
            {
                var l = new List<object>();
                i++;
                Skip(s, ref i);
                if (s[i] == ']') { i++; return l; }
                while (true)
                {
                    l.Add(Value(s, ref i, depth + 1));
                    Skip(s, ref i);
                    char e = s[i++];
                    if (e == ']') return l;
                    if (e != ',') throw new FormatException();
                }
            }
            if (c == '"') return Str(s, ref i);
            if (string.CompareOrdinal(s, i, "true", 0, 4) == 0) { i += 4; return true; }
            if (string.CompareOrdinal(s, i, "false", 0, 5) == 0) { i += 5; return false; }
            if (string.CompareOrdinal(s, i, "null", 0, 4) == 0) { i += 4; return null; }
            int start = i;
            while (i < s.Length && "+-0123456789.eE".IndexOf(s[i]) >= 0) i++;
            if (i == start) throw new FormatException();
            return double.Parse(s.Substring(start, i - start), NumberStyles.Float, CultureInfo.InvariantCulture);
        }

        private static string Str(string s, ref int i)
        {
            if (s[i++] != '"') throw new FormatException();
            var sb = new StringBuilder();
            while (true)
            {
                char c = s[i++];
                if (c == '"') return sb.ToString();
                if (c != '\\') { sb.Append(c); continue; }
                char e = s[i++];
                switch (e)
                {
                    case 'n': sb.Append('\n'); break;
                    case 't': sb.Append('\t'); break;
                    case 'r': sb.Append('\r'); break;
                    case 'b': sb.Append('\b'); break;
                    case 'f': sb.Append('\f'); break;
                    case 'u':
                        sb.Append((char)int.Parse(s.Substring(i, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture));
                        i += 4;
                        break;
                    default: sb.Append(e); break;
                }
            }
        }
    }

    internal struct PanelRow
    {
        public string Name;
        public double Ram, Gpu;
        public bool Dim;
    }

    // The rows of the open list: the biggest apps, the rest, and what no process accounts for.
    internal static class Panel
    {
        public const int Apps = 8;
        public const int NameChars = 32;
        public const int Lines = 1 + Apps + 2; // header, apps, other, remainder
        public const string Remainder = "Kernel, drivers & cache";
        private const double MB = 1024.0 * 1024.0;
        private const double GB = 1024.0 * MB;

        public static List<PanelRow> Build(List<AppRow> apps, Sample s)
        {
            var rows = new List<PanelRow>();
            double ram = 0, gpu = 0, shared = 0, otherRam = 0, otherGpu = 0;
            int otherCount = 0;
            for (int n = 0; n < apps.Count; n++)
            {
                AppRow a = apps[n];
                ram += a.Ram;
                gpu += a.Gpu;
                shared += a.GpuShared;
                if (n < Apps) rows.Add(Row(a.Label, a.Ram, a.Gpu, false));
                else { otherRam += a.Ram; otherGpu += a.Gpu; otherCount += a.Processes; }
            }
            rows.Add(Row("Other (" + otherCount.ToString(CultureInfo.InvariantCulture) + " processes)", otherRam, otherGpu, true));
            // Shared GPU memory is RAM, but it sits outside every process's working set, so it is taken out here.
            // Per-process dedicated GPU memory can add up to more than the adapter's total, hence the floor at 0.
            rows.Add(Row(Remainder, Math.Max(0, s.RamUsed - ram - shared), Math.Max(0, s.VramUsed - gpu), true));
            return rows;
        }

        private static PanelRow Row(string name, double ram, double gpu, bool dim)
        {
            var r = new PanelRow();
            r.Name = name;
            r.Ram = ram;
            r.Gpu = gpu;
            r.Dim = dim;
            return r;
        }

        public static string Fit(string name)
        {
            return name.Length <= NameChars ? name : name.Substring(0, NameChars - 1) + "…";
        }

        public static string Size(double bytes)
        {
            if (bytes < MB) return "-";
            if (bytes < GB) return (bytes / MB).ToString("0", CultureInfo.InvariantCulture) + "M";
            double gb = bytes / GB;
            return gb.ToString(gb < 100 ? "0.0" : "0", CultureInfo.InvariantCulture) + "G";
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
        private readonly Brush _nameBrush = new SolidBrush(Color.FromArgb(215, 215, 215));
        private readonly Pen _rulePen = new Pen(Color.FromArgb(80, 80, 80));
        private Line[] _lines = new Line[0];
        private int _corner = Settings.Corner;
        private int _pad, _labelWidth, _lineHeight;
        private Icon _icon;

        // The memory-by-app list. Nothing is collected while it is closed.
        private ToggleForm _toggle;
        private ToolStripMenuItem _showItem;
        private ProcessMonitor _monitor;
        private List<PanelRow> _panel;
        private Sample _last;
        private bool _expanded;
        private int _ticks;
        private int _mainW, _mainH, _panelH, _mainX, _mainY, _panelY;
        private float _ramRight, _gpuRight;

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
            _last = _sampler.Read();
            _lines = Lines.Build(_last);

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

        protected override void OnLoad(EventArgs e)
        {
            base.OnLoad(e);
            // The "+" button is its own small window: the overlay itself stays click-through.
            _toggle = new ToggleForm();
            _toggle.Toggled += delegate { SetExpanded(!_expanded); };
            PlaceToggle();
            _toggle.Show(this);
        }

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
            _showItem = new ToolStripMenuItem("Show memory by app");
            _showItem.Click += delegate { SetExpanded(!_expanded); };
            menu.Items.Add(_showItem);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(position);
            menu.Items.Add(autostart);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(exit);

            _tray.Icon = _icon;
            _tray.Text = "Resource Overlay";
            _tray.ContextMenuStrip = menu;
            _tray.Visible = true;
        }

        // The five lines stay where they are; the list opens toward the middle of the screen
        // (upward in the bottom corners) and the window widens toward the middle too.
        private void LayoutWindow()
        {
            int panelW;
            using (Graphics g = CreateGraphics())
            {
                StringFormat fmt = StringFormat.GenericTypographic;
                fmt.FormatFlags |= StringFormatFlags.MeasureTrailingSpaces;
                _labelWidth = (int)Math.Ceiling(g.MeasureString("VRAM ", _font, 10000, fmt).Width);
                int valueWidth = (int)Math.Ceiling(g.MeasureString("888.8/888.8G 100%", _font, 10000, fmt).Width);
                float charWidth = g.MeasureString("0000000000", _font, 10000, fmt).Width / 10;
                _lineHeight = (int)Math.Ceiling(_font.GetHeight(g));
                _pad = Math.Max(3, _lineHeight / 4);
                _mainW = _pad * 2 + _labelWidth + valueWidth;
                _mainH = _pad * 2 + _lineHeight * 5;
                _ramRight = _pad + charWidth * (Panel.NameChars + 1 + 6);
                _gpuRight = _ramRight + charWidth * (1 + 6);
                panelW = (int)Math.Ceiling(_gpuRight) + _pad;
                _panelH = _pad * 2 + _lineHeight * Panel.Lines;
            }
            bool right = _corner == 0 || _corner == 2;
            bool top = _corner == 0 || _corner == 1;
            int w = _expanded ? Math.Max(_mainW, panelW) : _mainW;
            int h = _expanded ? _mainH + _panelH : _mainH;
            _mainX = right ? w - _mainW : 0;
            _mainY = _expanded && !top ? _panelH : 0;
            _panelY = top ? _mainH : 0;
            Size = new Size(w, h);
            Rectangle area = Screen.PrimaryScreen.WorkingArea;
            // The working area excludes the taskbar, so the bottom corners sit just above it.
            Location = new Point(
                right ? area.Right - w - Margin_ : area.Left + Margin_,
                top ? area.Top + Margin_ : area.Bottom - h - Margin_);
            PlaceToggle();
        }

        // On the right end of the CPU line, which is always short.
        private void PlaceToggle()
        {
            if (_toggle == null) return;
            int size = _lineHeight;
            _toggle.Bounds = new Rectangle(Left + _mainX + _mainW - _pad - size, Top + _mainY + _pad, size, size);
        }

        private void OnDisplayChanged(object sender, EventArgs e)
        {
            if (IsHandleCreated) BeginInvoke((MethodInvoker)LayoutWindow);
        }

        private void SetExpanded(bool expanded)
        {
            if (expanded == _expanded) return;
            _expanded = expanded;
            _showItem.Checked = expanded;
            if (_toggle != null) _toggle.Expanded = expanded;
            if (expanded)
            {
                _ticks = 0;
                RefreshPanel();
            }
            else
            {
                if (_monitor != null) _monitor.Dispose();
                _monitor = null;
                _panel = null;
            }
            LayoutWindow();
            Invalidate();
        }

        private void RefreshPanel()
        {
            try
            {
                if (_monitor == null) _monitor = new ProcessMonitor(_sampler.LuidTag, false);
                _monitor.LuidTag = _sampler.LuidTag;
                _panel = Panel.Build(_monitor.Refresh(), _last);
            }
            catch (Exception) { _panel = null; } // shown as "reading..."; --dump shows the details
        }

        private void OnTick()
        {
            _last = _sampler.Read();
            _lines = Lines.Build(_last);
            if (_expanded && ++_ticks % 2 == 0) RefreshPanel(); // the list refreshes every 2 s
            Invalidate();
            Native.SetWindowPos(Handle, Native.HWND_TOPMOST, 0, 0, 0, 0,
                Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE);
            if (_toggle != null)
                Native.SetWindowPos(_toggle.Handle, Native.HWND_TOPMOST, 0, 0, 0, 0,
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
                float x = _mainX + _pad, y = _mainY + _pad + n * _lineHeight;
                Brush brush = line.Percent >= 90 ? _hotBrush : (line.Percent >= 80 ? _warnBrush : _okBrush);
                g.DrawString(line.Label, _font, _labelBrush, x, y, fmt);
                g.DrawString(line.Value, _font, brush, x + _labelWidth, y, fmt);
            }
            if (_expanded) DrawPanel(g, fmt);
        }

        private void DrawPanel(Graphics g, StringFormat fmt)
        {
            int rule = _panelY == 0 ? _panelH : _mainH;
            g.DrawLine(_rulePen, _pad, rule, Width - _pad, rule);
            float y = _panelY + _pad;
            g.DrawString("Memory by app", _font, _labelBrush, _pad, y, fmt);
            DrawRight(g, "RAM", _labelBrush, _ramRight, y, fmt);
            DrawRight(g, "GPU", _labelBrush, _gpuRight, y, fmt);
            if (_panel == null)
            {
                g.DrawString("reading...", _font, _labelBrush, _pad, y + _lineHeight, fmt);
                return;
            }
            foreach (PanelRow r in _panel)
            {
                y += _lineHeight;
                g.DrawString(Panel.Fit(r.Name), _font, r.Dim ? _labelBrush : _nameBrush, _pad, y, fmt);
                DrawRight(g, Panel.Size(r.Ram), r.Dim ? _labelBrush : _okBrush, _ramRight, y, fmt);
                DrawRight(g, Panel.Size(r.Gpu), r.Dim ? _labelBrush : _okBrush, _gpuRight, y, fmt);
            }
        }

        private void DrawRight(Graphics g, string text, Brush brush, float right, float y, StringFormat fmt)
        {
            float w = g.MeasureString(text, _font, 10000, fmt).Width;
            g.DrawString(text, _font, brush, right - w, y, fmt);
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            SystemEvents.DisplaySettingsChanged -= OnDisplayChanged;
            _timer.Stop();
            if (_monitor != null) _monitor.Dispose();
            if (_toggle != null) _toggle.Close();
            _tray.Visible = false;
            _tray.Dispose();
            if (_icon != null) _icon.Dispose();
            base.OnFormClosed(e);
        }
    }

    // The small "+" / "-" button on the overlay's CPU line. Unlike the overlay it takes clicks,
    // but it never activates, so focus stays where it was, and it stays out of Alt-Tab.
    internal sealed class ToggleForm : Form
    {
        private readonly Pen _pen = new Pen(Color.FromArgb(120, 255, 120), 2f);
        private bool _expanded;
        public event EventHandler Toggled;

        public ToggleForm()
        {
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            TopMost = true;
            BackColor = Color.FromArgb(55, 55, 55);
            Opacity = 0.9;
            DoubleBuffered = true;
            Cursor = Cursors.Hand;
        }

        public bool Expanded
        {
            get { return _expanded; }
            set { _expanded = value; Invalidate(); }
        }

        protected override CreateParams CreateParams
        {
            get
            {
                // never activates | hidden from Alt-Tab | topmost
                CreateParams cp = base.CreateParams;
                cp.ExStyle |= 0x08000000 | 0x00000080 | 0x00000008;
                return cp;
            }
        }

        protected override bool ShowWithoutActivation { get { return true; } }

        protected override void WndProc(ref Message m)
        {
            const int WM_MOUSEACTIVATE = 0x0021, MA_NOACTIVATE = 3;
            if (m.Msg == WM_MOUSEACTIVATE) { m.Result = (IntPtr)MA_NOACTIVATE; return; }
            base.WndProc(ref m);
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (e.Button == MouseButtons.Left && Toggled != null) Toggled(this, EventArgs.Empty);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.None;
            int w = ClientSize.Width, h = ClientSize.Height, inset = Math.Max(3, w / 4);
            g.DrawLine(_pen, inset, h / 2, w - inset, h / 2);
            if (!_expanded) g.DrawLine(_pen, w / 2, inset, w / 2, h - inset);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) _pen.Dispose();
            base.Dispose(disposing);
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
                string text = sampler.Dump(s);
                using (var monitor = new ProcessMonitor(sampler.LuidTag, true))
                    text += monitor.Dump(monitor.Refresh(), s);
                File.WriteAllText(args[1], text);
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
