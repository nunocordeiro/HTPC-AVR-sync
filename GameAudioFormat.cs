using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace HTPCAVRVolume
{
    // Undocumented but long-stable (Windows 7+) interface behind Sound settings -> Output -> Format.
    // Only the first four methods are declared; nothing after them is called.
    [ComImport, Guid("f8679f50-850a-41cf-9c72-430f290290c8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IPolicyConfig
    {
        [PreserveSig] int GetMixFormat([MarshalAs(UnmanagedType.LPWStr)] string deviceId, out IntPtr format);
        [PreserveSig] int GetDeviceFormat([MarshalAs(UnmanagedType.LPWStr)] string deviceId, bool useDefault, out IntPtr format);
        [PreserveSig] int ResetDeviceFormat([MarshalAs(UnmanagedType.LPWStr)] string deviceId);
        [PreserveSig] int SetDeviceFormat([MarshalAs(UnmanagedType.LPWStr)] string deviceId, IntPtr endpointFormat, IntPtr mixFormat);
    }

    [ComImport, Guid("870af99c-171d-4f9e-af0d-e63df40c2bc9")]
    internal class PolicyConfigClient { }

    /// <summary>
    /// Stereo on the desktop, surround while a game runs.
    ///
    /// An AVR can only upmix (Dolby Surround, Neural:X) what arrives as 2-channel. When Windows
    /// sends 7.1 or Dolby Atmos for Home Theater, a browser or music app is a multichannel stream
    /// with only the front pair filled, so the AVR plays it from the fronts. When Windows sends
    /// 2-channel, games are mixed down to stereo. So: while a Steam game runs and the AVR is the
    /// default output, the AVR endpoint gets the game format (7.1 PCM, or Atmos for Home Theater);
    /// otherwise it gets 2-channel PCM and the AVR's own upmixer does the rest.
    ///
    /// "A game runs" = Steam's HKCU\Software\Valve\Steam RunningAppID is non-zero while Steam is
    /// running. Nothing polls: a pass runs on a registry change notification for that key, when
    /// the default output changes, and when the option is switched on.
    ///
    /// The format is only written when the wanted format changes (game started/stopped, AVR became
    /// or stopped being the default), so a format picked by hand in Sound settings stays until the
    /// next such change. Headphones or any other output are never touched.
    /// </summary>
    internal sealed class GameAudioFormat : IDisposable
    {
        public const string DefaultSteamKey = @"Software\Valve\Steam";

        private const int DebounceMs = 300;
        private const int RetryMs = 3000;        // the endpoint can refuse while a player holds it exclusively
        private const int MaxRetries = 5;

        private static readonly Guid SubtypePcm = new Guid("00000001-0000-0010-8000-00aa00389b71");
        private static readonly Guid SubtypeDolbyMat = new Guid("0000000c-0cea-0010-8000-00aa00389b71");

        private enum Target { Stereo, Pcm71, Atmos }

        private readonly Func<string> _avrDeviceId;
        private readonly Func<bool?> _avrActive;
        private readonly Action<string> _log;
        private readonly string _statePath;
        private readonly string _steamKey;

        private readonly object _lock = new object();
        private readonly Timer _timer;
        private Thread _watcher;
        private ManualResetEvent _watcherStop;

        private bool _enabled;
        private bool _force;                     // manual "surround now" (non-Steam game, DTS film)
        private bool _disposed;
        private Target? _lastWanted;
        private int _retries;

        public GameAudioFormat(Func<string> avrDeviceId, Func<bool?> avrActive, Action<string> log,
            string statePath, string steamKey = DefaultSteamKey)
        {
            _avrDeviceId = avrDeviceId;
            _avrActive = avrActive;
            _log = log ?? (_ => { });
            _statePath = statePath;
            _steamKey = steamKey;
            _timer = new Timer(_ => SyncNow(), null, Timeout.Infinite, Timeout.Infinite);
        }

        public void SetEnabled(bool enabled)
        {
            lock (_lock)
            {
                if (_disposed || enabled == _enabled) return;
                _enabled = enabled;
                _force = false;
                _lastWanted = null;                  // apply once on switch-on
                if (!enabled)
                {
                    StopWatcher();
                    _timer.Change(Timeout.Infinite, Timeout.Infinite);
                    _log("Game audio switch off - the AVR output format is left as it is");
                    return;
                }
            }
            RequestSync();
        }

        /// <summary>
        /// Manual override: the game format while the AVR is the default output, game or not.
        /// Not persisted; the caller clears it (TV off, un-ticked).
        /// </summary>
        public void SetForceSurround(bool force)
        {
            lock (_lock)
            {
                if (_disposed || !_enabled || force == _force) return;
                _force = force;
            }
            RequestSync();
        }

        public void RequestSync()
        {
            lock (_lock)
            {
                if (_disposed || !_enabled) return;
                _retries = 0;
                _timer.Change(DebounceMs, Timeout.Infinite);
            }
        }

        private void SyncNow()
        {
            lock (_lock)
            {
                if (_disposed || !_enabled) return;
                try
                {
                    EnsureWatcher();
                    string id = _avrDeviceId();
                    bool? active = _avrActive();
                    if (string.IsNullOrEmpty(id) || active == null) return;   // cannot tell: leave it

                    int appId = RunningSteamAppId();
                    Target gameTarget = ReadGameTarget();
                    bool surround = appId != 0 || _force;
                    Target wanted = (surround && active.Value) ? gameTarget : Target.Stereo;
                    if (_lastWanted == wanted) return;

                    string reason = _force ? "surround override" : "Steam game " + appId + " running";
                    string why = surround
                        ? (active.Value ? reason : reason + ", AVR not the default output")
                        : "no game running";

                    if (CurrentMatches(id, wanted))
                    {
                        _lastWanted = wanted;
                        _log("Game audio: AVR output already " + Describe(wanted) + " (" + why + ")");
                        return;
                    }

                    int hr = SetFormat(id, wanted);
                    if (hr == 0)
                    {
                        _lastWanted = wanted;
                        _log("Game audio: AVR output -> " + Describe(wanted) + " (" + why + ")");
                    }
                    else if (_retries++ < MaxRetries)
                    {
                        _log("Game audio: setting " + Describe(wanted) + " failed 0x" + hr.ToString("X8") + ", retrying");
                        _timer.Change(RetryMs, Timeout.Infinite);
                    }
                    else
                    {
                        _log("Game audio: setting " + Describe(wanted) + " failed 0x" + hr.ToString("X8") + ", giving up until the next change");
                    }
                }
                catch (Exception ex)
                {
                    _log("Game audio switch failed: " + ex.Message);
                }
            }
        }

        // ── Steam ─────────────────────────────────────────────────────────────

        private int RunningSteamAppId()
        {
            using (RegistryKey key = Registry.CurrentUser.OpenSubKey(_steamKey, false))
            {
                object v = key?.GetValue("RunningAppID");
                int appId = v is int i ? i : 0;
                if (appId == 0) return 0;
            }
            // A Steam crash can leave RunningAppID behind; no Steam = no game.
            Process[] steam = Process.GetProcessesByName("steam");
            foreach (Process p in steam) p.Dispose();
            if (steam.Length == 0) return 0;
            using (RegistryKey key = Registry.CurrentUser.OpenSubKey(_steamKey, false))
                return key?.GetValue("RunningAppID") is int j ? j : 0;
        }

        [DllImport("advapi32.dll")]
        private static extern int RegNotifyChangeKeyValue(SafeRegistryHandle hKey, bool watchSubtree,
            int notifyFilter, SafeWaitHandle hEvent, bool asynchronous);

        private const int RegNotifyChangeLastSet = 0x4;

        private void EnsureWatcher()
        {
            if (_watcher != null && _watcher.IsAlive) return;
            RegistryKey key = Registry.CurrentUser.OpenSubKey(_steamKey, false);
            if (key == null) return;                 // Steam not installed; retried on the next pass

            var stop = new ManualResetEvent(false);
            _watcherStop = stop;
            _watcher = new Thread(() => WatchSteamKey(key, stop)) { IsBackground = true, Name = "SteamKeyWatcher" };
            _watcher.Start();
        }

        private void StopWatcher()
        {
            _watcherStop?.Set();
            _watcherStop = null;
            _watcher = null;
        }

        private void WatchSteamKey(RegistryKey key, ManualResetEvent stop)
        {
            try
            {
                using (key)
                using (var changed = new AutoResetEvent(false))
                {
                    var handles = new WaitHandle[] { stop, changed };
                    int lastAppId = -1;
                    while (true)
                    {
                        int rc = RegNotifyChangeKeyValue(key.Handle, false, RegNotifyChangeLastSet,
                            changed.SafeWaitHandle, true);
                        if (rc != 0) return;
                        if (WaitHandle.WaitAny(handles) == 0) return;
                        // Steam rewrites other values in this key too; only react to RunningAppID.
                        int appId = key.GetValue("RunningAppID") is int i ? i : 0;
                        if (appId == lastAppId) continue;
                        lastAppId = appId;
                        RequestSync();
                    }
                }
            }
            catch (Exception ex)
            {
                _log("Steam key watcher stopped: " + ex.Message);
            }
            finally
            {
                stop.Dispose();
            }
        }

        // ── Formats ───────────────────────────────────────────────────────────

        // State file, next to the config: GameFormat=pcm71 (default) | atmos. Read on every pass, so
        // an edit applies at the next game start without a restart.
        private Target ReadGameTarget()
        {
            try
            {
                if (File.Exists(_statePath))
                {
                    foreach (string line in File.ReadAllLines(_statePath))
                    {
                        string l = line.Trim();
                        if (!l.StartsWith("GameFormat=", StringComparison.OrdinalIgnoreCase)) continue;
                        string v = l.Substring("GameFormat=".Length).Trim().ToLowerInvariant();
                        if (v == "atmos") return Target.Atmos;
                        if (v == "pcm71") return Target.Pcm71;
                    }
                }
                else
                {
                    File.WriteAllText(_statePath,
                        "# Format for the AVR output while a Steam game runs: pcm71 or atmos (Dolby Atmos for Home Theater)\r\n" +
                        "GameFormat=pcm71\r\n");
                }
            }
            catch (Exception ex)
            {
                _log("Game audio state unreadable, using 7.1 PCM: " + ex.Message);
            }
            return Target.Pcm71;
        }

        private static string Describe(Target t)
        {
            switch (t)
            {
                case Target.Pcm71: return "7.1 PCM";
                case Target.Atmos: return "Dolby Atmos for Home Theater";
                default: return "2-channel PCM";
            }
        }

        private static void Spec(Target t, out int channels, out int rate, out int bits, out int mask, out Guid subtype)
        {
            switch (t)
            {
                case Target.Atmos: channels = 8; rate = 192000; bits = 16; mask = 0x63F; subtype = SubtypeDolbyMat; break;
                case Target.Pcm71: channels = 8; rate = 48000; bits = 16; mask = 0x63F; subtype = SubtypePcm; break;
                default: channels = 2; rate = 48000; bits = 16; mask = 0x3; subtype = SubtypePcm; break;
            }
        }

        private static bool CurrentMatches(string id, Target t)
        {
            Spec(t, out int ch, out int rate, out _, out _, out Guid sub);
            var policy = (IPolicyConfig)new PolicyConfigClient();
            try
            {
                if (policy.GetDeviceFormat(id, false, out IntPtr f) != 0 || f == IntPtr.Zero) return false;
                try
                {
                    int curCh = Marshal.ReadInt16(f, 2);
                    int curRate = Marshal.ReadInt32(f, 4);
                    Guid curSub = Guid.Empty;
                    if ((ushort)Marshal.ReadInt16(f, 0) == 0xFFFE && Marshal.ReadInt16(f, 16) >= 22)
                    {
                        byte[] g = new byte[16];
                        Marshal.Copy(IntPtr.Add(f, 24), g, 0, 16);
                        curSub = new Guid(g);
                    }
                    else if (Marshal.ReadInt16(f, 0) == 1) curSub = SubtypePcm;
                    return curCh == ch && curRate == rate && curSub == sub;
                }
                finally { Marshal.FreeCoTaskMem(f); }
            }
            finally { Marshal.ReleaseComObject(policy); }
        }

        // 16-bit 48 kHz: the 24-in-24 PCM variant is refused (0x88890008) by the NVIDIA HDMI endpoint.
        private static int SetFormat(string id, Target t)
        {
            Spec(t, out int ch, out int rate, out int bits, out int mask, out Guid sub);
            IntPtr f = Marshal.AllocCoTaskMem(40);
            var policy = (IPolicyConfig)new PolicyConfigClient();
            try
            {
                int blockAlign = ch * bits / 8;
                Marshal.WriteInt16(f, 0, unchecked((short)0xFFFE));   // WAVE_FORMAT_EXTENSIBLE
                Marshal.WriteInt16(f, 2, (short)ch);
                Marshal.WriteInt32(f, 4, rate);
                Marshal.WriteInt32(f, 8, rate * blockAlign);
                Marshal.WriteInt16(f, 12, (short)blockAlign);
                Marshal.WriteInt16(f, 14, (short)bits);
                Marshal.WriteInt16(f, 16, 22);
                Marshal.WriteInt16(f, 18, (short)bits);
                Marshal.WriteInt32(f, 20, mask);
                Marshal.Copy(sub.ToByteArray(), 0, IntPtr.Add(f, 24), 16);
                return policy.SetDeviceFormat(id, f, f);
            }
            finally
            {
                Marshal.FreeCoTaskMem(f);
                Marshal.ReleaseComObject(policy);
            }
        }

        public void Dispose()
        {
            lock (_lock)
            {
                if (_disposed) return;
                _disposed = true;
                StopWatcher();
                _timer.Dispose();
            }
        }
    }
}
