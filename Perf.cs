// Perf.cs - reads CPU, GPU, memory, disk and network load ten times a second into short time series.
// Everything here works without admin rights. The GPU is read through NVIDIA's NVML (part of the driver).

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Threading;

namespace DesktopFences
{
    // Samples with their time (seconds on PerfSampler.Clock). Written by the sampler, read by the drawing thread.
    class Series
    {
        const int Size = 2048; // over 3 minutes at 10 per second
        readonly double[] time = new double[Size];
        readonly float[] value = new float[Size];
        int next, count;

        public void Add(double t, float v)
        {
            lock (time)
            {
                time[next] = t; value[next] = v;
                next = (next + 1) % Size;
                if (count < Size) count++;
            }
        }

        public void Clear() { lock (time) count = next = 0; }

        public float Last { get { lock (time) return count == 0 ? 0 : value[(next + Size - 1) % Size]; } }

        // Average and highest value from time t on.
        public void Stats(double t, out float mean, out float max)
        {
            lock (time)
            {
                double sum = 0; int n = 0; max = 0;
                for (int i = 1; i <= count; i++)
                {
                    int k = (next + Size - i) % Size;
                    if (time[k] < t) break;
                    sum += value[k]; n++;
                    if (value[k] > max) max = value[k];
                }
                mean = n > 0 ? (float)(sum / n) : count > 0 ? value[(next + Size - 1) % Size] : 0;
            }
        }

        // Averages over slots of fixed length, on a fixed time raster: a slot's value never changes once it is
        // complete, so a scrolling graph does not shimmer. Fills sum/n for slots first .. first + n.Length - 1.
        public void Bin(double slot, long first, float[] sum, int[] n)
        {
            Array.Clear(sum, 0, sum.Length); Array.Clear(n, 0, n.Length);
            lock (time)
            {
                for (int i = 1; i <= count; i++)
                {
                    int k = (next + Size - i) % Size;
                    long s = (long)Math.Floor(time[k] / slot) - first;
                    if (s < 0) break;
                    if (s < n.Length) { sum[s] += value[k]; n[s]++; }
                }
            }
        }
    }

    class PerfSampler : IDisposable
    {
        public static readonly Stopwatch Clock = Stopwatch.StartNew();
        public static double Now { get { return Clock.Elapsed.TotalSeconds; } }

        public readonly Series Cpu = new Series(), Gpu = new Series(), Ram = new Series();   // percent
        public readonly Series Disk = new Series(), NetIn = new Series(), NetOut = new Series(); // bytes per second
        public volatile float RamTotalGB, RamUsedGB, VramTotalGB, VramUsedGB;
        public volatile int GpuTemp;
        public volatile bool HasGpu;

        const int PeriodMs = 100;
        readonly Thread thread;
        volatile bool stop;

        public PerfSampler()
        {
            thread = new Thread(Loop);
            thread.IsBackground = true;
            thread.Name = "Performance sampler";
            thread.Priority = ThreadPriority.AboveNormal; // keeps sampling evenly when the CPU is busy
            thread.Start();
        }

        void Loop()
        {
            OpenGpu();
            double last = Now, lastSlow = -10;
            while (!stop)
            {
                double now = Now, dt = now - last;
                last = now;
                if (dt > 3) // the PC was asleep: do not draw a line across the gap
                {
                    foreach (Series s in new Series[] { Cpu, Gpu, Ram, Disk, NetIn, NetOut }) s.Clear();
                    cpuTotal = 0; diskLast.Clear(); netLast.Clear(); dt = 0;
                }
                if (now - lastSlow > 5) { lastSlow = now; FindDisks(); FindNetworks(); }
                ReadCpu(now);
                ReadRam(now);
                ReadDisk(now, dt);
                ReadNet(now, dt);
                ReadGpu(now);
                int rest = PeriodMs - (int)((Now - now) * 1000);
                if (rest > 0) Thread.Sleep(rest);
            }
            foreach (IntPtr h in disks.Values) CloseHandle(h);
            if (HasGpu) nvmlShutdown();
        }

