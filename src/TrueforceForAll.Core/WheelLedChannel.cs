// Drives the Logitech G PRO wheel rim's rev/shift LEDs over HID++.
//
// Protocol decoded 2026-05-16 from a USBPcap capture of G HUB driving the
// rev lights in a game (captures/gpro_leds.pcap, analyzer gpro_leds.py).
// mescon's RS50 RGB-zone model (page 0x807B, per-LED RGB, 6-step apply) does
// NOT apply to the G PRO. The G PRO is LEVEL-based:
//
//   * Feature page 0x807A (resolved via HID++ root getFeature; this wheel =
//     index 0x09, but it varies per wheel/firmware so always resolve it).
//   * Function-byte software-ID nibble = 0x0d (what G HUB uses).
//   * Arm once:  fn0 1d? -> SHORT fn0,fn1,fn2, SHORT fn3 param 0x02, SHORT fn0
//   * Per update + ~6 Hz keepalive: SHORT fn2 `10 ff IDX 2d 00 00 00`
//     then LONG fn6 `11 ff IDX 6d 00 01 00 0a 00 LL 00..` where byte 9
//     (LL) = rev level 0..10 = how many LEDs light. G HUB resends this
//     pair continuously even when LL is unchanged; the wheel's onboard
//     profile owns the colours / direction / scaling, so there is NO RGB
//     or per-LED control here, only the 0..10 level.
//
// Transport detail (Windows): the HID++ interface is split into three HID
// collections by report size, maxOut 7=SHORT(0x10) / 20=LONG(0x11) /
// 64=VERY_LONG(0x12). A report ID is only valid on its own collection and a
// request's reply comes back on a different handle, so we open all three and
// route by report ID. Independent of FFB / the Trueforce ep3 stream.

using System;
using System.Collections.Generic;
using System.Threading;
using HidSharp;

namespace TrueforceForAll.Core
{
    public sealed class WheelLedChannel : IDisposable
    {
        // HID++ report IDs and their on-wire total lengths (incl. report ID).
        private const byte RepShort    = 0x10; private const int LenShort    = 7;
        private const byte RepLong     = 0x11; private const int LenLong     = 20;
        private const byte RepVeryLong = 0x12; private const int LenVeryLong = 64;

        private const byte DevWired   = 0xFF;  // HID++ device index for a wired device
        private const byte RootIndex  = 0x00;  // HID++ IRoot feature is always index 0
        private const byte RootGetFn  = 0x0B;  // root getFeature: fn0 | sw-id 0x0B

        private const ushort PageRevLights = 0x807A; // LIGHTSYNC effect / rev level
        private const ushort PageAngle     = 0x8138; // RotationRange — direct-drive (G PRO, RS50)
        private const ushort PageFfb       = 0x8123; // ForceFeedback — gear-drive (G923); fn6=SET_APERTURE
        private const byte SwId            = 0x0D;   // fn-byte sw-id nibble G HUB uses

        public const int LedCount = 10;             // rev level range is 0..10

        // iRacing/MAIRA FFB and these LEDs share ONE HID++ control pipe into a
        // single command processor on the wheel. G HUB resends the level pair
        // ~every 156 ms, but it isn't fighting a sim's ~250-500 Hz FFB stream
        // for that pipe; we are. Resending that fast starved FFB (it cut in/out
        // and the soft endstop snapped). The wheel holds the level fine for far
        // longer, so we keep alive only ~1 Hz, and skip even that whenever a
        // real change-write already refreshed it within the interval.
        private const int KeepAliveMs = 1000;
        private const int ArmGapMs    = 4;          // pace the one-time arm burst
        // Minimum gap between level-pair writes. G HUB sends the pair at a
        // STEADY ~156 ms regardless of how fast revs change; it never bursts.
        // Sending immediately on every level change (which happens rapidly
        // near the shift point) delayed MAIRA's FFB packets on the shared
        // HID++ pipe enough that the wheel decayed force -> "FFB goes limp
        // when the lights come on". One fixed-cadence sender, no bursts,
        // matches G HUB's proven-safe footprint.
        private const int ChangeMinMs = 160;

