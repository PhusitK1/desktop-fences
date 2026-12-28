// Equalizer.cs - sound presets applied system-wide through Equalizer APO.
// We own one file in Equalizer APO's config folder (desktopfences-eq.txt) and make config.txt include it.
// Equalizer APO watches its config files and applies changes immediately.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using Microsoft.Win32;

namespace DesktopFences
{
    class EqPreset
    {
        public readonly string Name;
        public readonly float[] Gains; // dB at Equalizer.Bands
        public EqPreset(string name, params float[] gains) { Name = name; Gains = gains; }
    }

    static class Equalizer
    {
        public static readonly int[] Bands = { 31, 62, 125, 250, 500, 1000, 2000, 4000, 8000, 16000 };

        public static readonly EqPreset[] Presets =
        {
            new EqPreset("Flat",         0, 0, 0, 0, 0, 0, 0, 0, 0, 0),
            new EqPreset("Bass Boost",   6, 5.5f, 4.5f, 2.5f, 0.5f, 0, 0, 0, 0, 0),
            new EqPreset("Deep Bass",    9, 8, 6, 3, 1, 0, -0.5f, 0, 0, 0),
            new EqPreset("Rock",         5, 4, 3, 1, -1, -1, 1, 3, 4, 4.5f),
            new EqPreset("Pop",          -1, 1, 2.5f, 3.5f, 3, 1, 0, -0.5f, -1, -1),
            new EqPreset("Hip-Hop",      5, 4, 1.5f, 3, -1, -1, 1, -0.5f, 1.5f, 3),
            new EqPreset("Electronic",   5, 4.5f, 1.5f, 0, -1.5f, 1, 0.5f, 1.5f, 4, 5),
            new EqPreset("Jazz",         3, 2, 1, 1.5f, -1, -1, 0, 1, 2, 3),
            new EqPreset("Classical",    4, 3, 2, 1, -1, -1, 0, 2, 3, 3.5f),
            new EqPreset("Acoustic",     4, 4, 3, 1, 1.5f, 1, 2.5f, 3, 3, 2),
            new EqPreset("Vocal",        -2, -1.5f, -0.5f, 1.5f, 3.5f, 3.5f, 3, 1.5f, 0, -1),
            new EqPreset("Treble Boost", 0, 0, 0, 0, 0, 0, 1.5f, 3.5f, 5, 6),
        };

        public const string OwnFile = "desktopfences-eq.txt";
        const string IncludeLine = "Include: " + OwnFile;

        public static EqPreset Find(string name)
        {
            foreach (EqPreset p in Presets) if (string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)) return p;
            return Presets[0];
        }

        // Equalizer APO's config folder, or null when it is not installed.
        public static string ConfigDir()
        {
            try
            {
                using (RegistryKey k = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64)
                                                  .OpenSubKey(@"SOFTWARE\EqualizerAPO"))
                {
                    string p = k == null ? null : k.GetValue("ConfigPath") as string;
                    if (!string.IsNullOrEmpty(p) && Directory.Exists(p)) return p;
                }
            }
            catch { }
            string def = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), @"EqualizerAPO\config");
            return Directory.Exists(def) ? def : null;
        }

        public static string Status = "";

        // Writes the preset; returns true when Equalizer APO will pick it up.
        public static bool Apply(EqPreset p)
        {
            string dir = ConfigDir();
            if (dir == null) { Status = "Equalizer APO not installed"; return false; }
            try
            {
                float max = 0;
                foreach (float g in p.Gains) max = Math.Max(max, g);
                StringBuilder sb = new StringBuilder();
                sb.AppendLine("# Written by Desktop Fences - preset: " + p.Name + ". Choose presets in the media widget.");
                sb.AppendLine("Preamp: " + (-max).ToString("0.0", CultureInfo.InvariantCulture) + " dB"); // headroom: no clipping
                sb.Append("GraphicEQ: ");
                for (int i = 0; i < Bands.Length; i++)
                {
                    if (i > 0) sb.Append("; ");
                    sb.Append(Bands[i]).Append(' ').Append(p.Gains[i].ToString("0.0", CultureInfo.InvariantCulture));
                }
                sb.AppendLine();
                File.WriteAllText(Path.Combine(dir, OwnFile), sb.ToString(), new UTF8Encoding(false));
                EnsureIncluded(dir);
                Status = "Equalizer APO";
                return true;
            }
            catch (UnauthorizedAccessException) { Status = "no write access to Equalizer APO config"; return false; }
            catch (Exception ex) { Status = ex.Message; return false; }
        }

        // config.txt is what Equalizer APO loads. Point it at our file only (the original is kept as a backup),
        // so the example filters it ships with do not stack on top of our preset.
        static void EnsureIncluded(string dir)
        {
            string cfg = Path.Combine(dir, "config.txt");
            string text = File.Exists(cfg) ? File.ReadAllText(cfg) : "";
            if (text.IndexOf(IncludeLine, StringComparison.OrdinalIgnoreCase) >= 0) return;
            string backup = Path.Combine(dir, "config.before-desktopfences.txt");
            if (File.Exists(cfg) && !File.Exists(backup)) File.Copy(cfg, backup);
            File.WriteAllText(cfg,
                "# Managed by Desktop Fences. Your previous config is in config.before-desktopfences.txt\r\n" +
                IncludeLine + "\r\n", new UTF8Encoding(false));
        }

        public static bool CanWrite()
        {
            string dir = ConfigDir();
            if (dir == null) return false;
            try
            {
                string probe = Path.Combine(dir, OwnFile);
                using (FileStream fs = new FileStream(probe, FileMode.OpenOrCreate, FileAccess.Write)) { }
                string cfg = Path.Combine(dir, "config.txt");
                if (File.Exists(cfg)) using (FileStream fs = new FileStream(cfg, FileMode.Open, FileAccess.Write)) { }
                return true;
            }
            catch { return false; }
        }
    }
}
