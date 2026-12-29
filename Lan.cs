// Lan.cs - finding devices on the local network and checking whether they are up.
// A full sweep (ping every address of the local subnets) runs only when asked for; the regular status check
// talks to the pinned devices alone.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace DesktopFences
{
    // A device pinned to the radar (stored in fences.json).
    public class DeviceDef
    {
        public string Name;
        public string Host;        // IPv4 address or host name
        public string Mac;         // used to follow the device when its address changes
        public string Kind;        // pi, camera, pc, router, industrial, phone, device
        public string SshUser;
        public List<int> Ports;    // services seen on it: 22, 80, 443, 3389, 5900
        public DeviceDef() { Name = ""; Host = ""; Mac = ""; Kind = "device"; SshUser = ""; Ports = new List<int>(); }
    }

    class FoundDevice
    {
        public string Ip, Mac = "", Name = "", Vendor = "", Kind = "device";
        public int Ms = -1;
        public List<int> Ports = new List<int>();
    }

    class CheckResult
    {
        public bool Online;
        public int Ms = -1;
        public string MovedTo;     // same MAC seen at another address
        public bool Replaced;      // the address answers, but it is a different device now
        public string Mac;
        public List<int> Ports;    // only when they were probed
    }

    static class Lan
    {
        public static readonly int[] Services = { 5900, 22, 80, 443, 3389 };

        [DllImport("iphlpapi.dll")] static extern int GetIpNetTable(IntPtr buf, ref int size, bool order);
        [DllImport("iphlpapi.dll")] static extern int SendARP(uint dest, uint src, byte[] mac, ref int len);

        // Host names and addresses end up on command lines, so only plain ones are accepted.
        public static bool ValidHost(string h)
        {
            return h != null && h.Length <= 253 && Regex.IsMatch(h, @"^[A-Za-z0-9]([A-Za-z0-9.-]*[A-Za-z0-9])?\z");
        }

        public static bool ValidUser(string u) { return u != null && Regex.IsMatch(u, @"^[A-Za-z0-9_][A-Za-z0-9_.-]{0,63}\z"); }

        // ---------- local subnets
        class Subnet { public uint First, Last; }

        static uint ToUInt(IPAddress a)
        {
            byte[] b = a.GetAddressBytes();
            return ((uint)b[0] << 24) | ((uint)b[1] << 16) | ((uint)b[2] << 8) | b[3];
        }

        static IPAddress ToIp(uint v)
        {
            return new IPAddress(new byte[] { (byte)(v >> 24), (byte)(v >> 16), (byte)(v >> 8), (byte)v });
        }

        // A real Wi-Fi or LAN adapter that is up, not one made by Hyper-V, a VPN and the like.
        public static bool IsPhysical(NetworkInterface ni)
        {
            return ni.OperationalStatus == OperationalStatus.Up
                && (ni.NetworkInterfaceType == NetworkInterfaceType.Wireless80211
                    || ni.NetworkInterfaceType == NetworkInterfaceType.Ethernet
                    || ni.NetworkInterfaceType == NetworkInterfaceType.GigabitEthernet)
                && !Regex.IsMatch(ni.Name + " " + ni.Description, "vEthernet|Hyper-V|VMware|VirtualBox|TAP-|Tailscale|WireGuard|ZeroTier", RegexOptions.IgnoreCase);
        }

        static void LocalNetworks(List<Subnet> nets, HashSet<uint> self, HashSet<uint> gateways)
        {
            foreach (NetworkInterface ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up) continue;
                bool physical = IsPhysical(ni);
                IPInterfaceProperties p = ni.GetIPProperties();
                foreach (UnicastIPAddressInformation u in p.UnicastAddresses)
                {
                    if (u.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                    uint ip = ToUInt(u.Address);
                    self.Add(ip);
                    if (!physical || (ip >> 16) == 0xA9FE /*169.254: no address assigned*/) continue;
                    // Larger networks are limited to the /24 around this PC.
                    int len = Math.Max(24, u.PrefixLength);
                    if (len > 30) continue;
                    uint mask = 0xFFFFFFFFu << (32 - len);
                    Subnet s = new Subnet(); s.First = (ip & mask) + 1; s.Last = (ip | ~mask) - 1;
                    if (!nets.Exists(n => n.First == s.First)) nets.Add(s);
                }
                foreach (GatewayIPAddressInformation g in p.GatewayAddresses)
                    if (g.Address.AddressFamily == AddressFamily.InterNetwork) gateways.Add(ToUInt(g.Address));
            }
        }

        // ---------- address table kept by Windows: IP -> MAC
        public static Dictionary<string, string> ArpTable()
        {
            Dictionary<string, string> r = new Dictionary<string, string>();
            int size = 0;
            GetIpNetTable(IntPtr.Zero, ref size, false);
            if (size <= 0) return r;
            size += 2048; // it can grow between the two calls
            IntPtr buf = Marshal.AllocHGlobal(size);
            try
            {
                if (GetIpNetTable(buf, ref size, false) != 0) return r;
                int n = Marshal.ReadInt32(buf);
                for (int i = 0; i < n; i++)
                {
                    // MIB_IPNETROW: index, address length, 8 address bytes, IP, type
                    IntPtr row = new IntPtr(buf.ToInt64() + 4 + i * 24L);
                    int type = Marshal.ReadInt32(row, 20);
                    if (Marshal.ReadInt32(row, 4) != 6 || type == 2 /*invalid*/) continue;
                    byte[] mac = new byte[6], ip = new byte[4];
                    Marshal.Copy(new IntPtr(row.ToInt64() + 8), mac, 0, 6);
                    Marshal.Copy(new IntPtr(row.ToInt64() + 16), ip, 0, 4);
                    if ((mac[0] & 1) != 0 || Array.TrueForAll(mac, b => b == 0)) continue; // multicast, broadcast, empty
                    r[new IPAddress(ip).ToString()] = MacText(mac);
                }
            }
            finally { Marshal.FreeHGlobal(buf); }
            return r;
        }

        static string MacText(byte[] m) { return BitConverter.ToString(m, 0, 6).Replace('-', ':'); }

        // Ask for the MAC directly. Finds devices that ignore ping, and weeds out stale table entries.
        static string AskMac(IPAddress ip)
        {
            byte[] mac = new byte[8]; int len = 6;
            return SendARP(BitConverter.ToUInt32(ip.GetAddressBytes(), 0), 0, mac, ref len) == 0 && len == 6 ? MacText(mac) : null;
        }

        // ---------- single checks
        static async Task<int> PingMs(string host, int timeout)
        {
            try
            {
                using (Ping p = new Ping())
                {
                    PingReply r = await p.SendPingAsync(host, timeout).ConfigureAwait(false);
                    return r.Status == IPStatus.Success ? (int)r.RoundtripTime : -1;
                }
            }
            catch (PingException) { return -1; }   // unreachable or unknown name
        }

        static async Task<bool> PortOpen(string host, int port, int timeout)
        {
            using (TcpClient c = new TcpClient())
            {
                Task t = c.ConnectAsync(host, port);
                Task ignored = t.ContinueWith(x => x.Exception, TaskContinuationOptions.OnlyOnFaulted);
                if (await Task.WhenAny(t, Task.Delay(timeout)).ConfigureAwait(false) != t) return false;
                return t.Status == TaskStatus.RanToCompletion;
            }
        }

        public static async Task<List<int>> OpenPorts(string host)
        {
            Task<bool>[] t = new Task<bool>[Services.Length];
            for (int i = 0; i < t.Length; i++) t[i] = PortOpen(host, Services[i], 900);
            bool[] ok = await Task.WhenAll(t).ConfigureAwait(false);
            List<int> r = new List<int>();
            for (int i = 0; i < ok.Length; i++) if (ok[i]) r.Add(Services[i]);
            return r;
        }

        static async Task<string> HostName(string ip)
        {
            Task<IPHostEntry> t = Task.Run(() => Dns.GetHostEntry(ip));
            Task ignored = t.ContinueWith(x => x.Exception, TaskContinuationOptions.OnlyOnFaulted);
            if (await Task.WhenAny(t, Task.Delay(2500)).ConfigureAwait(false) != t || t.Status != TaskStatus.RanToCompletion) return "";
            string n = t.Result.HostName ?? "";
            IPAddress a;
            if (IPAddress.TryParse(n, out a)) return "";
            int dot = n.IndexOf('.');
            return dot > 0 ? n.Substring(0, dot) : n;
        }

        // ---------- status of one pinned device
        public static async Task<CheckResult> Check(string host, string mac, List<int> ports, bool probePorts)
        {
            CheckResult r = new CheckResult();
            if (!ValidHost(host)) return r;
            r.Ms = await PingMs(host, 1000).ConfigureAwait(false);
            r.Online = r.Ms >= 0;
            if (!r.Online && ports.Count > 0) // some devices ignore ping
            {
                Stopwatch sw = Stopwatch.StartNew();
                foreach (int p in ports)
                {
                    sw.Restart();
                    if (await PortOpen(host, p, 900).ConfigureAwait(false)) { r.Online = true; r.Ms = (int)sw.ElapsedMilliseconds; break; }
                }
            }

            IPAddress ip;
            if (IPAddress.TryParse(host, out ip))
            {
                Dictionary<string, string> arp = ArpTable();
                string now;
                arp.TryGetValue(host, out now);
                if (r.Online) r.Mac = now;
                if (!string.IsNullOrEmpty(mac) && (!r.Online || (now != null && now != mac)))
                {
                    if (r.Online) { r.Online = false; r.Replaced = true; }
                    foreach (KeyValuePair<string, string> e in arp)
                        if (e.Value == mac && e.Key != host && await PingMs(e.Key, 800).ConfigureAwait(false) >= 0) { r.MovedTo = e.Key; break; }
                }
            }
            if (r.Online && probePorts) r.Ports = await OpenPorts(host).ConfigureAwait(false);
            return r;
        }

        // ---------- full sweep
        public static async Task<List<FoundDevice>> Scan(Action<float> progress)
        {
            List<Subnet> nets = new List<Subnet>(); HashSet<uint> self = new HashSet<uint>(), gateways = new HashSet<uint>();
            LocalNetworks(nets, self, gateways);
            List<uint> targets = new List<uint>();
            foreach (Subnet s in nets) for (uint a = s.First; a <= s.Last; a++) if (!self.Contains(a)) targets.Add(a);

            Dictionary<uint, int> alive = new Dictionary<uint, int>();
            int done = 0;
            using (SemaphoreSlim gate = new SemaphoreSlim(48)) // keeps the sweep gentle
            {
                List<Task> jobs = new List<Task>();
                foreach (uint a in targets)
                {
                    await gate.WaitAsync().ConfigureAwait(false);
                    jobs.Add(PingOne(a, alive, gate, delegate { progress(0.85f * Interlocked.Increment(ref done) / targets.Count); }));
                }
                await Task.WhenAll(jobs).ConfigureAwait(false);
            }

            // The pings made Windows look up every MAC, so devices that ignore ping show up in its table.
            Dictionary<string, string> arp = ArpTable();
            HashSet<uint> range = new HashSet<uint>(targets);
            List<Task<FoundDevice>> looks = new List<Task<FoundDevice>>();
            foreach (KeyValuePair<uint, int> e in alive) looks.Add(Look(ToIp(e.Key), e.Value, arp, gateways.Contains(e.Key)));
            foreach (string s in arp.Keys)
            {
                uint a = ToUInt(IPAddress.Parse(s));
                if (range.Contains(a) && !alive.ContainsKey(a)) looks.Add(Look(ToIp(a), -1, arp, gateways.Contains(a)));
            }
            List<FoundDevice> found = new List<FoundDevice>();
            foreach (FoundDevice f in await Task.WhenAll(looks).ConfigureAwait(false)) if (f != null) found.Add(f);
            found.Sort((x, y) => ToUInt(IPAddress.Parse(x.Ip)).CompareTo(ToUInt(IPAddress.Parse(y.Ip))));
            progress(1f);
            return found;
        }

        static async Task PingOne(uint a, Dictionary<uint, int> alive, SemaphoreSlim gate, Action done)
        {
            try
            {
                int ms = await PingMs(ToIp(a).ToString(), 700).ConfigureAwait(false);
                if (ms >= 0) lock (alive) alive[a] = ms;
            }
            finally { gate.Release(); done(); }
        }

        static async Task<FoundDevice> Look(IPAddress ip, int ms, Dictionary<string, string> arp, bool gateway)
        {
            FoundDevice f = new FoundDevice(); f.Ip = ip.ToString(); f.Ms = ms;
            string mac;
            if (ms < 0)
            {
                mac = await Task.Run(() => AskMac(ip)).ConfigureAwait(false);
                if (mac == null) return null; // an old entry; nobody is there any more
            }
            else arp.TryGetValue(f.Ip, out mac);
            f.Mac = mac ?? "";
            Task<List<int>> ports = OpenPorts(f.Ip);
            Task<string> name = HostName(f.Ip);
            f.Ports = await ports.ConfigureAwait(false);
            string dns = await name.ConfigureAwait(false);
            Identify(f, gateway);
            f.Name = dns.Length > 0 ? dns : f.Vendor.Length > 0 ? f.Vendor : gateway ? "Gateway" : "Device ." + f.Ip.Substring(f.Ip.LastIndexOf('.') + 1);
            return f;
        }

        // The first half of a MAC address belongs to the maker. Only makers that change the icon or are likely here.
        static readonly string[,] Makers =
        {
            { "B8:27:EB", "Raspberry Pi", "pi" }, { "DC:A6:32", "Raspberry Pi", "pi" }, { "E4:5F:01", "Raspberry Pi", "pi" },
            { "D8:3A:DD", "Raspberry Pi", "pi" }, { "28:CD:C1", "Raspberry Pi", "pi" }, { "2C:CF:67", "Raspberry Pi", "pi" },
            { "88:A2:9E", "Raspberry Pi", "pi" },
            { "00:40:8C", "Axis camera", "camera" }, { "AC:CC:8E", "Axis camera", "camera" },
            { "B8:A4:4F", "Axis camera", "camera" }, { "E8:27:25", "Axis camera", "camera" },
            { "00:30:64", "ADLINK", "industrial" },
        };

        static void Identify(FoundDevice f, bool gateway)
        {
            for (int i = 0; i < Makers.GetLength(0); i++)
                if (f.Mac.StartsWith(Makers[i, 0], StringComparison.Ordinal)) { f.Vendor = Makers[i, 1]; f.Kind = Makers[i, 2]; }
            if (gateway) f.Kind = "router";
            else if (f.Kind == "device" && f.Ports.Contains(3389)) f.Kind = "pc";
        }
    }
}