        private readonly Action<string> _log;
        private readonly object _io = new object();

        // One open stream per HID++ report size (see file header).
        private HidStream _short, _long, _veryLong;
        private string _devName;
        // True when the device has no dedicated SHORT (0x10) collection;
        // all HID++ writes go as LONG (0x11, 20 bytes). Set in TryGroup.
        private bool _longOnly;
        private byte _idxRev;       // resolved feature index of page 0x807A
        private byte _idxAngle;     // resolved feature index of page 0x8138 (0 = not supported)
        private byte _idxFfb;       // resolved feature index of page 0x8123 (0 = not supported)
        private bool _ready;
        private volatile bool _armed;
        private volatile int  _level;       // target rev level 0..10 (set by SetLevel)
        private int  _sentLevel = -1;       // last level actually written to the wire
        private long _lastWriteMs;          // last time the level pair hit the wire
        private Thread _hbThread;
        private volatile bool _hbStop;

        public bool IsReady => _ready;
        public string ResolvedInfo =>
            _ready ? $"revFeat=0x{_idxRev:X2} via {_devName}" : "(not resolved)";

        public WheelLedChannel(Action<string> log)
        {
            _log = log ?? (_ => { });
        }

        // ---- Discovery + feature resolution ---------------------------------

        /// <summary>Find the wheel, group its HID++ sibling collections by
        /// report size, open them, and resolve the page 0x807A feature index.
        /// Idempotent; returns true once a channel is live.</summary>
        public bool OpenAndResolve()
        {
            lock (_io)
            {
                if (_ready) return true;

                var groups = new Dictionary<string, List<HidDevice>>(StringComparer.OrdinalIgnoreCase);
                try
                {
                    var list = DeviceList.Local;
                    foreach (var (pid, model) in WheelDiscovery.SupportedPids)
                    {
                        foreach (var dev in list.GetHidDevices(WheelDiscovery.LogitechVid, pid))
                        {
                            string path = dev.DevicePath ?? string.Empty;
                            if (path.IndexOf("mi_02", StringComparison.OrdinalIgnoreCase) >= 0)
                                continue;   // Trueforce audio interface, never HID++
                            string stem = GroupStem(path);
                            if (!groups.TryGetValue(stem, out var g))
                                groups[stem] = g = new List<HidDevice>();
                            g.Add(dev);
                            _log($"[RPM-LED] candidate: {model} maxOut={SafeOutLen(dev)} path={path}");
                        }
                    }
                }
                catch (Exception ex)
                {
                    _log($"[RPM-LED] enumeration failed: {ex.Message}");
                    return false;
                }

                if (groups.Count == 0)
                {
                    _log("[RPM-LED] no non-Trueforce HID interfaces found for the wheel.");
                    return false;
                }

                _longOnly = false;
                foreach (var kv in groups)
                    if (TryGroup(kv.Key, kv.Value)) return true;

                _log("[RPM-LED] probed all interface groups; none answered HID++ getFeature.");
                return false;
            }
        }

        // Strip the per-report collection suffix so the SHORT/LONG/VERY_LONG
        // siblings of one interface share a key.
        private static string GroupStem(string path)
        {
            int i = path.IndexOf("&col", StringComparison.OrdinalIgnoreCase);
            return i > 0 ? path.Substring(0, i) : path;
        }

