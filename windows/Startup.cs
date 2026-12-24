using System;
using System.Windows.Forms;
using Microsoft.Win32;

namespace AudioBridge
{
    /// <summary>"Start with Windows": a per-user Run entry, no administrator rights needed.</summary>
    internal static class Startup
    {
        private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        private const string Entry = "AudioBridge";

        public static bool Enabled
        {
            get
            {
                try { using (RegistryKey k = Registry.CurrentUser.OpenSubKey(RunKey)) return k != null && k.GetValue(Entry) != null; }
                catch (Exception) { return false; }
            }
        }

        public static bool Set(bool on)
        {
            try
            {
                using (RegistryKey k = Registry.CurrentUser.CreateSubKey(RunKey))
                {
                    if (on) k.SetValue(Entry, "\"" + Application.ExecutablePath + "\" --tray");
                    else k.DeleteValue(Entry, false);
                }
                return true;
            }
            catch (Exception) { return false; }
        }
    }
}