        public void Dispose() { stop = true; thread.Join(1000); }

        // ---------- CPU
        [DllImport("kernel32.dll")] static extern bool GetSystemTimes(out long idle, out long kernel, out long user);
        long cpuIdle, cpuTotal;

        void ReadCpu(double now)
        {
            long idle, kernel, user;
            if (!GetSystemTimes(out idle, out kernel, out user)) return;
            long total = kernel + user; // kernel time includes idle time
            if (cpuTotal > 0 && total > cpuTotal)
                Cpu.Add(now, Math.Max(0, Math.Min(100, 100f * (1 - (idle - cpuIdle) / (float)(total - cpuTotal)))));
            cpuIdle = idle; cpuTotal = total;
        }

        // ---------- memory
        [StructLayout(LayoutKind.Sequential)]
        class MemoryStatus { public uint Length = 64, Load; public ulong Total, Available, TotalPage, AvailPage, TotalVirtual, AvailVirtual, AvailExtended; }
        [DllImport("kernel32.dll")] static extern bool GlobalMemoryStatusEx([In, Out] MemoryStatus m);
        readonly MemoryStatus mem = new MemoryStatus();

        void ReadRam(double now)
        {
            if (!GlobalMemoryStatusEx(mem) || mem.Total == 0) return;
            RamTotalGB = mem.Total / 1073741824f;
            RamUsedGB = (mem.Total - mem.Available) / 1073741824f;
            Ram.Add(now, 100f * RamUsedGB / RamTotalGB);
        }

        // ---------- disks: bytes read + written, all physical drives together
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        static extern IntPtr CreateFileW(string name, uint access, uint share, IntPtr sec, uint create, uint flags, IntPtr template);
        [DllImport("kernel32.dll")] static extern bool DeviceIoControl(IntPtr h, uint code, IntPtr inp, int inLen, byte[] outp, int outLen, out int got, IntPtr ov);
        [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);
        const uint IOCTL_DISK_PERFORMANCE = 0x70020;
        readonly Dictionary<int, IntPtr> disks = new Dictionary<int, IntPtr>();
        readonly Dictionary<int, long> diskLast = new Dictionary<int, long>();
        readonly byte[] diskBuf = new byte[88];

        void FindDisks()
        {
            for (int i = 0; i < 16; i++)
            {
                if (disks.ContainsKey(i)) continue;
                // Access 0 (query only) needs no admin rights.
                IntPtr h = CreateFileW(@"\\.\PhysicalDrive" + i, 0, 3 /*share read+write*/, IntPtr.Zero, 3 /*OPEN_EXISTING*/, 0, IntPtr.Zero);
                if (h != new IntPtr(-1)) disks[i] = h;
            }
        }

        void ReadDisk(double now, double dt)
        {
            double bytes = 0; bool any = false;
            foreach (int i in new List<int>(disks.Keys))
            {
                int got;
                if (!DeviceIoControl(disks[i], IOCTL_DISK_PERFORMANCE, IntPtr.Zero, 0, diskBuf, diskBuf.Length, out got, IntPtr.Zero))
                {
                    CloseHandle(disks[i]); disks.Remove(i); diskLast.Remove(i); // unplugged
                    continue;
                }
                long now64 = BitConverter.ToInt64(diskBuf, 0) + BitConverter.ToInt64(diskBuf, 8), before;
                if (diskLast.TryGetValue(i, out before)) { bytes += Math.Max(0, now64 - before); any = true; }
                diskLast[i] = now64;
            }
            if (any && dt > 0.01) Disk.Add(now, (float)(bytes / dt));
        }

        // ---------- network: physical adapters together (virtual ones would count the same traffic twice)
        List<NetworkInterface> nets = new List<NetworkInterface>();
        readonly Dictionary<string, long[]> netLast = new Dictionary<string, long[]>();

        void FindNetworks()
        {
            try { nets = new List<NetworkInterface>(NetworkInterface.GetAllNetworkInterfaces()).FindAll(Lan.IsPhysical); }
            catch (NetworkInformationException) { }
        }