        private bool TryGroup(string stem, List<HidDevice> collections)
        {
            _longOnly = false;
            var opened = new List<HidStream>();
            try
            {
                HidStream shortS = null, longS = null, veryS = null;
                string longDevName = null;
                foreach (var dev in collections)
                {
                    int outLen = SafeOutLen(dev);
                    if (outLen != LenShort && outLen != LenLong && outLen != LenVeryLong)
                        continue;

                    HidStream s;
                    try { s = dev.Open(new OpenConfiguration()); }
                    catch (Exception ex)
                    {
                        _log($"[RPM-LED] open refused ({ex.Message}): {dev.DevicePath}");
                        continue;
                    }
                    s.ReadTimeout = 250;
                    s.WriteTimeout = 250;
                    opened.Add(s);

                    if (outLen == LenShort && shortS == null) { shortS = s; _devName = dev.GetFriendlyName(); }
                    else if (outLen == LenLong && longS == null) { longS = s; longDevName = dev.GetFriendlyName(); }
                    else if (outLen == LenVeryLong && veryS == null) veryS = s;
                }

                if (shortS == null)
                {
                    if (longS != null)
                    {
                        // G923: no dedicated SHORT (0x10) collection. The LONG
                        // collection carries all HID++ traffic; promote every
                        // SHORT write to a zero-padded LONG (0x11) packet.
                        _longOnly = true;
                        _devName = longDevName;
                        _log($"[RPM-LED] no dedicated SHORT collection; using LONG-format HID++: {stem}");
                    }
                    else
                    {
                        _log($"[RPM-LED] group has no SHORT (7-byte) collection: {stem}");
                        DisposeAll(opened); return false;
                    }
                }
                if (longS == null && veryS == null)
                {
                    _log($"[RPM-LED] group has no LONG/VERY_LONG reply collection: {stem}");
                    DisposeAll(opened); return false;
                }

                _short = shortS; _long = longS; _veryLong = veryS;

                byte idx = TryGetFeature(PageRevLights);
                if (idx == 0)
                {
                    _log($"[RPM-LED] no HID++ reply for 0x807A in group {stem}");
                    DisposeAll(opened); ClearStreams(); return false;
                }

                _idxRev = idx;
                _ready = true;
                _log($"[RPM-LED] resolved {ResolvedInfo}  (short/long/vlong = "
                     + $"{_short != null}/{_long != null}/{_veryLong != null})");

                byte idxAngle = TryGetFeature(PageAngle);
                if (idxAngle != 0 && idxAngle != 0xFF)
                {
                    _idxAngle = idxAngle;
                    _log($"[angle] resolved 0x8138 (RotationRange) at index 0x{idxAngle:X2}");
                }
                else
                {
                    _log("[angle] 0x8138 not found — trying 0x8123 (FFB aperture, gear-drive fallback)");
                    byte idxFfb = TryGetFeature(PageFfb);
                    if (idxFfb != 0 && idxFfb != 0xFF)
                    {
                        _idxFfb = idxFfb;
                        _log($"[angle] resolved 0x8123 (ForceFeedback/aperture) at index 0x{idxFfb:X2}");
                    }
                    else
                    {
                        _log("[angle] neither 0x8138 nor 0x8123 resolved — operating angle not available");
                    }
                }

                return true;
            }
            catch (Exception ex)
            {
                _log($"[RPM-LED] group probe error ({stem}): {ex.Message}");
                DisposeAll(opened); ClearStreams(); return false;
            }
        }

        private void ClearStreams() { _short = _long = _veryLong = null; _ready = false; }

        private static void DisposeAll(List<HidStream> streams)
        {
            foreach (var s in streams) { try { s.Dispose(); } catch { } }
        }

        private static int SafeOutLen(HidDevice d)
        {
            try { return d.GetMaxOutputReportLength(); } catch { return -1; }
        }

        /// <summary>HID++ root getFeature(pageId). Writes the request (SHORT or
        /// LONG depending on what the device supports) and reads the reply off
        /// whichever collection carries it. Returns the resolved feature index,
        /// or 0 if no usable reply.</summary>
        private byte TryGetFeature(ushort pageId)
        {
            var req    = new byte[_longOnly ? LenLong  : LenShort];
            var stream = _longOnly ? _long    : _short;
            req[0] = _longOnly ? RepLong : RepShort;
            req[1] = DevWired; req[2] = RootIndex; req[3] = RootGetFn;
            req[4] = (byte)(pageId >> 8); req[5] = (byte)(pageId & 0xFF);
            try { stream.Write(req); }

            catch (Exception ex) { _log($"[RPM-LED] getFeature write failed: {ex.Message}"); return 0; }

            foreach (var s in new[] { _long, _veryLong, _short })
            {
                byte idx = ReadFeatureReply(s, pageId);
                if (idx == 0xFF) return 0;
                if (idx != 0) return idx;
            }
            return 0;
        }

