using System;
using System.Diagnostics;
using System.Globalization;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace HTPCAVRVolume
{
    /// <summary>
    /// Controls a TV LED backlight driven by HyperHDR (local JSON-RPC) and WLED (HTTP JSON API).
    ///
    /// One shared On/Off path handles every trigger:
    /// - Manual toggle from the tray menu (or main window)
    /// - Auto-off when the TV turns off (called by HTPCAVRVolume.OnTVTurnedOff)
    /// - Auto-on when PotPlayer (or configured media player) starts while the TV is on and it is dark
    ///
    /// Fully local: requires no home-automation hub or internet access.
    /// </summary>
    internal sealed class BacklightController : IDisposable
    {
        public const string DefaultHyperHdrUrl = "http://127.0.0.1:8090";
        public const string DefaultSchedule = "sunset";
        public const string DefaultProcessName = "PotPlayerMini64";

        // Fallback dark window when schedule is "sunset" and no BacklightLocation=lat,lon is configured.
        private static readonly TimeSpan FallbackDarkStart = new TimeSpan(18, 30, 0);
        private static readonly TimeSpan FallbackDarkEnd = new TimeSpan(7, 0, 0);

        private const int PollIntervalMs = 3000;
        private const int HttpTimeoutSeconds = 3;

        private readonly string _wledIp;
        private readonly string _hyperHdrUrl;
        private readonly string _schedule;
        private readonly string _location;
        private readonly string _processName;
        private readonly Func<bool> _isTvOn;
        private readonly Action<string> _log;
        private readonly Action<bool> _stateChanged;

        private readonly HttpClient _http;
        private readonly SemaphoreSlim _opLock = new SemaphoreSlim(1, 1);
        private System.Threading.Timer _pollTimer;
        private bool _processWasRunning;
        private int _polling;
        private volatile bool _isOn;
        private volatile bool _disposed;

        public bool IsOn => _isOn;

        public BacklightController(
            string wledIp,
            string hyperHdrUrl,
            string schedule,
            string location,
            string processName,
            Func<bool> isTvOn,
            Action<string> log,
            Action<bool> stateChanged = null)
        {
            _wledIp = (wledIp ?? "").Trim();
            _hyperHdrUrl = string.IsNullOrWhiteSpace(hyperHdrUrl)
                ? DefaultHyperHdrUrl
                : hyperHdrUrl.Trim().TrimEnd('/');
            _schedule = string.IsNullOrWhiteSpace(schedule) ? DefaultSchedule : schedule.Trim();
            _location = (location ?? "").Trim();
            _processName = string.IsNullOrWhiteSpace(processName) ? DefaultProcessName : processName.Trim();
            _isTvOn = isTvOn ?? (() => true);
            _log = log ?? (_ => { });
            _stateChanged = stateChanged;

            _http = new HttpClient { Timeout = TimeSpan.FromSeconds(HttpTimeoutSeconds) };
        }

        public void Start()
        {
            if (_disposed) return;
            _processWasRunning = IsProcessRunning(_processName);
            _pollTimer = new System.Threading.Timer(PollProcess, null, PollIntervalMs, PollIntervalMs);
            Task.Run(() => RefreshStateAsync());
            _log($"TV backlight ready (WLED={_wledIp}, HyperHDR={_hyperHdrUrl}, schedule={DescribeSchedule()})");
        }

        public void Toggle(string reason = "manual")
        {
            if (_isOn) TurnOff(reason);
            else       TurnOn(reason);
        }

        public void TurnOn(string reason)
        {
            if (_disposed) return;
            Task.Run(() => SetStateAsync(true, reason));
        }

        public void TurnOff(string reason)
        {
            if (_disposed) return;
            Task.Run(() => SetStateAsync(false, reason));
        }

        private async Task SetStateAsync(bool on, string reason)
        {
            if (_disposed) return;
            await _opLock.WaitAsync().ConfigureAwait(false);
            try
            {
                if (_disposed) return;

                bool wledOk;
                bool hyperOk;

                if (on)
                {
                    // Turn WLED on first (and clear any live override) so it accepts incoming HyperHDR frames.
                    wledOk = await SetWledStateAsync(true).ConfigureAwait(false);
                    bool allOk = await SetHyperHdrComponentAsync("ALL", true).ConfigureAwait(false);
                    bool grabOk = await SetHyperHdrComponentAsync("SYSTEMGRABBER", true).ConfigureAwait(false);
                    bool ledOk = await SetHyperHdrComponentAsync("LEDDEVICE", true).ConfigureAwait(false);
                    hyperOk = allOk && grabOk && ledOk;
                }
                else
                {
                    // Stop HyperHDR capture & LED output first so no trailing UDP frame wakes WLED back up.
                    bool ledOk = await SetHyperHdrComponentAsync("LEDDEVICE", false).ConfigureAwait(false);
                    bool grabOk = await SetHyperHdrComponentAsync("SYSTEMGRABBER", false).ConfigureAwait(false);
                    hyperOk = ledOk || grabOk;
                    if (hyperOk)
                        await Task.Delay(150).ConfigureAwait(false);
                    wledOk = await SetWledStateAsync(false).ConfigureAwait(false);
                }

                _isOn = on;
                _stateChanged?.Invoke(on);

                string target = on ? "ON" : "OFF";
                if (hyperOk && wledOk)
                    _log($"TV backlight {target} ({reason})");
                else
                    _log($"TV backlight {target} ({reason}) - partial (HyperHDR={(hyperOk ? "ok" : "unreachable")}, WLED={(wledOk ? "ok" : "unreachable")})");
            }
            catch (Exception ex)
            {
                Logger.LogException("BacklightController.SetStateAsync", ex);
                _log($"TV backlight error ({reason}): {ex.Message}");
            }
            finally
            {
                _opLock.Release();
            }
        }

        private async Task RefreshStateAsync()
        {
            if (_disposed) return;
            await _opLock.WaitAsync().ConfigureAwait(false);
            try
            {
                if (_disposed) return;
                bool? hyperOn = await QueryHyperHdrLedDeviceAsync().ConfigureAwait(false);
                bool? wledOn = await QueryWledOnAsync().ConfigureAwait(false);

                bool state = (hyperOn == true) || (wledOn == true);
                _isOn = state;
                _stateChanged?.Invoke(state);
                Logger.Log($"BacklightController.RefreshState: hyperHDR={hyperOn?.ToString() ?? "n/a"} wled={wledOn?.ToString() ?? "n/a"} -> isOn={state}");
            }
            catch (Exception ex)
            {
                Logger.Log($"BacklightController.RefreshState failed: {ex.Message}");
            }
            finally
            {
                _opLock.Release();
            }
        }

        private async Task<bool> SetHyperHdrComponentAsync(string component, bool state)
        {
            try
            {
                string body = "{\"command\":\"componentstate\",\"componentstate\":{\"component\":\""
                    + component + "\",\"state\":" + (state ? "true" : "false") + "}}";
                using (var content = new StringContent(body, Encoding.UTF8, "application/json"))
                using (var resp = await _http.PostAsync(_hyperHdrUrl + "/json-rpc", content).ConfigureAwait(false))
                {
                    if (!resp.IsSuccessStatusCode) return false;
                    string text = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                    return text.IndexOf("\"success\":true", StringComparison.OrdinalIgnoreCase) >= 0
                        || text.IndexOf("\"success\": true", StringComparison.OrdinalIgnoreCase) >= 0;
                }
            }
            catch (Exception ex)
            {
                Logger.Log($"BacklightController: HyperHDR {component}={state} failed - {ex.Message}");
                return false;
            }
        }

        private async Task<bool?> QueryHyperHdrLedDeviceAsync()
        {
            try
            {
                const string body = "{\"command\":\"serverinfo\"}";
                using (var content = new StringContent(body, Encoding.UTF8, "application/json"))
                using (var resp = await _http.PostAsync(_hyperHdrUrl + "/json-rpc", content).ConfigureAwait(false))
                {
                    if (!resp.IsSuccessStatusCode) return null;
                    string text = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                    // Look for LEDDEVICE component enabled state in serverinfo JSON.
                    Match m = Regex.Match(text,
                        "\"enabled\"\\s*:\\s*(true|false)\\s*,\\s*\"name\"\\s*:\\s*\"LEDDEVICE\"|\"name\"\\s*:\\s*\"LEDDEVICE\"\\s*,\\s*\"enabled\"\\s*:\\s*(true|false)",
                        RegexOptions.IgnoreCase);
                    if (!m.Success) return null;
                    string val = !string.IsNullOrEmpty(m.Groups[1].Value) ? m.Groups[1].Value : m.Groups[2].Value;
                    return string.Equals(val, "true", StringComparison.OrdinalIgnoreCase);
                }
            }
            catch
            {
                return null;
            }
        }

        private async Task<bool> SetWledStateAsync(bool on)
        {
            if (string.IsNullOrWhiteSpace(_wledIp)) return false;
            try
            {
                string body = on ? "{\"on\":true,\"lor\":0}" : "{\"on\":false,\"lor\":0}";
                using (var content = new StringContent(body, Encoding.UTF8, "application/json"))
                using (var resp = await _http.PostAsync($"http://{_wledIp}/json/state", content).ConfigureAwait(false))
                {
                    return resp.IsSuccessStatusCode;
                }
            }
            catch (Exception ex)
            {
                Logger.Log($"BacklightController: WLED on={on} ({_wledIp}) failed - {ex.Message}");
                return false;
            }
        }

        private async Task<bool?> QueryWledOnAsync()
        {
            if (string.IsNullOrWhiteSpace(_wledIp)) return null;
            try
            {
                using (var resp = await _http.GetAsync($"http://{_wledIp}/json/state").ConfigureAwait(false))
                {
                    if (!resp.IsSuccessStatusCode) return null;
                    string text = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                    Match m = Regex.Match(text, "\"on\"\\s*:\\s*(true|false)", RegexOptions.IgnoreCase);
                    if (!m.Success) return null;
                    return string.Equals(m.Groups[1].Value, "true", StringComparison.OrdinalIgnoreCase);
                }
            }
            catch
            {
                return null;
            }
        }

        // -- Media player watcher (auto-on when PotPlayer starts while TV is on & dark) --

        private void PollProcess(object state)
        {
            if (_disposed) return;
            if (Interlocked.CompareExchange(ref _polling, 1, 0) != 0) return;

            try
            {
                bool running = IsProcessRunning(_processName);
                bool started = running && !_processWasRunning;
                _processWasRunning = running;

                if (!started) return;

                if (!_isTvOn())
                {
                    _log($"TV backlight: {_processName} started, but TV is off - skipping");
                    return;
                }

                if (!IsDarkNow(DateTime.Now))
                {
                    _log($"TV backlight: {_processName} started during daytime - skipping");
                    return;
                }

                if (_isOn)
                {
                    Logger.Log($"BacklightController: {_processName} started - backlight already on");
                    return;
                }

                TurnOn($"{_processName} started after sunset");
            }
            catch (Exception ex)
            {
                Logger.LogException("BacklightController.PollProcess", ex);
            }
            finally
            {
                Interlocked.Exchange(ref _polling, 0);
            }
        }

        private static bool IsProcessRunning(string processName)
        {
            Process[] procs = null;
            try
            {
                procs = Process.GetProcessesByName(processName);
                return procs.Length > 0;
            }
            catch
            {
                return false;
            }
            finally
            {
                if (procs != null)
                {
                    foreach (Process p in procs)
                    {
                        try { p.Dispose(); } catch { }
                    }
                }
            }
        }

        // -- Dark-hours check (offline solar elevation or fixed HH:mm-HH:mm window) --

        public bool IsDarkNow(DateTime localNow)
        {
            if (string.Equals(_schedule, "always", StringComparison.OrdinalIgnoreCase))
                return true;

            if (TryParseWindow(_schedule, out TimeSpan start, out TimeSpan end))
                return IsInTimeWindow(localNow.TimeOfDay, start, end);

            if (TryParseLocation(_location, out double lat, out double lon))
                return SolarElevationDegrees(localNow.ToUniversalTime(), lat, lon) < -0.833;

            // Default "sunset" without coordinates: conservative evening-to-morning window.
            return IsInTimeWindow(localNow.TimeOfDay, FallbackDarkStart, FallbackDarkEnd);
        }

        private string DescribeSchedule()
        {
            if (string.Equals(_schedule, "always", StringComparison.OrdinalIgnoreCase))
                return "always";
            if (TryParseWindow(_schedule, out TimeSpan start, out TimeSpan end))
                return $"{start:hh\\:mm}-{end:hh\\:mm}";
            if (TryParseLocation(_location, out _, out _))
                return "sunset-sunrise (location)";
            return $"{FallbackDarkStart:hh\\:mm}-{FallbackDarkEnd:hh\\:mm} (default)";
        }

        private static bool IsInTimeWindow(TimeSpan now, TimeSpan start, TimeSpan end)
        {
            if (start <= end)
                return now >= start && now < end;
            // Overnight window, e.g. 18:30-07:00
            return now >= start || now < end;
        }

        private static bool TryParseWindow(string s, out TimeSpan start, out TimeSpan end)
        {
            start = TimeSpan.Zero;
            end = TimeSpan.Zero;
            if (string.IsNullOrWhiteSpace(s)) return false;
            string[] parts = s.Split('-');
            if (parts.Length != 2) return false;
            return TimeSpan.TryParseExact(parts[0].Trim(), @"hh\:mm", CultureInfo.InvariantCulture, out start)
                && TimeSpan.TryParseExact(parts[1].Trim(), @"hh\:mm", CultureInfo.InvariantCulture, out end);
        }

        private static bool TryParseLocation(string s, out double lat, out double lon)
        {
            lat = 0;
            lon = 0;
            if (string.IsNullOrWhiteSpace(s)) return false;
            string[] parts = s.Split(',');
            if (parts.Length != 2) return false;
            return double.TryParse(parts[0].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out lat)
                && double.TryParse(parts[1].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out lon)
                && lat >= -90.0 && lat <= 90.0
                && lon >= -180.0 && lon <= 180.0;
        }

        /// <summary>
        /// USNO/NOAA low-precision solar elevation angle (degrees above horizon, accurate to ~1-2 min).
        /// Official sunset/sunrise (including atmospheric refraction and solar radius) is -0.833 deg.
        /// </summary>
        private static double SolarElevationDegrees(DateTime utc, double latDeg, double lonDeg)
        {
            const double Deg2Rad = Math.PI / 180.0;
            const double Rad2Deg = 180.0 / Math.PI;

            double d = (utc - new DateTime(2000, 1, 1, 12, 0, 0, DateTimeKind.Utc)).TotalDays;
            double meanLong = NormalizeDegrees(280.460 + 0.9856474 * d);
            double meanAnom = NormalizeDegrees(357.528 + 0.9856003 * d) * Deg2Rad;
            double eclipticLong = (meanLong + 1.915 * Math.Sin(meanAnom) + 0.020 * Math.Sin(2.0 * meanAnom)) * Deg2Rad;
            double obliquity = (23.439 - 0.0000004 * d) * Deg2Rad;

            double sinDec = Math.Sin(obliquity) * Math.Sin(eclipticLong);
            double cosDec = Math.Sqrt(Math.Max(0.0, 1.0 - sinDec * sinDec));
            double rightAscension = Math.Atan2(Math.Cos(obliquity) * Math.Sin(eclipticLong), Math.Cos(eclipticLong));

            double gmst = NormalizeDegrees(280.46061837 + 360.98564736629 * d);
            double localHourAngle = (gmst + lonDeg) * Deg2Rad - rightAscension;

            double latRad = latDeg * Deg2Rad;
            double sinElev = Math.Sin(latRad) * sinDec + Math.Cos(latRad) * cosDec * Math.Cos(localHourAngle);
            return Math.Asin(Math.Max(-1.0, Math.Min(1.0, sinElev))) * Rad2Deg;
        }

        private static double NormalizeDegrees(double deg)
        {
            double r = deg % 360.0;
            return r < 0 ? r + 360.0 : r;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _pollTimer?.Dispose();
            _pollTimer = null;
            _http?.Dispose();
            _opLock?.Dispose();
        }
    }
}
