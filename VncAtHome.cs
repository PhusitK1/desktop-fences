// VncAtHome.cs - uses the logins saved by the "VNC at home" program, so a password is entered and kept in one place.
// Read-only: its devices.json holds each password encrypted with Windows DPAPI, which only this Windows account can
// decrypt. A password is decrypted at the moment of connecting and is never stored, shown or logged here.

using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Web.Script.Serialization;

namespace DesktopFences
{
    class SavedLogin
    {
        public string Name = "", VncUser = "", SshUser = "";
        string secret = "";
        public bool HasPassword { get { return VncUser.Length > 0 && secret.Length > 0; } }

        static readonly byte[] Entropy = Encoding.ASCII.GetBytes("VNC at home - saved VNC password v1");

        // The password, or null when there is none or it cannot be decrypted (other Windows account, damaged entry).
        public string Password()
        {
            if (!HasPassword) return null;
            try { return Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(secret), Entropy, DataProtectionScope.CurrentUser)); }
            catch (CryptographicException) { return null; }
            catch (FormatException) { return null; }
        }

        static string FilePath
        {
            get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "VNC at home", "devices.json"); }
        }

        static string Text(Dictionary<string, object> d, string key)
        {
            object v;
            return d.TryGetValue(key, out v) && v is string ? (string)v : "";
        }

        // Devices are matched by MAC address; by IP only when no MAC is known. Null when there is no entry.
        public static SavedLogin Find(string mac, string ip)
        {
            Dictionary<string, object> all;
            try { all = new JavaScriptSerializer().DeserializeObject(File.ReadAllText(FilePath)) as Dictionary<string, object>; }
            catch (IOException) { return null; }                 // not installed, or being written right now
            catch (UnauthorizedAccessException) { return null; }
            catch (ArgumentException) { return null; }           // not valid JSON
            if (all == null) return null;
            foreach (object o in all.Values)
            {
                Dictionary<string, object> d = o as Dictionary<string, object>;
                if (d == null) continue;
                bool match = string.IsNullOrEmpty(mac) ? Text(d, "ip") == ip
                    : string.Equals(Text(d, "mac"), mac, StringComparison.OrdinalIgnoreCase);
                if (!match) continue;
                SavedLogin s = new SavedLogin();
                s.Name = Text(d, "name"); s.VncUser = Text(d, "vnc_user"); s.SshUser = Text(d, "ssh_user"); s.secret = Text(d, "vnc_secret");
                return s;
            }
            return null;
        }
    }
}