        private byte ReadFeatureReply(HidStream s, ushort pageId)
        {
            if (s == null) return 0;
            for (int attempt = 0; attempt < 4; attempt++)
            {
                byte[] resp = new byte[LenVeryLong];
                int n;
                try { n = s.Read(resp, 0, resp.Length); }
                catch (TimeoutException) { return 0; }
                catch (Exception ex) { _log($"[RPM-LED] getFeature read failed: {ex.Message}"); return 0; }
                if (n < 5) continue;
                if (resp[1] != DevWired || resp[2] != RootIndex) continue;
                if (resp[3] == 0xFF) { _log($"[RPM-LED] HID++ error for 0x{pageId:X4}"); return 0xFF; }
                byte idx = resp[4];
                if (idx != 0 && idx < 0x80) return idx;
            }
            return 0;
        }

        // ---- Rev-level protocol --------------------------------------------

        private byte Fn(int fn) => (byte)((fn << 4) | SwId);

        private static void ArmGap() { try { Thread.Sleep(ArmGapMs); } catch { } }

        private static long NowMs() => DateTime.UtcNow.Ticks / TimeSpan.TicksPerMillisecond;

        /// <summary>Run G HUB's arm sequence once, then start the ~1 Hz
        /// keepalive that re-sends the current level (the wheel holds it for a
        /// good while but reverts eventually if never refreshed).</summary>
        private void Arm()
        {
            if (_armed) return;
            // SHORT fn0, fn1, fn2, fn3(param 0x02), fn0. This is a one-time
            // 7-transfer burst; space the writes a few ms apart so it doesn't
            // monopolise the shared HID++ pipe and hitch FFB at session start.
            WriteShort(new byte[] { RepShort, DevWired, _idxRev, Fn(0), 0x00, 0x00, 0x00 });
            ArmGap();
            WriteShort(new byte[] { RepShort, DevWired, _idxRev, Fn(1), 0x00, 0x00, 0x00 });
            ArmGap();
            WriteShort(new byte[] { RepShort, DevWired, _idxRev, Fn(2), 0x00, 0x00, 0x00 });
            ArmGap();
            WriteShort(new byte[] { RepShort, DevWired, _idxRev, Fn(3), 0x02, 0x00, 0x00 });
            ArmGap();
            WriteShort(new byte[] { RepShort, DevWired, _idxRev, Fn(0), 0x00, 0x00, 0x00 });
            ArmGap();
            SendPair(0);
            _sentLevel = 0;
            _armed = true;

            _hbStop = false;
            _hbThread = new Thread(SenderLoop)
            { IsBackground = true, Name = "RpmLedSender" };
            _hbThread.Start();
        }

        // SHORT fn2 then LONG fn6 with byte 9 = level. Exactly the pair G HUB
        // repeats; sending fn2 first matches the captured ordering.
        private void SendPair(int level)
        {
            byte lvl = (byte)(level < 0 ? 0 : level > LedCount ? LedCount : level);
            WriteShort(new byte[] { RepShort, DevWired, _idxRev, Fn(2), 0x00, 0x00, 0x00 });
            var f6 = new byte[LenLong];
            f6[0] = RepLong; f6[1] = DevWired; f6[2] = _idxRev; f6[3] = Fn(6);
            f6[4] = 0x00; f6[5] = 0x01; f6[6] = 0x00; f6[7] = 0x0A; f6[8] = 0x00;
            f6[9] = lvl;   // 0..10 = LEDs lit
            WriteLong(f6);
            _lastWriteMs = NowMs();
        }

