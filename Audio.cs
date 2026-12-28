// Audio.cs - captures what is playing on the speakers (WASAPI loopback) and turns it into
// spectrum bars for the media widget. No external libraries: plain COM interop.

using System;
using System.Runtime.InteropServices;
using System.Threading;

namespace DesktopFences
{
    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")] class MMDeviceEnumeratorCom { }

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMDeviceEnumerator
    {
        [PreserveSig] int EnumAudioEndpoints(int dataFlow, int stateMask, out IntPtr devices);
        [PreserveSig] int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice device);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMDevice
    {
        [PreserveSig] int Activate(ref Guid iid, int clsCtx, IntPtr activationParams, [MarshalAs(UnmanagedType.IUnknown)] out object iface);
        [PreserveSig] int OpenPropertyStore(int access, out IntPtr props);
        [PreserveSig] int GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);
        [PreserveSig] int GetState(out int state);
    }

    [ComImport, Guid("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioClient
    {
        [PreserveSig] int Initialize(int shareMode, int streamFlags, long bufferDuration, long periodicity, IntPtr format, IntPtr sessionGuid);
        [PreserveSig] int GetBufferSize(out uint frames);
        [PreserveSig] int GetStreamLatency(out long latency);
        [PreserveSig] int GetCurrentPadding(out uint padding);
        [PreserveSig] int IsFormatSupported(int shareMode, IntPtr format, out IntPtr closest);
        [PreserveSig] int GetMixFormat(out IntPtr format);
        [PreserveSig] int GetDevicePeriod(out long defaultPeriod, out long minimumPeriod);
        [PreserveSig] int Start();
        [PreserveSig] int Stop();
        [PreserveSig] int Reset();
        [PreserveSig] int SetEventHandle(IntPtr handle);
        [PreserveSig] int GetService(ref Guid iid, [MarshalAs(UnmanagedType.IUnknown)] out object service);
    }

    [ComImport, Guid("C8ADBD64-E71E-48a0-A4DE-185C395CD317"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioCaptureClient
    {
        [PreserveSig] int GetBuffer(out IntPtr data, out uint frames, out uint flags, out ulong devicePosition, out ulong qpcPosition);
        [PreserveSig] int ReleaseBuffer(uint frames);
        [PreserveSig] int GetNextPacketSize(out uint frames);
    }

    // Mono mix of the default output device, kept in a ring buffer.
    class LoopbackCapture : IDisposable
    {
        const int RingSize = 8192; // power of two
        readonly float[] ring = new float[RingSize];
        long written;
        readonly object gate = new object();
        volatile bool running;
        Thread thread;

        public int SampleRate = 48000;
        public volatile string Status = "starting";

        public void Start()
        {
            if (running) return;
            running = true;
            thread = new Thread(Loop);
            thread.IsBackground = true;
            thread.Name = "loopback";
            thread.Start(); // default apartment for new threads is MTA, which WASAPI likes
        }

        public void Dispose() { running = false; }

        // Copies the most recent dst.Length samples (oldest first).
        public void CopyLatest(float[] dst)
        {
            lock (gate)
            {
                long start = written - dst.Length;
                for (int i = 0; i < dst.Length; i++)
                {
                    long k = start + i;
                    dst[i] = k < 0 ? 0f : ring[k & (RingSize - 1)];
                }
            }
        }

        void Loop()
        {
            while (running)
            {
                try { RunOnce(); }
                catch (Exception ex) { Status = "error: " + ex.Message; }
                // Device lost or changed: clear and retry.
                lock (gate) { Array.Clear(ring, 0, RingSize); }
                for (int i = 0; i < 20 && running; i++) Thread.Sleep(100);
            }
        }

        static void Check(int hr) { if (hr < 0) Marshal.ThrowExceptionForHR(hr); }

        static readonly Guid FloatSubtype = new Guid("00000003-0000-0010-8000-00aa00389b71");

        void RunOnce()
        {
            IMMDeviceEnumerator en = (IMMDeviceEnumerator)new MMDeviceEnumeratorCom();
            IMMDevice dev;
            Check(en.GetDefaultAudioEndpoint(0 /*eRender*/, 1 /*eMultimedia*/, out dev));
            string devId; dev.GetId(out devId);

            Guid iid = typeof(IAudioClient).GUID;
            object o;
            Check(dev.Activate(ref iid, 0x17 /*CLSCTX_ALL*/, IntPtr.Zero, out o));
            IAudioClient client = (IAudioClient)o;

            IntPtr fmt;
            Check(client.GetMixFormat(out fmt));
            short tag = Marshal.ReadInt16(fmt, 0);
            int channels = Marshal.ReadInt16(fmt, 2);
            int rate = Marshal.ReadInt32(fmt, 4);
            int blockAlign = Marshal.ReadInt16(fmt, 12);
            int bits = Marshal.ReadInt16(fmt, 14);
            bool isFloat = tag == 3;
            if (tag == unchecked((short)0xFFFE))
            {
                byte[] g = new byte[16];
                Marshal.Copy(new IntPtr(fmt.ToInt64() + 24), g, 0, 16);
                isFloat = new Guid(g) == FloatSubtype;
            }
            SampleRate = rate;

            Check(client.Initialize(0 /*shared*/, 0x00020000 /*AUDCLNT_STREAMFLAGS_LOOPBACK*/, 2000000 /*200ms*/, 0, fmt, IntPtr.Zero));
            Marshal.FreeCoTaskMem(fmt);

            Guid ccid = typeof(IAudioCaptureClient).GUID;
            object co;
            Check(client.GetService(ref ccid, out co));
            IAudioCaptureClient cap = (IAudioCaptureClient)co;
            Check(client.Start());
            Status = "capturing " + rate + " Hz, " + channels + " ch, " + bits + (isFloat ? "-bit float" : "-bit pcm");

            float[] fbuf = new float[0];
            short[] sbuf = new short[0];
            int lastCheck = Environment.TickCount;
            try
            {
                while (running)
                {
                    Thread.Sleep(15);
                    uint packet;
                    Check(cap.GetNextPacketSize(out packet));
                    while (packet > 0)
                    {
                        IntPtr data; uint frames, flags; ulong p1, p2;
                        Check(cap.GetBuffer(out data, out frames, out flags, out p1, out p2));
                        int n = (int)frames * channels;
                        bool silent = (flags & 0x2) != 0 || data == IntPtr.Zero;
                        if (!silent)
                        {
                            if (isFloat && bits == 32)
                            {
                                if (fbuf.Length < n) fbuf = new float[n];
                                Marshal.Copy(data, fbuf, 0, n);
                            }
                            else if (bits == 16)
                            {
                                if (sbuf.Length < n) sbuf = new short[n];
                                Marshal.Copy(data, sbuf, 0, n);
                                if (fbuf.Length < n) fbuf = new float[n];
                                for (int i = 0; i < n; i++) fbuf[i] = sbuf[i] / 32768f;
                            }
                            else silent = true; // unusual format: show nothing rather than garbage
                        }
                        lock (gate)
                        {
                            for (int f = 0; f < frames; f++)
                            {
                                float s = 0;
                                if (!silent) { for (int c = 0; c < channels; c++) s += fbuf[f * channels + c]; s /= channels; }
                                ring[written & (RingSize - 1)] = s;
                                written++;
                            }
                        }
                        Check(cap.ReleaseBuffer(frames));
                        Check(cap.GetNextPacketSize(out packet));
                    }

                    // Follow the default output device (e.g. switching to headphones).
                    if (Environment.TickCount - lastCheck > 3000)
                    {
                        lastCheck = Environment.TickCount;
                        IMMDevice now;
                        if (en.GetDefaultAudioEndpoint(0, 1, out now) >= 0)
                        {
                            string nowId; now.GetId(out nowId);
                            Marshal.ReleaseComObject(now);
                            if (nowId != devId) { Status = "device changed"; break; }
                        }
                    }
                }
            }
            finally
            {
                try { client.Stop(); } catch { }
                Marshal.ReleaseComObject(cap);
                Marshal.ReleaseComObject(client);
                Marshal.ReleaseComObject(dev);
                Marshal.ReleaseComObject(en);
            }
        }
    }

    // Turns the latest samples into N log-spaced bars (0..1) with smooth fall-off and peak caps.
    class Spectrum
    {
        const int N = 2048;
        readonly float[] samples = new float[N];
        readonly float[] re = new float[N], im = new float[N];
        readonly float[] window = new float[N];
        public readonly float[] Bars, Peaks;
        readonly int[] lo, hi;

        public Spectrum(int bars, int sampleRate)
        {
            Bars = new float[bars]; Peaks = new float[bars];
            lo = new int[bars]; hi = new int[bars];
            for (int i = 0; i < N; i++) window[i] = (float)(0.5 - 0.5 * Math.Cos(2 * Math.PI * i / (N - 1)));
            double fMin = 40, fMax = Math.Min(16000, sampleRate / 2.0);
            for (int b = 0; b < bars; b++)
            {
                double f0 = fMin * Math.Pow(fMax / fMin, b / (double)bars);
                double f1 = fMin * Math.Pow(fMax / fMin, (b + 1) / (double)bars);
                lo[b] = Math.Max(1, (int)(f0 * N / sampleRate));
                hi[b] = Math.Max(lo[b] + 1, (int)(f1 * N / sampleRate));
            }
        }

        public bool Active
        {
            get { foreach (float v in Peaks) if (v > 0.01f) return true; return false; }
        }

        public void Update(LoopbackCapture cap)
        {
            cap.CopyLatest(samples);
            for (int i = 0; i < N; i++) { re[i] = samples[i] * window[i]; im[i] = 0; }
            Fft(re, im);
            for (int b = 0; b < Bars.Length; b++)
            {
                float mag = 0;
                for (int k = lo[b]; k < hi[b] && k < N / 2; k++)
                {
                    float m = re[k] * re[k] + im[k] * im[k];
                    if (m > mag) mag = m;
                }
                // magnitude -> dB -> 0..1 (about -62 dB .. -8 dB), gently tilted up for highs
                double db = 10 * Math.Log10(mag / (N * N / 16.0) + 1e-12);
                double tilt = 6.0 * b / Bars.Length;
                float v = (float)Math.Max(0, Math.Min(1, (db + tilt + 62) / 54.0));
                Bars[b] = v > Bars[b] ? Bars[b] + (v - Bars[b]) * 0.6f : Math.Max(v, Bars[b] - 0.045f);
                Peaks[b] = Bars[b] > Peaks[b] ? Bars[b] : Math.Max(0, Peaks[b] - 0.012f);
            }
        }

        static void Fft(float[] re, float[] im)
        {
            int n = re.Length;
            for (int i = 1, j = 0; i < n; i++)
            {
                int bit = n >> 1;
                for (; (j & bit) != 0; bit >>= 1) j ^= bit;
                j ^= bit;
                if (i < j) { float t = re[i]; re[i] = re[j]; re[j] = t; t = im[i]; im[i] = im[j]; im[j] = t; }
            }
            for (int len = 2; len <= n; len <<= 1)
            {
                double ang = -2 * Math.PI / len;
                float wr = (float)Math.Cos(ang), wi = (float)Math.Sin(ang);
                for (int i = 0; i < n; i += len)
                {
                    float cr = 1, ci = 0;
                    for (int k = 0; k < len / 2; k++)
                    {
                        int a = i + k, b = a + len / 2;
                        float tr = re[b] * cr - im[b] * ci, ti = re[b] * ci + im[b] * cr;
                        re[b] = re[a] - tr; im[b] = im[a] - ti;
                        re[a] += tr; im[a] += ti;
                        float ncr = cr * wr - ci * wi; ci = cr * wi + ci * wr; cr = ncr;
                    }
                }
            }
        }
    }
}
