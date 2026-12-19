using System;
using System.Drawing;
using System.Threading.Tasks;
using System.Windows.Forms;
using System.IO;
using System.Reflection;
using Microsoft.Win32;

namespace HTPCAVRVolume
{
    public partial class HTPCAVRVolume : Form
    {
        private readonly string _configPath = Path.GetDirectoryName(Assembly.GetEntryAssembly().Location) + "\\HTPCAVRVolumeConfig.txt";
        private bool _hotkeysRegistered = false;

        // AVR failure tracking
        private DateTime? _avrFirstFailureTime;
        private bool _avrAlertShown;

        private KeyboardHook hookVolUp;
        private KeyboardHook hookVolDown;
        private KeyboardHook hookToggleMute;

        private volatile AVRDevices.IAVRDevice _AVR;
        private AudioDeviceMonitor _audioMonitor;
        private TVMonitor _tvMonitor;
        private VolumeOSD _volumeOSD;
        private AudioKeepAlive _keepAlive;
        private string _avrAudioDeviceId;   // resolved device ID for the AVR audio endpoint
        private PotPlayerPassthrough _potPlayerSync;
        private PotPlayerPassthrough _lavSync;   // LAV Audio, which PotPlayer uses for codecs set to "System Default"
        private GameAudioFormat _gameAudio;
        private BacklightController _backlight;
        private string _hyperHdrUrl;
        private string _backlightSchedule;
        private string _backlightLocation;
        private string _backlightProcess;
        private ToolStripMenuItem _miSurround;
        private ToolStripMenuItem _miBacklight;
        private ToolTip _toolTip;
        private string _audioStatus = "";
        private bool _loadingConfig;

        public HTPCAVRVolume()
        {
            InitializeComponent();
            Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
            notifyIcon.Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);

            string version = Assembly.GetExecutingAssembly().GetName().Version.ToString(3).Replace(".0", "");
            Text = $"HTPC-AVR-sync v{version}";

            _volumeOSD = new VolumeOSD();
            SetupTooltips();
            BuildTrayMenu();
        }

        private void SetupTooltips()
        {
            _toolTip = new ToolTip { AutoPopDelay = 12000, InitialDelay = 400, ReshowDelay = 200 };
            const string backlightTip =
                "Controls local HyperHDR (localhost:8090) and a WLED LED strip.\n" +
                "- Right-click the tray icon to toggle on/off\n" +
                "- Turns off automatically when the TV powers off\n" +
                "- Turns on when PotPlayer starts while the TV is on after sunset";
            _toolTip.SetToolTip(chkBacklight, backlightTip);
            _toolTip.SetToolTip(lblWledIP, "IP address of your WLED controller (e.g. 192.168.1.50). Click Save to apply.");
            _toolTip.SetToolTip(tbWledIP, "IP address of your WLED controller (e.g. 192.168.1.50). Click Save to apply.");
            _toolTip.SetToolTip(btnBacklightToggle, "Toggle HyperHDR capture/output and WLED strip power now.");
        }

        // Right-click menu on the tray icon. The manual surround and backlight overrides live here
        // because the app normally sits minimised in the tray.
        private void BuildTrayMenu()
        {
            var menu = new ContextMenuStrip();
            _miBacklight = new ToolStripMenuItem("TV Backlight");
            _miBacklight.Click += (s, e) => ToggleBacklight("tray menu");
            menu.Items.Add(_miBacklight);
            _miSurround = new ToolStripMenuItem("Surround now (non-Steam game, DTS film)") { CheckOnClick = true };
            _miSurround.CheckedChanged += (s, e) => SetSurroundOverride(_miSurround.Checked);
            menu.Items.Add(_miSurround);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("Open", null, (s, e) => { Show(); WindowState = FormWindowState.Normal; });
            menu.Opening += (s, e) =>
            {
                bool blReady = _backlight != null && chkBacklight.Checked;
                _miBacklight.Enabled = blReady;
                _miBacklight.Checked = blReady && _backlight.IsOn;
                _miSurround.Enabled = _gameAudio != null && chkGameAudio.Checked;
            };
            notifyIcon.ContextMenuStrip = menu;
        }