        // The ONLY thing that writes the level pair after arming. Fixed
        // cadence, never bursts: at most one pair per ChangeMinMs when the
        // target moved, plus a ~1 Hz keepalive when it's steady. This bounds
        // our HID++ pipe usage to G HUB's footprint so it doesn't starve the
        // sim's FFB.
        private void SenderLoop()
        {
            const int tickMs = 30;
            while (!_hbStop)
            {
                Thread.Sleep(tickMs);
                if (_hbStop || !_ready) continue;

                long now = NowMs();
                bool changed   = _level != _sentLevel;
                bool dueChange = changed && (now - _lastWriteMs) >= ChangeMinMs;
                bool dueKeep   = !changed && (now - _lastWriteMs) >= KeepAliveMs;
                if (!dueChange && !dueKeep) continue;

                lock (_io)
                {
                    if (!_ready || !_armed) continue;
                    int target = _level;
                    if (target == _sentLevel && (NowMs() - _lastWriteMs) < KeepAliveMs)
                        continue;
                    try
                    {
                        SendPair(target);
                        _sentLevel = target;
                    }
                    catch (Exception ex)
                    {
                        _log($"[RPM-LED] sender failed: {ex.Message}");
                        _ready = false;   // force re-probe next OpenAndResolve()
                    }
                }
            }
        }

        /// <summary>Set the target rev level 0..10. Arms on first call. Does
        /// NOT write here, only updates the target; SenderLoop writes it at a
        /// fixed cadence so we never burst the shared HID++ pipe and starve
        /// FFB. Worst-case LED latency ~ ChangeMinMs, same as G HUB.</summary>
        public void SetLevel(int level)
        {
            if (!_ready) return;
            if (level < 0) level = 0; else if (level > LedCount) level = LedCount;
            if (!_armed)
            {
                lock (_io)
                {
                    if (!_ready) return;
                    try { if (!_armed) Arm(); }
                    catch (Exception ex)
                    {
                        _log($"[RPM-LED] arm failed: {ex.Message}");
                        _ready = false;
                        return;
                    }
                }
            }
            _level = level;   // volatile; SenderLoop picks it up
        }

        /// <summary>Map a 0..1 rev fill (or redline) to the 0..10 level. The
        /// wheel's onboard profile owns colours / direction; we only choose
        /// how many LEDs.</summary>
        public void ApplyRevBar(double pct, bool redline)
        {
            if (pct < 0) pct = 0; else if (pct > 1) pct = 1;
            int lvl = redline ? LedCount : (int)Math.Floor(pct * LedCount + 0.5);
            SetLevel(lvl);
        }

        /// <summary>Rev level to 0 (LEDs off) and stop the keepalive so the
        /// rim returns to its profile idle state.</summary>
        public void TurnOff()
        {
            _hbStop = true;
            var t = _hbThread; _hbThread = null;
            try { t?.Join(300); } catch { }

            if (!_ready) return;
            lock (_io)
            {
                try { if (_armed) SendPair(0); }
                catch (Exception ex) { _log($"[RPM-LED] TurnOff failed: {ex.Message}"); }
                _level = 0;
                _sentLevel = -1;
                _armed = false;
            }
        }

        public void Clear() => TurnOff();

        private void WriteShort(byte[] r)
        {
            if (_longOnly)
            {
                // Promote SHORT (0x10, 7 bytes) to LONG (0x11, 20 bytes):
                // keep device/feature/fn/params, swap report ID, zero-pad.
                var lr = new byte[LenLong];
                lr[0] = RepLong;
                Buffer.BlockCopy(r, 1, lr, 1, r.Length - 1);
                _long.Write(lr);
            }
            else
            {
                _short.Write(r);
            }
        }
        private void WriteLong(byte[] r)
        {
            if (_long != null) _long.Write(r); else _short?.Write(r);
        }
        private void WriteVeryLong(byte[] r)
        {
            if (_veryLong != null) _veryLong.Write(r);
            else if (_long != null) _long.Write(r);
            else _short?.Write(r);
        }

        // ---- Operating angle (feature 0x8138) ----------------------------------