        void ReadNet(double now, double dt)
        {
            double down = 0, up = 0;
            foreach (NetworkInterface n in nets)
            {
                long r, s;
                try { IPInterfaceStatistics st = n.GetIPStatistics(); r = st.BytesReceived; s = st.BytesSent; }
                catch (NetworkInformationException) { continue; } // adapter just went away
                long[] before;
                if (netLast.TryGetValue(n.Id, out before)) { down += Math.Max(0, r - before[0]); up += Math.Max(0, s - before[1]); }
                netLast[n.Id] = new long[] { r, s };
            }
            if (dt > 0.01) { NetIn.Add(now, (float)(down / dt)); NetOut.Add(now, (float)(up / dt)); }
        }

        // ---------- GPU
        [StructLayout(LayoutKind.Sequential)] struct NvmlSample { public ulong TimeStamp; public ulong Value; }
        [StructLayout(LayoutKind.Sequential)] struct NvmlMemory { public uint Version; public ulong Total, Reserved, Free, Used; }
        [DllImport("nvml.dll")] static extern int nvmlInit_v2();
        [DllImport("nvml.dll")] static extern int nvmlShutdown();
        [DllImport("nvml.dll")] static extern int nvmlDeviceGetHandleByIndex_v2(uint index, out IntPtr dev);
        [DllImport("nvml.dll")] static extern int nvmlDeviceGetSamples(IntPtr dev, int type, ulong since, out int valueType, ref uint count, [Out] NvmlSample[] samples);
        [DllImport("nvml.dll")] static extern int nvmlDeviceGetMemoryInfo_v2(IntPtr dev, ref NvmlMemory mem);
        [DllImport("nvml.dll")] static extern int nvmlDeviceGetTemperature(IntPtr dev, int sensor, out uint temp);
        static readonly DateTime Epoch = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        IntPtr gpu; ulong gpuSeen; double gpuSlow = -10;
        readonly NvmlSample[] gpuBuf = new NvmlSample[256];
        public double GpuLag; // how old the newest GPU sample was on arrival (seconds, slowly decaying maximum)

        void OpenGpu()
        {
            try { HasGpu = nvmlInit_v2() == 0 && nvmlDeviceGetHandleByIndex_v2(0, out gpu) == 0; }
            catch (DllNotFoundException) { }           // no NVIDIA driver
            catch (EntryPointNotFoundException) { }    // very old one
        }

        void ReadGpu(double now)
        {
            if (!HasGpu) return;
            // The driver keeps its own samples (about 5 per second) with their time, finer than its "current load".
            uint n = (uint)gpuBuf.Length; int type;
            if (nvmlDeviceGetSamples(gpu, 1 /*GPU utilization*/, gpuSeen, out type, ref n, gpuBuf) == 0)
            {
                double utc = (DateTime.UtcNow - Epoch).TotalSeconds;
                double newest = 0;
                for (int i = 0; i < n; i++)
                {
                    if (gpuBuf[i].TimeStamp <= gpuSeen) continue;
                    gpuSeen = gpuBuf[i].TimeStamp;
                    double age = utc - gpuSeen / 1e6;
                    if (age < 0 || age > 180) continue;
                    newest = now - age;
                    Gpu.Add(newest, Math.Min(100, (uint)gpuBuf[i].Value));
                }
                if (newest > 0) GpuLag = Math.Max(now - newest, GpuLag * 0.99);
            }
            if (now - gpuSlow < 1) return;
            gpuSlow = now;
            uint t;
            NvmlMemory m = new NvmlMemory();
            m.Version = (uint)Marshal.SizeOf(m) | (2u << 24); // version 2 leaves out what the driver reserves, like nvidia-smi
            if (nvmlDeviceGetMemoryInfo_v2(gpu, ref m) == 0) { VramTotalGB = m.Total / 1073741824f; VramUsedGB = m.Used / 1073741824f; }
            if (nvmlDeviceGetTemperature(gpu, 0, out t) == 0) GpuTemp = (int)t;
        }
    }
}