        private void SetSurroundOverride(bool on)
        {
            if (_gameAudio == null || !chkGameAudio.Checked) return;
            _gameAudio.SetForceSurround(on);
            AppendLog(on ? "Surround override ON - AVR output stays in the game format until switched off or the TV turns off"
                         : "Surround override OFF");
            UpdateSurroundTip();
        }

        private void ClearSurroundOverride()
        {
            if (_miSurround != null && _miSurround.Checked) _miSurround.Checked = false;   // fires SetSurroundOverride(false)
        }

        private void UpdateSurroundTip() => UpdateAudioStatus(_audioStatus);

        private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
        private const string RunValueName = "HTPCAVRVolume";

        private void LoadStartupCheckbox()
        {
            try
            {
                using (var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, false))
                    chkStartWithWindows.Checked = key?.GetValue(RunValueName) != null;
            }
            catch (Exception ex) { Logger.LogException("LoadStartupCheckbox", ex); }
        }

        private void ChkStartWithWindows_CheckedChanged(object sender, EventArgs e)
        {
            try
            {
                using (var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, true))
                {
                    if (chkStartWithWindows.Checked)
                    {
                        string exePath = Assembly.GetEntryAssembly().Location;
                        key.SetValue(RunValueName, $"\"{exePath}\"");
                        Logger.Log($"Startup enabled: {exePath}");
                    }
                    else
                    {
                        key.DeleteValue(RunValueName, false);
                        Logger.Log("Startup disabled");
                    }
                }
            }
            catch (Exception ex) { Logger.LogException("ChkStartWithWindows_CheckedChanged", ex); }
        }

        private void HTPCAVRVolume_Load(object sender, EventArgs e)
        {
            hookVolUp = new KeyboardHook(Constants.NOMOD, Keys.VolumeUp, this);
            hookVolDown = new KeyboardHook(Constants.NOMOD, Keys.VolumeDown, this);
            hookToggleMute = new KeyboardHook(Constants.NOMOD, Keys.VolumeMute, this);

            LoadStartupCheckbox();

            bool loaded = LoadDevice();
            if (!loaded)
            {
                // No config yet — register hotkeys unconditionally (original behaviour)
                RegisterHotkeys();
            }
        }

        private bool LoadDevice()
        {
            try
            {
                string[] lines = File.ReadAllLines(_configPath);
                if (lines.Length == 0) return false;

                string[] first = lines[0].Split(new char[] { '=' }, 2);
                if (first.Length < 2) return false;

                string deviceType = first[0];
                string ip = first[1];

                cmbDevice.SelectedItem = deviceType;
                tbIP.Text = ip;

                // Dispose previous device (DenonMarantz holds a persistent connection)
                (_AVR as IDisposable)?.Dispose();
                _AVR = null;

                switch (deviceType)
                {
                    case "DenonMarantz":
                        var denon = new AVRDevices.DenonMarantzDevice(ip);
                        denon.StatusChanged  += msg => AppendLog(msg);
                        denon.VolumeChanged  += (level, min, max) => _volumeOSD.ShowVolume(level, min, max);
                        _AVR = denon;
                        break;
                    case "StormAudio":
                        _AVR = new AVRDevices.StormAudioDevice(ip);
                        break;
                }

                string audioDeviceId   = null;
                string audioDeviceName = null;
                string tvIp    = null;
                bool keepAlive = false;
                bool potPlayerSync = false;
                bool gameAudio = false;
                bool backlightEnabled = false;
                string wledIp = null;
                _hyperHdrUrl = null;
                _backlightSchedule = null;
                _backlightLocation = null;
                _backlightProcess = null;
                for (int i = 1; i < lines.Length; i++)
                {
                    int eq = lines[i].IndexOf('=');
                    if (eq < 0) continue;
                    string key = lines[i].Substring(0, eq);
                    string val = lines[i].Substring(eq + 1);
                    if (key == "AudioDevice")
                    {
                        // Format: id|FriendlyName  (pipe-separated; legacy entries have no pipe)
                        int pipe = val.IndexOf('|');
                        if (pipe >= 0) { audioDeviceId = val.Substring(0, pipe); audioDeviceName = val.Substring(pipe + 1); }
                        else             audioDeviceId = val;
                    }
                    if (key == "TVIP")      tvIp    = val;
                    if (key == "KeepAlive") keepAlive = val == "1";
                    if (key == "PotPlayerSync") potPlayerSync = val == "1";
                    if (key == "GameAudioSwitch") gameAudio = val == "1";
                    if (key == "BacklightEnabled") backlightEnabled = val == "1";
                    if (key == "WledIP") wledIp = val;
                    if (key == "HyperHDRUrl") _hyperHdrUrl = val;
                    if (key == "BacklightSchedule") _backlightSchedule = val;
                    if (key == "BacklightLocation") _backlightLocation = val;
                    if (key == "BacklightProcess") _backlightProcess = val;
                }

                if (tvIp != null) tbTVIP.Text = tvIp;
                tbWledIP.Text = wledIp ?? "";
                chkKeepAlive.Checked = keepAlive;
                _loadingConfig = true;
                chkPotPlayerSync.Checked = potPlayerSync;
                chkGameAudio.Checked = gameAudio;
                chkBacklight.Checked = backlightEnabled;
                _loadingConfig = false;
                StartAudioMonitoring(audioDeviceId, audioDeviceName);
                ApplyPotPlayerSync();
                ApplyGameAudio();
                StartTVMonitoring(tvIp);
                ApplyBacklight();
                return true;
            }
            catch { return false; }
        }

        private void StartTVMonitoring(string tvIp)
        {
            _tvMonitor?.Dispose();
            _tvMonitor = null;

            if (string.IsNullOrWhiteSpace(tvIp))
            {
                UpdateTVStatus("Not configured");
                return;
            }

            _tvMonitor = new TVMonitor(tvIp, this);
            _tvMonitor.TVTurnedOn += OnTVTurnedOn;
            _tvMonitor.TVTurnedOff += OnTVTurnedOff;
            _tvMonitor.Start();
            UpdateTVStatus(_tvMonitor.IsTVOn ? "On" : "Off / Standby");
        }

        private void OnTVTurnedOn(object sender, EventArgs e)
        {
            UpdateTVStatus("On");
            var avr = _AVR;
            if (avr == null) return;

            if (avr.IsPoweredOn == true)
            {
                AppendLog("TV turned on — AVR already on, skipping PowerOn");
                return;
            }

            // Feature 5: TV wakes first; wait 2 s before powering on the AVR so
            // the GPU sees the TV's EDID before the AVR comes online, preventing
            // Windows from falling back to a generic 1024x768 resolution.
            AppendLog("TV turned on — powering on AVR in 2 s");
            Task.Delay(2000).ContinueWith(_ =>
            {
                if (IsDisposed || avr != _AVR) return;
                if (avr.IsPoweredOn == true)
                {
                    AppendLog("AVR already on — skipping delayed PowerOn");
                    return;
                }
                SendAVRCommand(() => avr.PowerOn());
            });
        }

        private void OnTVTurnedOff(object sender, EventArgs e)
        {
            UpdateTVStatus("Off / Standby");
            ClearSurroundOverride();
            _backlight?.TurnOff("TV turned off");
            var avr = _AVR;
            if (avr == null) return;

            if (avr.IsPoweredOn == false)
            {
                AppendLog("TV turned off — AVR already off, skipping PowerOff");
                return;
            }

            AppendLog("TV turned off — sending PowerOff to AVR");
            SendAVRCommand(() => avr.PowerOff());
        }

        private void UpdateTVStatus(string status)
        {
            lblTVStatus.Text = "TV: " + status;
        }

        private void StartAudioMonitoring(string audioDeviceId, string audioDeviceName = null)
        {
            _audioMonitor?.Dispose();
            _audioMonitor = null;

            if (string.IsNullOrEmpty(audioDeviceId))
            {
                RegisterHotkeys();
                UpdateAudioStatus("Not configured");
                return;
            }

            _audioMonitor = new AudioDeviceMonitor(this);
            _audioMonitor.AVRBecameActive += OnAVRBecameActive;
            _audioMonitor.AVRBecameInactive += OnAVRBecameInactive;
            string resolvedId = _audioMonitor.Start(audioDeviceId, audioDeviceName);

            // If Start() resolved the device to a new GUID via name matching,
            // persist the updated ID to config so future starts don't need to re-resolve.
            if (resolvedId != audioDeviceId && !string.IsNullOrEmpty(resolvedId))
            {
                AppendLog($"Device GUID changed — auto-saving updated ID");
                SaveAudioDeviceToConfig(resolvedId, audioDeviceName);
            }

            _avrAudioDeviceId = resolvedId ?? audioDeviceId;

            // Configs saved before v3.4 have no device name (the lookup was broken), which leaves the
            // find-by-name recovery nothing to match. Record it now while the ID is still valid.
            if (string.IsNullOrEmpty(audioDeviceName))
            {
                string name = AudioDeviceMonitor.GetDeviceFriendlyName(_avrAudioDeviceId);
                if (!string.IsNullOrEmpty(name))
                {
                    AppendLog($"AVR audio device name recorded: {name}");
                    SaveAudioDeviceToConfig(_avrAudioDeviceId, name);
                }
            }

            if (_audioMonitor.IsAVRActive)
            {
                RegisterHotkeys();
                UpdateAudioStatus("Active");
                StartKeepAliveIfEnabled();
            }
            else
            {
                UnregisterHotkeys();
                UpdateAudioStatus("Inactive (hotkeys paused)");
            }
        }

        private void RegisterHotkeys()
        {
            if (_hotkeysRegistered) return;
            bool up   = hookVolUp.Register();
            bool down = hookVolDown.Register();
            bool mute = hookToggleMute.Register();
            Logger.Log($"RegisterHotkeys: up={up} down={down} mute={mute}");
            if (!up || !down || !mute)
            {
                // Registration failed — another app holds the keys.
                // Unregister any that did succeed and schedule a retry.
                if (up)   hookVolUp.Unregister();
                if (down) hookVolDown.Unregister();
                if (mute) hookToggleMute.Unregister();
                AppendLog("Hotkey registration failed — will retry in 5 s (another app may hold the keys)");
                var t = new System.Windows.Forms.Timer { Interval = 5000 };
                t.Tick += (s, e) => { t.Stop(); t.Dispose(); RegisterHotkeys(); };
                t.Start();
                return;
            }
            _hotkeysRegistered = true;
        }

        private void UnregisterHotkeys()
        {
            if (!_hotkeysRegistered) return;
            hookVolUp.Unregister();
            hookVolDown.Unregister();
            hookToggleMute.Unregister();
            _hotkeysRegistered = false;
            Logger.Log("UnregisterHotkeys: done");
        }

        private void OnAVRBecameActive(object sender, EventArgs e)
        {
            AppendLog("Audio output: AVR active — hotkeys enabled");
            try
            {
                RegisterHotkeys();
                UpdateAudioStatus("Active");

                // Wait 1s: Windows restores its remembered per-device volume after the switch.
                // We must let that settle before overriding to 100%.
                var timer = new System.Windows.Forms.Timer { Interval = 1000 };
                timer.Tick += (ts, te) =>
                {
                    timer.Stop();
                    timer.Dispose();
                    Logger.Log("OnAVRBecameActive: deferred SetMasterVolumeToMax firing");
                    AudioDeviceMonitor.SetMasterVolumeToMax();
                };
                timer.Start();

                StartKeepAliveIfEnabled();
                _potPlayerSync?.RequestSync();
                _lavSync?.RequestSync();
                _gameAudio?.RequestSync();
                Logger.Log("OnAVRBecameActive: done");
            }
            catch (Exception ex)
            {
                Logger.LogException("OnAVRBecameActive", ex);
            }
        }

        private void OnAVRBecameInactive(object sender, EventArgs e)
        {
            AppendLog("Audio output: switched away from AVR — hotkeys paused");
            try
            {
                UnregisterHotkeys();
                StopKeepAlive();
                UpdateAudioStatus("Inactive (hotkeys paused)");
                _potPlayerSync?.RequestSync();
                _lavSync?.RequestSync();
                _gameAudio?.RequestSync();
                Logger.Log("OnAVRBecameInactive: done");
            }
            catch (Exception ex)
            {
                Logger.LogException("OnAVRBecameInactive", ex);
            }
        }

        private void StartKeepAliveIfEnabled()
        {
            StopKeepAlive();
            if (chkKeepAlive.Checked && !string.IsNullOrEmpty(_avrAudioDeviceId))
            {
                _keepAlive = new AudioKeepAlive(_avrAudioDeviceId);
                AppendLog("Keep-alive: started");
            }
        }

        private void StopKeepAlive([System.Runtime.CompilerServices.CallerMemberName] string caller = "")
        {
            if (_keepAlive != null)
            {
                Logger.Log($"StopKeepAlive: called from {caller}");
                _keepAlive.Dispose();
                _keepAlive = null;
            }
        }

        private void ChkKeepAlive_CheckedChanged(object sender, EventArgs e)
        {
            if (_audioMonitor != null && _audioMonitor.IsAVRActive)
            {
                if (chkKeepAlive.Checked) StartKeepAliveIfEnabled();
                else                      StopKeepAlive();
            }
        }

        // ── PotPlayer pass-through sync (opt-in) ──────────────────────────────

        private void ChkPotPlayerSync_CheckedChanged(object sender, EventArgs e)
        {
            if (_loadingConfig) return;
            SetConfigValue("PotPlayerSync", chkPotPlayerSync.Checked ? "1" : "0");
            ApplyPotPlayerSync();
        }

        private void ApplyPotPlayerSync()
        {
            if (chkPotPlayerSync.Checked)
            {
                if (_potPlayerSync == null)
                {
                    string statePath = Path.Combine(Path.GetDirectoryName(_configPath), "HTPCAVRVolumePotPlayer.txt");
                    _potPlayerSync = new PotPlayerPassthrough(IsAVROutputActive, AppendLog, statePath);
                }
                if (_lavSync == null)
                {
                    // PotPlayer hands codecs set to "System Default" (Filter Control -> Audio Decoder) to the
                    // standalone LAV Audio Decoder, which bit-streams by its own global switches.
                    string lavState = Path.Combine(Path.GetDirectoryName(_configPath), "HTPCAVRVolumeLAV.txt");
                    _lavSync = new PotPlayerPassthrough(IsAVROutputActive, AppendLog, lavState,
                        @"Software\LAV\Audio", PotPlayerPassthrough.DefaultProcessName, "Bitstreaming", "LAV Audio");
                }
                if (_audioMonitor == null)
                    AppendLog("PotPlayer pass-through sync needs the AVR audio device: click Save while the AVR is the default output");
                _potPlayerSync.SetEnabled(true);
                _potPlayerSync.RequestSync();
                _lavSync.SetEnabled(true);
                _lavSync.RequestSync();
            }
            else
            {
                _potPlayerSync?.SetEnabled(false);
                _lavSync?.SetEnabled(false);
            }
        }

        // ── Game audio switch (opt-in): 2-channel on the desktop, surround while a Steam game runs ──

        private void ChkGameAudio_CheckedChanged(object sender, EventArgs e)
        {
            if (_loadingConfig) return;
            SetConfigValue("GameAudioSwitch", chkGameAudio.Checked ? "1" : "0");
            ApplyGameAudio();
        }

        private void ApplyGameAudio()
        {
            if (chkGameAudio.Checked)
            {
                if (_gameAudio == null)
                {
                    string statePath = Path.Combine(Path.GetDirectoryName(_configPath), "HTPCAVRVolumeGameAudio.txt");
                    _gameAudio = new GameAudioFormat(() => _avrAudioDeviceId, IsAVROutputActive, AppendLog, statePath);
                }
                if (_audioMonitor == null)
                    AppendLog("Game audio switch needs the AVR audio device: click Save while the AVR is the default output");
                _gameAudio.SetEnabled(true);
                _gameAudio.RequestSync();
            }
            else
            {
                ClearSurroundOverride();
                _gameAudio?.SetEnabled(false);
            }
        }

        // -- TV backlight (opt-in): HyperHDR + WLED control --

        private void ChkBacklight_CheckedChanged(object sender, EventArgs e)
        {
            UpdateBacklightControls();
            if (_loadingConfig) return;
            SetConfigValue("BacklightEnabled", chkBacklight.Checked ? "1" : "0");
            ApplyBacklight();
        }

        private void BtnBacklightToggle_Click(object sender, EventArgs e)
        {
            ToggleBacklight("window button");
        }

        private void ToggleBacklight(string source)
        {
            if (_backlight == null || !chkBacklight.Checked) return;
            _backlight.Toggle(source);
        }

        private void UpdateBacklightControls()
        {
            bool enabled = chkBacklight.Checked;
            tbWledIP.Enabled = enabled;
            btnBacklightToggle.Enabled = enabled && _backlight != null;
            if (btnBacklightToggle.Enabled)
                btnBacklightToggle.Text = _backlight.IsOn ? "Lights Off" : "Lights On";
            else
                btnBacklightToggle.Text = "Lights On/Off";
        }

        private void ApplyBacklight()
        {
            _backlight?.Dispose();
            _backlight = null;

            if (chkBacklight.Checked)
            {
                string wledIp = tbWledIP.Text.Trim();
                if (string.IsNullOrWhiteSpace(wledIp))
                {
                    AppendLog("TV backlight enabled - enter WLED IP and click Save");
                }
                else
                {
                    _backlight = new BacklightController(
                        wledIp,
                        _hyperHdrUrl,
                        _backlightSchedule,
                        _backlightLocation,
                        _backlightProcess,
                        () => _tvMonitor == null || _tvMonitor.IsTVOn,
                        AppendLog,
                        isOn =>
                        {
                            if (IsHandleCreated && !IsDisposed)
                                BeginInvoke((Action)(() => UpdateBacklightControls()));
                        });
                    _backlight.Start();
                }
            }

            UpdateBacklightControls();
        }

        // Reuses the default-endpoint tracking that pauses the hotkeys. null = cannot tell
        // (no AVR audio device saved, or no output device at all): leave PotPlayer alone.
        private bool? IsAVROutputActive()
        {
            AudioDeviceMonitor monitor = _audioMonitor;
            if (monitor == null) return null;
            if (AudioDeviceMonitor.GetCurrentDefaultDeviceId() == null) return null;
            return monitor.IsAVRActive;
        }

        private void UpdateAudioStatus(string status)
        {
            _audioStatus = status;
            lblAudioStatus.Text = "Audio: " + status;
            string tip = "HTPC-AVR-sync - " + status + (_miSurround != null && _miSurround.Checked ? " - surround" : "");
            notifyIcon.Text = tip.Length > 63 ? tip.Substring(0, 63) : tip;
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == Constants.WM_HOTKEY_MSG_ID)
            {
                Keys k = GetKey(m.LParam);
                Logger.Log($"WndProc: WM_HOTKEY key={k} avrNull={_AVR == null}");
                switch (k)
                {
                    case Keys.VolumeUp:
                        SendAVRCommand(() => _AVR.VolUp());
                        break;
                    case Keys.VolumeDown:
                        SendAVRCommand(() => _AVR.VolDown());
                        break;
                    case Keys.VolumeMute:
                        SendAVRCommand(() => _AVR.ToggleMute());
                        break;
                }
            }
            base.WndProc(ref m);
        }

        private Keys GetKey(IntPtr LParam)
        {
            return (Keys)((LParam.ToInt32()) >> 16);
        }

        private void SaveAudioDeviceToConfig(string deviceId, string deviceName)
        {
            try
            {
                string audioVal = string.IsNullOrEmpty(deviceName) ? deviceId : deviceId + "|" + deviceName;
                if (File.Exists(_configPath))
                {
                    SetConfigValue("AudioDevice", audioVal);
                    return;
                }
                File.WriteAllText(_configPath,
                    cmbDevice.SelectedItem?.ToString() + "=" + tbIP.Text
                    + "\r\nAudioDevice=" + audioVal + "\r\nTVIP=" + tbTVIP.Text.Trim());
            }
            catch { }
        }

        // Replaces (or appends) one key=value line of an existing config, leaving the first line
        // (AVR type and IP) and every other setting as they are.
        private void SetConfigValue(string key, string value)
        {
            try
            {
                if (!File.Exists(_configPath)) return;   // nothing saved yet: Save writes everything
                var lines = new System.Collections.Generic.List<string>(File.ReadAllLines(_configPath));
                if (lines.Count == 0) return;
                bool replaced = false;
                for (int i = 1; i < lines.Count; i++)
                {
                    if (!lines[i].StartsWith(key + "=")) continue;
                    lines[i] = key + "=" + value;
                    replaced = true;
                }
                if (!replaced) lines.Add(key + "=" + value);
                File.WriteAllText(_configPath, string.Join("\r\n", lines));
            }
            catch (Exception ex) { Logger.LogException("SetConfigValue", ex); }
        }

        // The AudioDevice value currently in the config ("id|name" or a bare id), or null.
        private string ReadSavedAudioDevice()
        {
            try
            {
                if (!File.Exists(_configPath)) return null;
                foreach (string line in File.ReadAllLines(_configPath))
                    if (line.StartsWith("AudioDevice=")) return line.Substring("AudioDevice=".Length);
            }
            catch (Exception ex) { Logger.LogException("ReadSavedAudioDevice", ex); }
            return null;
        }

        // Save binds "the AVR output" to whatever is the Windows default right now. Clicking it while
        // headphones are the default used to make the app treat the headphones as the AVR: volume
        // keys went to the AVR and PotPlayer kept bit-streaming to the headphones. So when the
        // default is not the saved AVR output, ask. Returns the AudioDevice value to write, or null
        // to cancel the save.
        private string ChooseAudioDeviceForSave()
        {
            string savedVal  = ReadSavedAudioDevice();
            string savedId   = savedVal;
            string savedName = null;
            int pipe = savedVal?.IndexOf('|') ?? -1;
            if (pipe >= 0) { savedId = savedVal.Substring(0, pipe); savedName = savedVal.Substring(pipe + 1); }

            string currentId = AudioDeviceMonitor.GetCurrentDefaultDeviceId();
            if (string.IsNullOrEmpty(currentId))
            {
                // No output device at all: keep what is saved rather than clearing it.
                Logger.Log("Save: no default output device - keeping the saved audio device");
                return savedVal ?? "";
            }

            string currentName = AudioDeviceMonitor.GetDeviceFriendlyName(currentId);
            string currentVal  = string.IsNullOrEmpty(currentName) ? currentId : currentId + "|" + currentName;

            // First save, or the AVR is the default output: nothing to ask.
            if (string.IsNullOrEmpty(savedId) || savedId == currentId) return currentVal;

            string savedLabel = AudioDeviceMonitor.GetDeviceFriendlyName(savedId) ?? savedName ?? savedId;
            string currentLabel = currentName ?? currentId;
            DialogResult answer = MessageBox.Show(this,
                $"The default audio output is \"{currentLabel}\", not the saved AVR output \"{savedLabel}\".\n\n" +
                $"Yes: use \"{currentLabel}\" as the AVR output from now on.\n" +
                $"No: keep \"{savedLabel}\" and save the other settings.\n" +
                "Cancel: do not save.",
                "HTPC-AVR-sync: change the AVR output?",
                MessageBoxButtons.YesNoCancel, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2);

            Logger.Log($"Save: default '{currentLabel}' differs from saved '{savedLabel}' - answer {answer}");
            if (answer == DialogResult.Yes) return currentVal;
            if (answer == DialogResult.No)  return savedVal;
            return null;
        }

        private void BtnSave_Click(object sender, EventArgs e)
        {
            try
            {
                string audioVal = ChooseAudioDeviceForSave();
                if (audioVal == null) return;
                string configText = cmbDevice.SelectedItem.ToString() + "=" + tbIP.Text
                    + "\r\nAudioDevice=" + audioVal
                    + "\r\nTVIP=" + tbTVIP.Text.Trim()
                    + "\r\nKeepAlive=" + (chkKeepAlive.Checked ? "1" : "0")
                    + "\r\nPotPlayerSync=" + (chkPotPlayerSync.Checked ? "1" : "0")
                    + "\r\nGameAudioSwitch=" + (chkGameAudio.Checked ? "1" : "0")
                    + "\r\nBacklightEnabled=" + (chkBacklight.Checked ? "1" : "0")
                    + "\r\nWledIP=" + tbWledIP.Text.Trim();
                if (!string.IsNullOrWhiteSpace(_hyperHdrUrl))
                    configText += "\r\nHyperHDRUrl=" + _hyperHdrUrl.Trim();
                if (!string.IsNullOrWhiteSpace(_backlightSchedule))
                    configText += "\r\nBacklightSchedule=" + _backlightSchedule.Trim();
                if (!string.IsNullOrWhiteSpace(_backlightLocation))
                    configText += "\r\nBacklightLocation=" + _backlightLocation.Trim();
                if (!string.IsNullOrWhiteSpace(_backlightProcess))
                    configText += "\r\nBacklightProcess=" + _backlightProcess.Trim();
                File.WriteAllText(_configPath, configText);
                Logger.Log($"Saved audio device: {audioVal}");
                LoadDevice();
            }
            catch
            {
                MessageBox.Show("Try running as Administrator and saving your config again.", "Error saving config");
            }
        }

        private void BtnVolUp_Click(object sender, EventArgs e)
        {
            SendAVRCommand(() => _AVR.VolUp());
        }

        private void BtnVolDown_Click(object sender, EventArgs e)
        {
            SendAVRCommand(() => _AVR.VolDown());
        }

        private void BtnToggleMute_Click(object sender, EventArgs e)
        {
            SendAVRCommand(() => _AVR.ToggleMute());
        }

        private void BtnAVROn_Click(object sender, EventArgs e)
        {
            SendAVRCommand(() => _AVR.PowerOn());
        }

        private void BtnAVROff_Click(object sender, EventArgs e)
        {
            SendAVRCommand(() => _AVR.PowerOff());
        }

        // ── AVR command dispatch ──────────────────────────────────────────────

        private void SendAVRCommand(Action cmd)
        {
            if (_AVR == null) return;
            Task.Run(() =>
            {
                try
                {
                    cmd();
                    // Success — clear failure streak
                    _avrFirstFailureTime = null;
                    _avrAlertShown = false;
                }
                catch (Exception ex)
                {
                    Logger.LogException("SendAVRCommand", ex);
                    HandleAVRFailure(ex.Message);
                }
            });
        }

        private void HandleAVRFailure(string message)
        {
            if (_avrFirstFailureTime == null)
                _avrFirstFailureTime = DateTime.Now;

            AppendLog("AVR error: " + message);

            if (!_avrAlertShown &&
                (DateTime.Now - _avrFirstFailureTime.Value).TotalSeconds >= 30)
            {
                _avrAlertShown = true;
                BeginInvoke((Action)(() =>
                    notifyIcon.ShowBalloonTip(5000, "HTPC-AVR-sync",
                        "AVR unreachable for 30+ seconds", ToolTipIcon.Warning)));
            }
        }

        // ── UI log ────────────────────────────────────────────────────────────

        private const int LogUiMaxLines  = 100;
        private const int LogUiTrimLines = 20;   // drop this many oldest lines when the cap is hit

        private void AppendLog(string message)
        {
            string line = $"[{DateTime.Now:HH:mm:ss}] {message}";
            Logger.Log(line);
            if (IsHandleCreated && !IsDisposed)
                BeginInvoke((Action)(() =>
                {
                    rtbLog.AppendText(line + Environment.NewLine);

                    // Trim oldest lines so the in-memory control never grows unbounded.
                    if (rtbLog.Lines.Length > LogUiMaxLines)
                    {
                        string[] kept = new string[rtbLog.Lines.Length - LogUiTrimLines];
                        Array.Copy(rtbLog.Lines, LogUiTrimLines, kept, 0, kept.Length);
                        rtbLog.Lines = kept;
                    }

                    rtbLog.ScrollToCaret();
                }));
        }

        private void HTPCAVRVolume_FormClosed(object sender, FormClosedEventArgs e)
        {
            _tvMonitor?.Dispose();
            _backlight?.Dispose();
            _potPlayerSync?.Dispose();
            _lavSync?.Dispose();
            _gameAudio?.Dispose();
            _audioMonitor?.Dispose();
            (_AVR as IDisposable)?.Dispose();
            _volumeOSD?.Dispose();
            _toolTip?.Dispose();
            StopKeepAlive();
            UnregisterHotkeys();
        }

        private void NotifyIcon_MouseDoubleClick(object sender, MouseEventArgs e)
        {
            Show();
            WindowState = FormWindowState.Normal;
        }

        private void HTPCAVRVolume_Resize(object sender, EventArgs e)
        {
            if (FormWindowState.Minimized == WindowState)
            {
                notifyIcon.Visible = true;
                Hide();
            }
            else if (FormWindowState.Normal == WindowState)
            {
                notifyIcon.Visible = false;
            }
        }

        private void HTPCAVRVolume_Shown(object sender, EventArgs e)
        {
            if (cmbDevice.SelectedItem != null)
            {
                WindowState = FormWindowState.Minimized;
            }
        }
    }
}