        /// <summary>Read the wheel's current operating angle in degrees, or -1
        /// on failure. Caller must hold _io.</summary>
        private int ReadCurrentAngle()
        {
            if (_idxAngle == 0) return -1;
            var req = new byte[_longOnly ? LenLong : LenShort];
            req[0] = _longOnly ? RepLong : RepShort;
            req[1] = DevWired; req[2] = _idxAngle; req[3] = Fn(1); // fn1 = GET
            try { (_longOnly ? _long : _short).Write(req); }
            catch (Exception ex) { _log($"[angle] GET write failed: {ex.Message}"); return -1; }

            foreach (var s in _longOnly ? new[] { _long } : new[] { _long, _veryLong, _short })
            {
                if (s == null) continue;
                var resp = new byte[LenVeryLong];
                int n;
                try { n = s.Read(resp, 0, resp.Length); }
                catch (TimeoutException) { continue; }
                catch (Exception ex) { _log($"[angle] GET read failed: {ex.Message}"); continue; }
                if (n < 7) continue;
                if (resp[1] != DevWired || resp[2] != _idxAngle) continue;
                if (resp[3] == 0xFF) { _log("[angle] HID++ error on GET"); return -1; }
                return (resp[4] << 8) | resp[5];
            }
            _log("[angle] GET: no matching reply received");
            return -1;
        }

        /// <summary>Set the wheel's operating angle (lock-to-lock range).
        /// Uses 0x8138 fn2 for direct-drive wheels (G PRO, RS50) or
        /// a 4-packet sequence via 0x8123 for gear-drive wheels (G923).
        /// Degrees are clamped to [90, 2700] and rounded to the nearest 10°.</summary>
        public void SetOperatingAngle(int degrees)
        {
            lock (_io)
            {
                if (!_ready)
                {
                    _log("[angle] SetOperatingAngle called before channel is ready");
                    return;
                }

                bool useAngle = _idxAngle != 0;
                bool useFfb   = _idxFfb   != 0;
                if (!useAngle && !useFfb)
                {
                    _log("[angle] neither 0x8138 nor 0x8123 resolved — cannot set operating angle");
                    return;
                }

                degrees = Math.Max(90, Math.Min(2700, (degrees / 10) * 10));
                _log($"[angle] setting operating angle to {degrees}° via {(useAngle ? "0x8138" : "0x8123 sequence")}");

                if (useAngle)
                {
                    // Direct-drive (G PRO, RS50): single SET command on feature 0x8138 fn2.
                    int current = ReadCurrentAngle();
                    _log(current >= 0
                        ? $"[angle] current: {current}° → {degrees}°"
                        : $"[angle] current unreadable → {degrees}°");

                    var cmd = new byte[_longOnly ? LenLong : LenShort];
                    cmd[0] = _longOnly ? RepLong : RepShort;
                    cmd[1] = DevWired; cmd[2] = _idxAngle; cmd[3] = Fn(2);
                    cmd[4] = (byte)(degrees >> 8);
                    cmd[5] = (byte)(degrees & 0xFF);
                    try
                    {
                        (_longOnly ? _long : _short).Write(cmd);
                        _log($"[angle] 0x8138 fn2 sent: {degrees}°");
                    }
                    catch (Exception ex) { _log($"[angle] 0x8138 write failed: {ex.Message}"); }
                    return;
                }

                // Gear-drive (G923): 6-packet sequence matching GHub's cold-start
                // initialization capture (2026-06-02, G923 Xbox/PC C26E).
                // sw_id nibble 0xA matches GHub startup (slider-change used 0xE).
                // Feature index 0x14 is hardcoded from capture; _idxFfb (0x0B) is
                // resolved dynamically via getFeature(0x8123).
                byte swA(int fn) => (byte)((fn << 4) | 0x0A);
                byte hi = (byte)(degrees >> 8);
                byte lo = (byte)(degrees & 0xFF);

                try
                {
                    // Pre-init A: feat 0x0a fn2 with params 04 01 02 03 04 — GHub sends this
                    // ~150ms before the angle sequence (startup capture frame 2743).  Appears
                    // to be an FFB session registration (enables effect uploads / aperture
                    // changes). GHub then polls fn1 five times before continuing; we wait a
                    // flat 150ms instead (fire-and-forget).
                    var reg = new byte[LenLong];
                    reg[0] = RepLong; reg[1] = DevWired; reg[2] = 0x0A; reg[3] = swA(2);
                    reg[4] = 0x04; reg[5] = 0x01; reg[6] = 0x02; reg[7] = 0x03; reg[8] = 0x04;
                    WriteLong(reg);
                    _log("[angle] pre-init A: feat 0x0a fn2 (FFB session reg) sent");
                    Thread.Sleep(150);

                    // Pre-init B: feat 0x14 fn2 items 0-3 with zeros — GHub always clears
                    // each item immediately before the angle-setting sequence (startup capture
                    // 2026-06-02, frames 2658/2667/2675/2687 at t=8.58-8.60s).
                    for (byte i = 0; i < 4; i++)
                    {
                        var pre = new byte[LenLong];
                        pre[0] = RepLong; pre[1] = DevWired; pre[2] = 0x14; pre[3] = swA(2);
                        pre[4] = i;  // item index, remaining params zero
                        WriteLong(pre);
                        Thread.Sleep(5);
                    }
                    _log("[angle] pre-init B: feat 0x14 fn2 items 0-3 cleared");

                    // p1: feat 0x14 fn3, item-0 params — precedes SET_APERTURE.
                    var p1 = new byte[LenLong];
                    p1[0] = RepLong; p1[1] = DevWired; p1[2] = 0x14; p1[3] = swA(3);
                    p1[4] = 0x00; p1[5] = 0x64; p1[6] = 0x32;
                    WriteLong(p1);
                    Thread.Sleep(5);
                    _log("[angle] p1 sent (feat 0x14 fn3 item-0)");

                    // p2: feat 0x8123 fn6 = SET_APERTURE, 16-bit big-endian degrees.
                    var p2 = new byte[LenLong];
                    p2[0] = RepLong; p2[1] = DevWired; p2[2] = _idxFfb; p2[3] = swA(6);
                    p2[4] = hi; p2[5] = lo;
                    WriteLong(p2);
                    Thread.Sleep(5);
                    _log($"[angle] p2 sent (feat 0x8123 fn6 SET_APERTURE {degrees}°)");

                    // p3: feat 0x8123 fn2 VERY_LONG — spring/centering profile.
                    // Byte[4]=0x00, [5]=0x86 from startup capture; 7FFF at [10][11] and [20][21].
                    var p3 = new byte[LenVeryLong];
                    p3[0] = RepVeryLong; p3[1] = DevWired; p3[2] = _idxFfb; p3[3] = swA(2);
                    p3[4] = 0x00; p3[5] = 0x86;
                    p3[10] = 0x7F; p3[11] = 0xFF;
                    p3[20] = 0x7F; p3[21] = 0xFF;
                    WriteVeryLong(p3);
                    Thread.Sleep(5);
                    _log("[angle] p3 sent (feat 0x8123 fn2 spring params)");

                    // p4-p6: feat 0x14 fn3, items 1-3 (follow spring params in capture).
                    for (byte i = 1; i <= 3; i++)
                    {
                        var px = new byte[LenLong];
                        px[0] = RepLong; px[1] = DevWired; px[2] = 0x14; px[3] = swA(3);
                        px[4] = i; px[5] = 0x64; px[6] = 0x32;
                        WriteLong(px);
                        Thread.Sleep(5);
                        _log($"[angle] p{3 + i} sent (feat 0x14 fn3 item-{i})");
                    }

                    _log($"[angle] 6-packet sequence complete: {degrees}°");
                }
                catch (Exception ex) { _log($"[angle] sequence write failed: {ex.Message}"); }
            }
        }

        public void Dispose()
        {
            try { TurnOff(); } catch { }
            lock (_io)
            {
                foreach (var s in new[] { _short, _long, _veryLong })
                {
                    if (s == null) continue;
                    try { s.Dispose(); } catch { }
                }
                ClearStreams();
                _ready = false;
            }
        }
    }
}
