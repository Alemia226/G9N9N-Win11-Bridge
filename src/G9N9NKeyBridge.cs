using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.GenericAttributeProfile;
using Windows.Devices.Enumeration;
using Windows.Foundation;
using Windows.Storage.Streams;

namespace G9N9NKeyBridge {
    internal static class Program {
        private static readonly Guid BthPortProviderGuid = new Guid("8A1F9517-3A8C-4A9E-A018-4F17A200F277");
        private const string SessionName = "G9N9NKeyBridgeEtw";
        private static readonly string BaseDir = AppDomain.CurrentDomain.BaseDirectory;
        private static readonly string LogPath = Path.Combine(BaseDir, "bridge.log");
        private static readonly string ConfigPath = Path.Combine(BaseDir, "keys.ini");

        private static BridgeConfig _cfg;
        private static volatile ushort _heldUsage = 0;
        private static volatile bool _mouseMode = false;
        private static volatile ushort _longPressUsage = 0;
        private static volatile bool _longPressFired = false;
        private static int _mouseTickCount = 0;
        private static readonly object _repeatLock = new object();
        private static System.Threading.Timer _repeatTimer;
        private static System.Threading.Timer _longPressTimer;
        private static System.Threading.Timer _okClickTimer;
        private static System.Threading.Timer _flushTimer;
        private static IntPtr _flushProps = IntPtr.Zero;
        private static ulong _traceHandle = ulong.MaxValue;
        private static ulong _sessionHandle = 0;
        private static Control _uiInvoker;
        private static ModeToast _toast;
        private static AtvvVoiceEngine _voice;

        private static readonly Dictionary<ushort, string> UsageNames = new Dictionary<ushort, string> {
            { 0x0042, "Up" }, { 0x0043, "Down" }, { 0x0044, "Left" }, { 0x0045, "Right" },
            { 0x0041, "Ok" }, { 0x0224, "Back" }, { 0x0223, "Home" }, { 0x0221, "Menu" },
            { 0x00E9, "VolumeUp" }, { 0x00EA, "VolumeDown" }, { 0x00E2, "Mute" },
            { 0x00CD, "PlayPause" }, { 0x019E, "Power" }, { 0x0089, "Input" },
            { 0x0189, "Input" }, { 0x0077, "YouTube" }, { 0x0078, "Netflix" }
        };

        private static readonly Dictionary<byte, ushort> IndexToUsage = new Dictionary<byte, ushort> {
            { 0x01, 0x019E }, { 0x02, 0x00CD }, { 0x03, 0x0042 }, { 0x04, 0x0043 },
            { 0x05, 0x0044 }, { 0x06, 0x0045 }, { 0x07, 0x0041 }, { 0x08, 0x00E2 },
            { 0x09, 0x0221 }, { 0x0A, 0x0223 }, { 0x0B, 0x0224 }, { 0x0C, 0x00E9 },
            { 0x0D, 0x00EA }, { 0x0E, 0x0077 }, { 0x0F, 0x0078 }, { 0x11, 0x0089 }
        };

        [STAThread]
        static int Main(string[] args) {
            _cfg = BridgeConfig.Load(ConfigPath);

            if (args.Length > 0 && args[0] == "--self-test") {
                return RunSelfTest();
            }

            bool createdNew;
            using (var mutex = new Mutex(true, "Local\\G9N9NKeyBridgeSingleInstance", out createdNew)) {
                if (!createdNew) return 0;

                Log("=== G9N9NKeyBridge Open-Source Edition starting ===");
                Log("Config loaded: " + (File.Exists(ConfigPath) ? ConfigPath : "(built-in defaults)"));
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);

                _uiInvoker = new Control();
                var _ = _uiInvoker.Handle;
                _toast = new ModeToast();

                _voice = new AtvvVoiceEngine(_cfg, OnVoiceKeyHold, Log);
                _voice.Start();

                SystemEvents.PowerModeChanged += (s, e) => {
                    if (e.Mode == PowerModes.Resume) {
                        Log("System resumed from sleep -> checking ATVV");
                        _voice.RequestReconnect();
                    }
                };

                var etwThread = new Thread(EtwLoop) { IsBackground = true, Name = "BthEtwLoop" };
                etwThread.Start();

                Application.Run();
                StopEtw();
                _voice.Dispose();
                return 0;
            }
        }

        private static int RunSelfTest() {
            byte[] homePress = { 0x01, 0x00, 0x00, 0x00, 0x10, 0x20, 0x09, 0x00, 0x05, 0x00, 0x04, 0x00, 0x1B, 0x2B, 0x00, 0x23, 0x02 };
            byte[] release   = { 0x01, 0x00, 0x00, 0x00, 0x10, 0x20, 0x09, 0x00, 0x05, 0x00, 0x04, 0x00, 0x1B, 0x2B, 0x00, 0x00, 0x00 };
            byte[] volUp     = { 0x01, 0x00, 0x00, 0x00, 0x10, 0x20, 0x09, 0x00, 0x05, 0x00, 0x04, 0x00, 0x1B, 0x2B, 0x00, 0xE9, 0x00 };
            byte[] up8Byte   = { 0x10, 0x20, 0x0F, 0x00, 0x0B, 0x00, 0x04, 0x00, 0x1B, 0x29, 0x00, 0x03, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00 };

            ushort u;
            bool ok = true;
            ok &= TryDecodeAttNotification(homePress, homePress.Length, out u) && u == 0x0223;
            ok &= TryDecodeAttNotification(release, release.Length, out u) && u == 0x0000;
            ok &= TryDecodeAttNotification(volUp, volUp.Length, out u) && u == 0x00E9;
            ok &= TryDecodeAttNotification(up8Byte, up8Byte.Length, out u) && u == 0x0042;

            // Verify ADPCM decoder
            var dec = new ImaAdpcmDecoder();
            dec.Synchronize(100, 10);
            short[] pcm = dec.Decode(new byte[] { 0x12, 0x9A }, _cfg.MicGain);
            ok &= pcm.Length == 4;

            // Verify keys.ini parser
            KeyAction a1, a2, a3, a4;
            ok &= KeyAction.TryParse("Ctrl+C", out a1) && a1.Keys.Length == 2 && a1.Keys[0].Vk == 0x11 && a1.Keys[1].Vk == 0x43;
            ok &= KeyAction.TryParse("Win+Shift+S", out a2) && a2.Keys.Length == 3 && a2.Keys[0].Vk == 0x5B;
            ok &= KeyAction.TryParse("MouseMode", out a3) && a3.IsMouseModeToggle;
            ok &= KeyAction.TryParse("Ctrl+F5", out a4) && a4.Keys.Length == 2 && a4.Keys[1].Vk == 0x74;

            // Read-only discovery check (does not disrupt any active service)
            ulong discovered = AtvvVoiceEngine.DiscoverPairedAddress(_cfg.DeviceNameHint, null);
            int cableDev = WaveOutPlayer.FindCableInputDeviceId();

            Console.WriteLine(string.Format(
                "SELF_TEST_{0} cableDev={1} discoveredBt=0x{2:X12}",
                ok ? "PASS" : "FAIL", cableDev, discovered));
            return ok ? 0 : 1;
        }

        private static void OnVoiceKeyHold(bool pressed) {
            if (_uiInvoker != null && _uiInvoker.IsHandleCreated && _uiInvoker.InvokeRequired) {
                _uiInvoker.BeginInvoke(new Action(() => SendHoldAction(_cfg.VoiceHold, pressed)));
            } else {
                SendHoldAction(_cfg.VoiceHold, pressed);
            }
        }

        internal static bool TryDecodeAttNotification(byte[] data, int len, out ushort usage) {
            usage = 0;
            if (len >= 9) {
                int i = len - 9;
                if (data[i] == 0x05 && data[i + 1] == 0x00 && data[i + 2] == 0x04 && data[i + 3] == 0x00 &&
                    (data[i + 4] == 0x1B || data[i + 4] == 0x1D)) {
                    ushort handle = (ushort)(data[i + 5] | (data[i + 6] << 8));
                    if (handle != 0x0056) {
                        usage = (ushort)(data[i + 7] | (data[i + 8] << 8));
                        return true;
                    }
                }
            }
            if (len >= 15) {
                int i = len - 15;
                if (data[i] == 0x0B && data[i + 1] == 0x00 && data[i + 2] == 0x04 && data[i + 3] == 0x00 &&
                    (data[i + 4] == 0x1B || data[i + 4] == 0x1D)) {
                    byte idx = data[i + 7];
                    if (idx == 0) { usage = 0; return true; }
                    ushort mapped;
                    if (IndexToUsage.TryGetValue(idx, out mapped)) { usage = mapped; return true; }
                }
            }
            return false;
        }

        private static void OnUsageReport(ushort usage) {
            if (_voice != null && !_voice.IsReady) {
                _voice.RequestReconnect();
            }

            if (usage == 0x0000) {
                StopRepeat();
                HandleRelease();
                return;
            }
            string name;
            if (!UsageNames.TryGetValue(usage, out name)) {
                Log(string.Format("Unknown usage: 0x{0:X4}", usage));
                return;
            }

            Log(string.Format("Key pressed: {0} (0x{1:X4})", name, usage));

            KeyAction longAct = GetLongAction(usage);
            if (longAct != null && !longAct.IsNone) {
                if (_longPressUsage != usage) {
                    _longPressUsage = usage;
                    _longPressFired = false;
                    int delayMs = (usage == 0x0223) ? _cfg.HomeLongPressMs : _cfg.LongPressMs;
                    ushort captured = usage;
                    lock (_repeatLock) {
                        if (_longPressTimer != null) _longPressTimer.Dispose();
                        _longPressTimer = new System.Threading.Timer(_ => {
                            if (_longPressUsage == captured && !_longPressFired) {
                                _longPressFired = true;
                                ExecuteActionOnUi(longAct, "Long press " + name);
                            }
                        }, null, delayMs, Timeout.Infinite);
                    }
                }
                return;
            }

            if (_mouseMode && IsDpad(usage)) {
                _mouseTickCount = 0;
                MoveMouseOnUi(usage, 10);
                StartMouseMove(usage);
                return;
            }

            DispatchOnUi(usage);

            if (IsDpad(usage) || usage == 0x00E9 || usage == 0x00EA) {
                StartRepeat(usage);
            } else {
                StopRepeat();
            }
        }

        private static KeyAction GetLongAction(ushort usage) {
            if (usage == 0x0223) return _cfg.HomeLong;
            if (usage == 0x0224) return _cfg.BackLong;
            if (usage == 0x0089 || usage == 0x0189) return _cfg.InputLong;
            return null;
        }

        private static bool IsDpad(ushort usage) {
            return usage == 0x0042 || usage == 0x0043 || usage == 0x0044 || usage == 0x0045;
        }

        private static void HandleRelease() {
            ushort prevUsage = _longPressUsage;
            bool longFired = _longPressFired;
            _longPressUsage = 0;
            _longPressFired = false;
            lock (_repeatLock) {
                if (_longPressTimer != null) {
                    _longPressTimer.Dispose();
                    _longPressTimer = null;
                }
            }
            if (prevUsage != 0 && !longFired) {
                DispatchOnUi(prevUsage);
            }
        }

        private static void ExecuteActionOnUi(KeyAction act, string tag) {
            if (act == null || act.IsNone) return;
            if (act.IsMouseModeToggle) {
                _mouseMode = !_mouseMode;
                Log(tag + " -> Mode switched: " + (_mouseMode ? "MOUSE" : "KEYBOARD"));
                ShowToastOnUi(_mouseMode
                    ? "鼠标模式：方向移指针 · OK单击左键 · OK双击右键"
                    : "键盘模式：方向键 · OK回车 · 返回退格");
                return;
            }
            Log(tag + " -> " + act.RawText);
            if (_uiInvoker != null && _uiInvoker.IsHandleCreated && _uiInvoker.InvokeRequired) {
                _uiInvoker.BeginInvoke(new Action(() => SendTapAction(act)));
            } else {
                SendTapAction(act);
            }
        }

        private static void ShowToastOnUi(string text) {
            if (_uiInvoker != null && _uiInvoker.IsHandleCreated) {
                _uiInvoker.BeginInvoke(new Action(() => {
                    if (_toast != null) _toast.ShowMessage(text);
                }));
            }
        }

        private static void MoveMouseOnUi(ushort usage, int step) {
            int dx = 0, dy = 0;
            if (usage == 0x0042) dy = -step;
            else if (usage == 0x0043) dy = step;
            else if (usage == 0x0044) dx = -step;
            else if (usage == 0x0045) dx = step;
            if (_uiInvoker != null && _uiInvoker.IsHandleCreated && _uiInvoker.InvokeRequired) {
                _uiInvoker.BeginInvoke(new Action(() => SendMouseMove(dx, dy)));
            } else {
                SendMouseMove(dx, dy);
            }
        }

        private static void StartMouseMove(ushort usage) {
            lock (_repeatLock) {
                _heldUsage = usage;
                if (_repeatTimer != null) _repeatTimer.Dispose();
                _repeatTimer = new System.Threading.Timer(_ => {
                    ushort cur = _heldUsage;
                    if (cur != 0 && _mouseMode) {
                        int ticks = Interlocked.Increment(ref _mouseTickCount);
                        int step = Math.Min(26, 6 + ticks);
                        MoveMouseOnUi(cur, step);
                    }
                }, null, 110, 16);
            }
        }

        private static void DispatchOnUi(ushort usage) {
            if (_uiInvoker != null && _uiInvoker.IsHandleCreated && _uiInvoker.InvokeRequired) {
                _uiInvoker.BeginInvoke(new Action(() => DispatchKey(usage)));
            } else {
                DispatchKey(usage);
            }
        }

        private static void StartRepeat(ushort usage) {
            lock (_repeatLock) {
                _heldUsage = usage;
                if (_repeatTimer != null) _repeatTimer.Dispose();
                _repeatTimer = new System.Threading.Timer(_ => {
                    ushort cur = _heldUsage;
                    if (cur != 0) DispatchOnUi(cur);
                }, null, 380, 80);
            }
        }

        private static void StopRepeat() {
            lock (_repeatLock) {
                _heldUsage = 0;
                if (_repeatTimer != null) {
                    _repeatTimer.Dispose();
                    _repeatTimer = null;
                }
            }
        }

        private static void DispatchKey(ushort usage) {
            if (_mouseMode && usage == 0x0041) {
                HandleMouseOkClick();
                return;
            }
            switch (usage) {
                case 0x0042: SendKeyTap(0x26, true); break;
                case 0x0043: SendKeyTap(0x28, true); break;
                case 0x0044: SendKeyTap(0x25, true); break;
                case 0x0045: SendKeyTap(0x27, true); break;
                case 0x0041: SendKeyTap(0x0D, false); break;
                case 0x00E9: SendKeyTap(0xAF, true); break;
                case 0x00EA: SendKeyTap(0xAE, true); break;
                case 0x00E2: SendKeyTap(0xAD, true); break;
                case 0x00CD: SendKeyTap(0xB3, true); break;
                case 0x0221: SendKeyTap(0x5D, true); break;
                case 0x0224: ExecuteActionOnUi(_cfg.Back, "Back"); break;
                case 0x0223: ExecuteActionOnUi(_cfg.Home, "Home"); break;
                case 0x019E: ExecuteActionOnUi(_cfg.Power, "Power"); break;
                case 0x0089:
                case 0x0189: ExecuteActionOnUi(_cfg.Input, "Input"); break;
                case 0x0077: ExecuteActionOnUi(_cfg.YouTube, "YouTube"); break;
                case 0x0078: ExecuteActionOnUi(_cfg.Netflix, "Netflix"); break;
            }
        }

        private static void HandleMouseOkClick() {
            bool isDouble = false;
            lock (_repeatLock) {
                if (_okClickTimer != null) {
                    _okClickTimer.Dispose();
                    _okClickTimer = null;
                    isDouble = true;
                } else {
                    _okClickTimer = new System.Threading.Timer(_ => {
                        lock (_repeatLock) {
                            if (_okClickTimer == null) return;
                            _okClickTimer.Dispose();
                            _okClickTimer = null;
                        }
                        if (_uiInvoker != null && _uiInvoker.IsHandleCreated) {
                            _uiInvoker.BeginInvoke(new Action(() => SendMouseClick(false)));
                        } else {
                            SendMouseClick(false);
                        }
                    }, null, _cfg.DoubleClickMs, Timeout.Infinite);
                }
            }
            if (isDouble) {
                Log("Double click OK -> Mouse Right Click");
                SendMouseClick(true);
            }
        }

        // --- Win32 SendInput ---
        private const uint INPUT_MOUSE = 0;
        private const uint INPUT_KEYBOARD = 1;
        private const uint MOUSEEVENTF_MOVE = 0x0001;
        private const uint MOUSEEVENTF_LEFTDOWN = 0x0002;
        private const uint MOUSEEVENTF_LEFTUP = 0x0004;
        private const uint MOUSEEVENTF_RIGHTDOWN = 0x0008;
        private const uint MOUSEEVENTF_RIGHTUP = 0x0010;
        private const uint KEYEVENTF_EXTENDEDKEY = 0x0001;
        private const uint KEYEVENTF_KEYUP = 0x0002;

        [StructLayout(LayoutKind.Sequential)]
        private struct INPUT { public uint type; public InputUnion u; }

        [StructLayout(LayoutKind.Explicit)]
        private struct InputUnion {
            [FieldOffset(0)] public MOUSEINPUT mi;
            [FieldOffset(0)] public KEYBDINPUT ki;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MOUSEINPUT {
            public int dx, dy;
            public uint mouseData, dwFlags, time;
            public IntPtr dwExtraInfo;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct KEYBDINPUT {
            public ushort wVk, wScan;
            public uint dwFlags, time;
            public IntPtr dwExtraInfo;
        }

        [DllImport("user32.dll", SetLastError = true)]
        private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

        [DllImport("user32.dll")]
        private static extern uint MapVirtualKey(uint uCode, uint uMapType);

        private static INPUT MakeKey(ushort vk, bool up, bool extended) {
            uint flags = (up ? KEYEVENTF_KEYUP : 0u) | (extended ? KEYEVENTF_EXTENDEDKEY : 0u);
            return new INPUT {
                type = INPUT_KEYBOARD,
                u = new InputUnion { ki = new KEYBDINPUT { wVk = vk, wScan = (ushort)MapVirtualKey(vk, 0), dwFlags = flags } }
            };
        }

        private static void SendAndLog(INPUT[] inputs) {
            uint sent = SendInput((uint)inputs.Length, inputs, Marshal.SizeOf(typeof(INPUT)));
            if (sent != inputs.Length) {
                Log(string.Format("SendInput warning: sent={0}/{1} err={2}", sent, inputs.Length, Marshal.GetLastWin32Error()));
            }
        }

        private static void SendKeyTap(ushort vk, bool extended) {
            SendAndLog(new[] { MakeKey(vk, false, extended), MakeKey(vk, true, extended) });
        }

        private static void SendTapAction(KeyAction act) {
            if (act == null || act.Keys == null || act.Keys.Length == 0) return;
            var list = new List<INPUT>(act.Keys.Length * 2);
            for (int i = 0; i < act.Keys.Length; i++) list.Add(MakeKey(act.Keys[i].Vk, false, act.Keys[i].Extended));
            for (int i = act.Keys.Length - 1; i >= 0; i--) list.Add(MakeKey(act.Keys[i].Vk, true, act.Keys[i].Extended));
            SendAndLog(list.ToArray());
        }

        private static void SendHoldAction(KeyAction act, bool down) {
            if (act == null || act.Keys == null || act.Keys.Length == 0) return;
            var list = new List<INPUT>(act.Keys.Length);
            if (down) {
                for (int i = 0; i < act.Keys.Length; i++) list.Add(MakeKey(act.Keys[i].Vk, false, act.Keys[i].Extended));
            } else {
                for (int i = act.Keys.Length - 1; i >= 0; i--) list.Add(MakeKey(act.Keys[i].Vk, true, act.Keys[i].Extended));
            }
            SendAndLog(list.ToArray());
        }

        private static void SendMouseMove(int dx, int dy) {
            SendAndLog(new[] {
                new INPUT { type = INPUT_MOUSE, u = new InputUnion { mi = new MOUSEINPUT { dx = dx, dy = dy, dwFlags = MOUSEEVENTF_MOVE } } }
            });
        }

        private static void SendMouseClick(bool rightButton) {
            uint down = rightButton ? MOUSEEVENTF_RIGHTDOWN : MOUSEEVENTF_LEFTDOWN;
            uint up = rightButton ? MOUSEEVENTF_RIGHTUP : MOUSEEVENTF_LEFTUP;
            SendAndLog(new[] {
                new INPUT { type = INPUT_MOUSE, u = new InputUnion { mi = new MOUSEINPUT { dwFlags = down } } },
                new INPUT { type = INPUT_MOUSE, u = new InputUnion { mi = new MOUSEINPUT { dwFlags = up } } }
            });
        }

        // --- Win32 ETW Real-time Session ---
        private const uint WNODE_FLAG_TRACED_GUID = 0x00020000;
        private const uint EVENT_TRACE_REAL_TIME_MODE = 0x00000100;
        private const uint EVENT_TRACE_CONTROL_STOP = 1;
        private const uint EVENT_TRACE_CONTROL_FLUSH = 3;
        private const uint PROCESS_TRACE_MODE_REAL_TIME = 0x00000100;
        private const uint PROCESS_TRACE_MODE_EVENT_RECORD = 0x10000000;
        private const uint EVENT_CONTROL_CODE_ENABLE_PROVIDER = 1;

        [StructLayout(LayoutKind.Sequential)]
        private struct WNODE_HEADER {
            public uint BufferSize, ProviderId;
            public ulong HistoricalContext;
            public long TimeStamp;
            public Guid Guid;
            public uint ClientContext, Flags;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct EVENT_TRACE_PROPERTIES {
            public WNODE_HEADER Wnode;
            public uint BufferSize, MinimumBuffers, MaximumBuffers, MaximumFileSize, LogFileMode, FlushTimer, EnableFlags;
            public int AgeLimit;
            public uint NumberOfBuffers, FreeBuffers, EventsLost, BuffersWritten, LogBuffersLost, RealTimeBuffersLost;
            public IntPtr LoggerThreadId;
            public uint LogFileNameOffset, LoggerNameOffset;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct EVENT_DESCRIPTOR {
            public ushort Id;
            public byte Version, Channel, Level, Opcode;
            public ushort Task;
            public ulong Keyword;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct EVENT_HEADER {
            public ushort Size, HeaderType, Flags, EventProperty;
            public uint ThreadId, ProcessId;
            public long TimeStamp;
            public Guid ProviderId;
            public EVENT_DESCRIPTOR EventDescriptor;
            public ulong ProcessorTime;
            public Guid ActivityId;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ETW_BUFFER_CONTEXT { public byte ProcessorNumber, Alignment; public ushort LoggerId; }

        [StructLayout(LayoutKind.Sequential)]
        private struct EVENT_RECORD {
            public EVENT_HEADER EventHeader;
            public ETW_BUFFER_CONTEXT BufferContext;
            public ushort ExtendedDataCount, UserDataLength;
            public IntPtr ExtendedData, UserData, UserContext;
        }

        private delegate void EventRecordCallback(ref EVENT_RECORD eventRecord);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct EVENT_TRACE_LOGFILEW {
            [MarshalAs(UnmanagedType.LPWStr)] public string LogFileName;
            [MarshalAs(UnmanagedType.LPWStr)] public string LoggerName;
            public long CurrentTime;
            public uint BuffersRead, ProcessTraceMode;
            public EVENT_TRACE CurrentEvent;
            public TRACE_LOGFILE_HEADER LogfileHeader;
            public IntPtr BufferCallback;
            public uint BufferSize, Filled, EventsLost;
            public EventRecordCallback EventRecordCallback;
            public uint IsKernelTrace;
            public IntPtr Context;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct EVENT_TRACE {
            public EVENT_TRACE_HEADER Header;
            public uint InstanceId, ParentInstanceId;
            public Guid ParentGuid;
            public IntPtr MofData;
            public uint MofLength, ClientContext;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct EVENT_TRACE_HEADER {
            public ushort Size, FieldTypeFlags;
            public uint Version, ThreadId, ProcessId;
            public long TimeStamp;
            public Guid Guid;
            public ulong ProcessorTime;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct TRACE_LOGFILE_HEADER {
            public uint BufferSize, Version, ProviderVersion, NumberOfProcessors;
            public long EndTime;
            public uint TimerResolution, MaximumFileSize, LogFileMode, BuffersWritten;
            public Guid LogInstanceGuid;
            public IntPtr LoggerName, LogFileName;
            public TIME_ZONE_INFORMATION TimeZone;
            public long BootTime, PerfFreq, StartTime;
            public uint ReservedFlags, BuffersLost;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct TIME_ZONE_INFORMATION {
            public int Bias;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string StandardName;
            public SYSTEMTIME StandardDate;
            public int StandardBias;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string DaylightName;
            public SYSTEMTIME DaylightDate;
            public int DaylightBias;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct SYSTEMTIME { public ushort Year, Month, DayOfWeek, Day, Hour, Minute, Second, Milliseconds; }

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
        private static extern uint StartTraceW(out ulong sessionHandle, string instanceName, IntPtr properties);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
        private static extern uint ControlTraceW(ulong sessionHandle, string instanceName, IntPtr properties, uint controlCode);

        [DllImport("advapi32.dll")]
        private static extern uint EnableTraceEx2(ulong traceHandle, ref Guid providerId, uint controlCode, byte level, ulong matchAnyKeyword, ulong matchAllKeyword, uint timeout, IntPtr enableParameters);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
        private static extern ulong OpenTraceW(ref EVENT_TRACE_LOGFILEW logfile);

        [DllImport("advapi32.dll")]
        private static extern uint ProcessTrace(ulong[] handleArray, uint handleCount, IntPtr startTime, IntPtr endTime);

        [DllImport("advapi32.dll")]
        private static extern uint CloseTrace(ulong traceHandle);

        private static IntPtr AllocTraceProperties() {
            int propSize = Marshal.SizeOf(typeof(EVENT_TRACE_PROPERTIES));
            int totalSize = propSize + 1024;
            IntPtr ptr = Marshal.AllocHGlobal(totalSize);
            Marshal.Copy(new byte[totalSize], 0, ptr, totalSize);
            var props = new EVENT_TRACE_PROPERTIES();
            props.Wnode.BufferSize = (uint)totalSize;
            props.Wnode.Flags = WNODE_FLAG_TRACED_GUID;
            props.Wnode.ClientContext = 1;
            props.LogFileMode = EVENT_TRACE_REAL_TIME_MODE;
            props.BufferSize = 4;
            props.FlushTimer = 1;
            props.LoggerNameOffset = (uint)propSize;
            Marshal.StructureToPtr(props, ptr, false);
            return ptr;
        }

        private static void EtwLoop() {
            IntPtr props = AllocTraceProperties();
            try {
                ControlTraceW(0, SessionName, props, EVENT_TRACE_CONTROL_STOP);
                Marshal.FreeHGlobal(props);
                props = AllocTraceProperties();

                uint err = StartTraceW(out _sessionHandle, SessionName, props);
                if (err != 0) { Log("StartTraceW failed: " + err); return; }

                Guid prov = BthPortProviderGuid;
                err = EnableTraceEx2(_sessionHandle, ref prov, EVENT_CONTROL_CODE_ENABLE_PROVIDER, 5, ulong.MaxValue, 0, 0, IntPtr.Zero);
                if (err != 0) { Log("EnableTraceEx2 failed: " + err); return; }

                EventRecordCallback cb = OnEventRecord;
                var logfile = new EVENT_TRACE_LOGFILEW {
                    LoggerName = SessionName,
                    ProcessTraceMode = PROCESS_TRACE_MODE_REAL_TIME | PROCESS_TRACE_MODE_EVENT_RECORD,
                    EventRecordCallback = cb
                };

                _traceHandle = OpenTraceW(ref logfile);
                if (_traceHandle == ulong.MaxValue) { Log("OpenTraceW failed: " + Marshal.GetLastWin32Error()); return; }

                Log("ETW real-time session active (30ms low-latency flush): " + SessionName);
                _flushProps = AllocTraceProperties();
                _flushTimer = new System.Threading.Timer(_ => {
                    ulong sh = _sessionHandle;
                    IntPtr fp = _flushProps;
                    if (sh != 0 && fp != IntPtr.Zero) ControlTraceW(sh, null, fp, EVENT_TRACE_CONTROL_FLUSH);
                }, null, 30, 30);

                ProcessTrace(new[] { _traceHandle }, 1, IntPtr.Zero, IntPtr.Zero);
                GC.KeepAlive(cb);
            } catch (Exception ex) {
                Log("EtwLoop exception: " + ex);
            } finally {
                Marshal.FreeHGlobal(props);
            }
        }

        private static void OnEventRecord(ref EVENT_RECORD rec) {
            if (rec.EventHeader.EventDescriptor.Id != 402) return;
            int len = rec.UserDataLength;
            if (len < 9 || rec.UserData == IntPtr.Zero) return;
            byte[] buf = new byte[len];
            Marshal.Copy(rec.UserData, buf, 0, len);
            ushort usage;
            if (TryDecodeAttNotification(buf, len, out usage)) {
                OnUsageReport(usage);
            }
        }

        private static void StopEtw() {
            StopRepeat();
            lock (_repeatLock) {
                if (_okClickTimer != null) { _okClickTimer.Dispose(); _okClickTimer = null; }
                if (_longPressTimer != null) { _longPressTimer.Dispose(); _longPressTimer = null; }
            }
            if (_flushTimer != null) { _flushTimer.Dispose(); _flushTimer = null; }
            if (_flushProps != IntPtr.Zero) { Marshal.FreeHGlobal(_flushProps); _flushProps = IntPtr.Zero; }
            if (_traceHandle != ulong.MaxValue) { CloseTrace(_traceHandle); _traceHandle = ulong.MaxValue; }
            _sessionHandle = 0;
            IntPtr props = AllocTraceProperties();
            try { ControlTraceW(0, SessionName, props, EVENT_TRACE_CONTROL_STOP); }
            finally { Marshal.FreeHGlobal(props); }
        }

        internal static void Log(string msg) {
            try {
                File.AppendAllText(LogPath, string.Format("[{0}] {1}{2}", DateTime.Now.ToString("HH:mm:ss.fff"), msg, Environment.NewLine), Encoding.UTF8);
            } catch { }
        }
    }

    // --- User-Customizable keys.ini Parser ---
    internal struct KeySpec {
        public ushort Vk;
        public bool Extended;
    }

    internal sealed class KeyAction {
        public string RawText;
        public bool IsNone;
        public bool IsMouseModeToggle;
        public KeySpec[] Keys;

        private static readonly Dictionary<string, KeySpec> NamedKeys = new Dictionary<string, KeySpec>(StringComparer.OrdinalIgnoreCase) {
            { "CTRL", new KeySpec { Vk = 0x11 } }, { "CONTROL", new KeySpec { Vk = 0x11 } },
            { "SHIFT", new KeySpec { Vk = 0x10 } },
            { "ALT", new KeySpec { Vk = 0x12 } },
            { "WIN", new KeySpec { Vk = 0x5B, Extended = true } }, { "LWIN", new KeySpec { Vk = 0x5B, Extended = true } },
            { "ENTER", new KeySpec { Vk = 0x0D } }, { "RETURN", new KeySpec { Vk = 0x0D } },
            { "ESC", new KeySpec { Vk = 0x1B } }, { "ESCAPE", new KeySpec { Vk = 0x1B } },
            { "BACKSPACE", new KeySpec { Vk = 0x08 } }, { "BACK", new KeySpec { Vk = 0x08 } },
            { "TAB", new KeySpec { Vk = 0x09 } },
            { "SPACE", new KeySpec { Vk = 0x20 } },
            { "DELETE", new KeySpec { Vk = 0x2E, Extended = true } }, { "DEL", new KeySpec { Vk = 0x2E, Extended = true } },
            { "HOME", new KeySpec { Vk = 0x24, Extended = true } }, { "END", new KeySpec { Vk = 0x23, Extended = true } },
            { "PAGEUP", new KeySpec { Vk = 0x21, Extended = true } }, { "PGUP", new KeySpec { Vk = 0x21, Extended = true } },
            { "PAGEDOWN", new KeySpec { Vk = 0x22, Extended = true } }, { "PGDN", new KeySpec { Vk = 0x22, Extended = true } },
            { "UP", new KeySpec { Vk = 0x26, Extended = true } }, { "DOWN", new KeySpec { Vk = 0x28, Extended = true } },
            { "LEFT", new KeySpec { Vk = 0x25, Extended = true } }, { "RIGHT", new KeySpec { Vk = 0x27, Extended = true } },
            { "PLAYPAUSE", new KeySpec { Vk = 0xB3, Extended = true } }, { "MEDIAPLAYPAUSE", new KeySpec { Vk = 0xB3, Extended = true } },
            { "NEXTTRACK", new KeySpec { Vk = 0xB0, Extended = true } }, { "PREVTRACK", new KeySpec { Vk = 0xB1, Extended = true } },
            { "VOLUMEUP", new KeySpec { Vk = 0xAF, Extended = true } }, { "VOLUMEDOWN", new KeySpec { Vk = 0xAE, Extended = true } },
            { "MUTE", new KeySpec { Vk = 0xAD, Extended = true } },
            { "PRINTSCREEN", new KeySpec { Vk = 0x2C, Extended = true } },
            { "APPS", new KeySpec { Vk = 0x5D, Extended = true } }, { "MENU", new KeySpec { Vk = 0x5D, Extended = true } }
        };

        public static KeyAction MustParse(string expr) {
            KeyAction act;
            if (!TryParse(expr, out act)) throw new ArgumentException("Invalid default key expression: " + expr);
            return act;
        }

        public static bool TryParse(string expr, out KeyAction action) {
            action = null;
            if (string.IsNullOrWhiteSpace(expr)) return false;
            string trimmed = expr.Trim();
            if (trimmed.Equals("None", StringComparison.OrdinalIgnoreCase)) {
                action = new KeyAction { RawText = "None", IsNone = true, Keys = new KeySpec[0] };
                return true;
            }
            if (trimmed.Equals("MouseMode", StringComparison.OrdinalIgnoreCase)) {
                action = new KeyAction { RawText = "MouseMode", IsMouseModeToggle = true, Keys = new KeySpec[0] };
                return true;
            }
            string[] parts = trimmed.Split('+');
            var specs = new List<KeySpec>();
            for (int i = 0; i < parts.Length; i++) {
                string tok = parts[i].Trim();
                if (tok.Length == 0) return false;
                KeySpec ks;
                if (TryParseToken(tok, out ks)) {
                    specs.Add(ks);
                } else {
                    return false;
                }
            }
            if (specs.Count == 0) return false;
            action = new KeyAction { RawText = trimmed, Keys = specs.ToArray() };
            return true;
        }

        private static bool TryParseToken(string tok, out KeySpec spec) {
            if (NamedKeys.TryGetValue(tok, out spec)) return true;
            if (tok.Length == 1) {
                char ch = char.ToUpperInvariant(tok[0]);
                if ((ch >= 'A' && ch <= 'Z') || (ch >= '0' && ch <= '9')) {
                    spec = new KeySpec { Vk = (ushort)ch, Extended = false };
                    return true;
                }
            }
            if ((tok[0] == 'F' || tok[0] == 'f') && tok.Length <= 3) {
                int fn;
                if (int.TryParse(tok.Substring(1), out fn) && fn >= 1 && fn <= 24) {
                    spec = new KeySpec { Vk = (ushort)(0x6F + fn), Extended = false };
                    return true;
                }
            }
            spec = default(KeySpec);
            return false;
        }
    }

    internal sealed class BridgeConfig {
        public ulong ManualBtAddress = 0; // 0 = auto-discover paired Chromecast Remote
        public string DeviceNameHint = "Chromecast";
        public float MicGain = 3.62f;
        public int LongPressMs = 500;
        public int HomeLongPressMs = 600;
        public int DoubleClickMs = 280;

        public KeyAction Back = KeyAction.MustParse("Backspace");
        public KeyAction BackLong = KeyAction.MustParse("Ctrl+Z");
        public KeyAction Home = KeyAction.MustParse("Win+Tab");
        public KeyAction HomeLong = KeyAction.MustParse("MouseMode");
        public KeyAction YouTube = KeyAction.MustParse("Ctrl+C");
        public KeyAction Netflix = KeyAction.MustParse("Ctrl+V");
        public KeyAction Power = KeyAction.MustParse("Esc");
        public KeyAction Input = KeyAction.MustParse("PlayPause");
        public KeyAction InputLong = KeyAction.MustParse("Win+Shift+S");
        public KeyAction VoiceHold = KeyAction.MustParse("Ctrl+F5");

        public static BridgeConfig Load(string path) {
            var cfg = new BridgeConfig();
            if (!File.Exists(path)) return cfg;
            try {
                foreach (string rawLine in File.ReadAllLines(path, Encoding.UTF8)) {
                    string line = rawLine.Trim();
                    if (line.Length == 0 || line.StartsWith("#") || line.StartsWith(";") || line.StartsWith("[")) continue;
                    int eq = line.IndexOf('=');
                    if (eq <= 0) continue;
                    string k = line.Substring(0, eq).Trim();
                    string v = line.Substring(eq + 1).Trim();
                    int commentIdx = v.IndexOf('#');
                    if (commentIdx >= 0) v = v.Substring(0, commentIdx).Trim();

                    if (k.Equals("BtAddress", StringComparison.OrdinalIgnoreCase)) {
                        if (!v.Equals("auto", StringComparison.OrdinalIgnoreCase) && v.Length > 0) {
                            string hex = v.Replace(":", "").Replace("-", "").Replace("0x", "").Replace("0X", "");
                            ulong addr;
                            if (ulong.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out addr)) cfg.ManualBtAddress = addr;
                        }
                    } else if (k.Equals("DeviceNameHint", StringComparison.OrdinalIgnoreCase) && v.Length > 0) {
                        cfg.DeviceNameHint = v;
                    } else if (k.Equals("MicGain", StringComparison.OrdinalIgnoreCase)) {
                        float g;
                        if (float.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out g) && g >= 0.5f && g <= 10.0f) cfg.MicGain = g;
                    } else if (k.Equals("LongPressMs", StringComparison.OrdinalIgnoreCase)) {
                        int ms; if (int.TryParse(v, out ms) && ms >= 200 && ms <= 2000) cfg.LongPressMs = ms;
                    } else if (k.Equals("HomeLongPressMs", StringComparison.OrdinalIgnoreCase)) {
                        int ms; if (int.TryParse(v, out ms) && ms >= 200 && ms <= 2000) cfg.HomeLongPressMs = ms;
                    } else if (k.Equals("DoubleClickMs", StringComparison.OrdinalIgnoreCase)) {
                        int ms; if (int.TryParse(v, out ms) && ms >= 150 && ms <= 600) cfg.DoubleClickMs = ms;
                    } else {
                        KeyAction act;
                        if (!KeyAction.TryParse(v, out act)) continue;
                        if (k.Equals("Back", StringComparison.OrdinalIgnoreCase)) cfg.Back = act;
                        else if (k.Equals("Back_Long", StringComparison.OrdinalIgnoreCase)) cfg.BackLong = act;
                        else if (k.Equals("Home", StringComparison.OrdinalIgnoreCase)) cfg.Home = act;
                        else if (k.Equals("Home_Long", StringComparison.OrdinalIgnoreCase)) cfg.HomeLong = act;
                        else if (k.Equals("YouTube", StringComparison.OrdinalIgnoreCase)) cfg.YouTube = act;
                        else if (k.Equals("Netflix", StringComparison.OrdinalIgnoreCase)) cfg.Netflix = act;
                        else if (k.Equals("Power", StringComparison.OrdinalIgnoreCase)) cfg.Power = act;
                        else if (k.Equals("Input", StringComparison.OrdinalIgnoreCase)) cfg.Input = act;
                        else if (k.Equals("Input_Long", StringComparison.OrdinalIgnoreCase)) cfg.InputLong = act;
                        else if (k.Equals("VoiceHold", StringComparison.OrdinalIgnoreCase)) cfg.VoiceHold = act;
                    }
                }
            } catch { }
            return cfg;
        }
    }

    // --- ATVV Bluetooth Voice Engine (Auto-Discover BLE + Passive Wake + IMA ADPCM + WaveOut) ---
    internal sealed class AtvvVoiceEngine : IDisposable {
        private static readonly Guid ServiceUuid = new Guid("AB5E0001-5A21-4F05-BC7D-AF01F617B664");
        private static readonly Guid TxUuid      = new Guid("AB5E0002-5A21-4F05-BC7D-AF01F617B664");
        private static readonly Guid AudioUuid   = new Guid("AB5E0003-5A21-4F05-BC7D-AF01F617B664");
        private static readonly Guid ControlUuid = new Guid("AB5E0004-5A21-4F05-BC7D-AF01F617B664");

        private readonly BridgeConfig _cfg;
        private readonly Action<bool> _onHoldKey;
        private readonly Action<string> _log;
        private readonly AutoResetEvent _reconnectSignal = new AutoResetEvent(true);
        private readonly ImaAdpcmDecoder _adpcm = new ImaAdpcmDecoder();
        private readonly WaveOutPlayer _player = new WaveOutPlayer();
        private readonly object _voiceLock = new object();

        private ulong _btAddress = 0;
        private volatile bool _disposed = false;
        private volatile bool _ready = false;
        private volatile bool _voiceActive = false;
        private volatile bool _forceProbe = false;
        private byte _sessionId = 0;
        private DateTime _lastAudioUtc = DateTime.MinValue;
        private System.Threading.Timer _watchdogTimer;

        private BluetoothLEDevice _device;
        private GattDeviceService _service;
        private GattCharacteristic _txChar;
        private GattCharacteristic _audioChar;
        private GattCharacteristic _controlChar;

        public bool IsReady { get { return _ready; } }

        public AtvvVoiceEngine(BridgeConfig cfg, Action<bool> onHoldKey, Action<string> log) {
            _cfg = cfg;
            _btAddress = cfg.ManualBtAddress;
            _onHoldKey = onHoldKey;
            _log = log;
        }

        public static ulong DiscoverPairedAddress(string nameHint, Action<string> log) {
            try {
                string selector = BluetoothLEDevice.GetDeviceSelectorFromPairingState(true);
                var infos = WaitOp(DeviceInformation.FindAllAsync(selector), 6000);
                if (infos == null) return 0;
                foreach (var info in infos) {
                    string name = info.Name ?? "";
                    bool match = name.IndexOf(nameHint, StringComparison.OrdinalIgnoreCase) >= 0 ||
                                 name.IndexOf("G9N9N", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                 name.IndexOf("Google TV", StringComparison.OrdinalIgnoreCase) >= 0;
                    if (!match) continue;
                    var dev = WaitOp(BluetoothLEDevice.FromIdAsync(info.Id), 5000);
                    if (dev != null) {
                        ulong addr = dev.BluetoothAddress;
                        dev.Dispose();
                        if (addr != 0) {
                            if (log != null) log(string.Format("Auto-discovered BLE remote '{0}' -> 0x{1:X12}", name, addr));
                            return addr;
                        }
                    }
                }
            } catch (Exception ex) {
                if (log != null) log("BLE auto-discovery warning: " + ex.Message);
            }
            return 0;
        }

        public void Start() {
            _watchdogTimer = new System.Threading.Timer(_ => {
                bool needStop = false;
                lock (_voiceLock) {
                    if (_voiceActive && (DateTime.UtcNow - _lastAudioUtc).TotalMilliseconds > 1500) {
                        _voiceActive = false;
                        needStop = true;
                    }
                }
                if (needStop) {
                    _log("ATVV watchdog -> releasing voice shortcut");
                    _onHoldKey(false);
                }
            }, null, 500, 500);

            var t = new Thread(SupervisorLoop) { IsBackground = true, Name = "AtvvSupervisor" };
            t.Start();
        }

        public void RequestReconnect() {
            if (!_disposed) {
                _forceProbe = true;
                _reconnectSignal.Set();
            }
        }

        private void SupervisorLoop() {
            bool firstRun = true;
            while (!_disposed) {
                if (!_ready) {
                    bool probe = _forceProbe || firstRun;
                    _forceProbe = false;
                    firstRun = false;
                    try {
                        ConnectOnce(probe);
                    } catch (Exception ex) {
                        _log("ATVV connect error: " + ex.Message);
                        CleanupGattOnly();
                    }
                }
                // Passive wait: avoid polling sleeping BLE remote and saturating Windows BT stack
                _reconnectSignal.WaitOne(30000);
            }
        }

        private bool EnsureDeviceHandle() {
            if (_device != null) return true;
            if (_btAddress == 0) {
                _btAddress = DiscoverPairedAddress(_cfg.DeviceNameHint, _log);
                if (_btAddress == 0) {
                    _log("No paired Chromecast Remote found yet (waiting for pairing)...");
                    return false;
                }
            }
            _device = WaitOp(BluetoothLEDevice.FromBluetoothAddressAsync(_btAddress), 8000);
            if (_device == null) {
                _log("ATVV device handle not found yet");
                return false;
            }
            _device.ConnectionStatusChanged += OnConnectionStatusChanged;
            return true;
        }

        private void ConnectOnce(bool allowProbeWhenDisconnected) {
            CleanupGattOnly();
            if (!EnsureDeviceHandle()) return;

            bool isConnected = _device.ConnectionStatus == BluetoothConnectionStatus.Connected;
            if (!isConnected && !allowProbeWhenDisconnected) {
                return;
            }

            _log("ATVV connecting to BLE address 0x" + _btAddress.ToString("X12") + " (status=" + _device.ConnectionStatus + ")");

            var svcRes = WaitOp(_device.GetGattServicesForUuidAsync(ServiceUuid, BluetoothCacheMode.Uncached), 8000);
            if (svcRes == null || svcRes.Status != GattCommunicationStatus.Success || svcRes.Services.Count == 0) {
                _log("ATVV service not ready: " + (svcRes != null ? svcRes.Status.ToString() : "null"));
                CleanupGattOnly();
                return;
            }
            _service = svcRes.Services[0];

            var chRes = WaitOp(_service.GetCharacteristicsAsync(BluetoothCacheMode.Uncached), 8000);
            if (chRes == null || chRes.Status != GattCommunicationStatus.Success) {
                _log("ATVV get characteristics failed");
                CleanupGattOnly();
                return;
            }

            foreach (var ch in chRes.Characteristics) {
                if (ch.Uuid == TxUuid) _txChar = ch;
                else if (ch.Uuid == AudioUuid) _audioChar = ch;
                else if (ch.Uuid == ControlUuid) _controlChar = ch;
            }

            if (_txChar == null || _audioChar == null || _controlChar == null) {
                _log("ATVV missing characteristics");
                CleanupGattOnly();
                return;
            }

            _controlChar.ValueChanged += OnControlValueChanged;
            _audioChar.ValueChanged += OnAudioValueChanged;

            var s1 = WaitOp(_controlChar.WriteClientCharacteristicConfigurationDescriptorAsync(GattClientCharacteristicConfigurationDescriptorValue.Notify), 5000);
            var s2 = WaitOp(_audioChar.WriteClientCharacteristicConfigurationDescriptorAsync(GattClientCharacteristicConfigurationDescriptorValue.Notify), 5000);
            if (s1 != GattCommunicationStatus.Success || s2 != GattCommunicationStatus.Success) {
                _log("ATVV notify subscribe failed: ctl=" + s1 + " aud=" + s2);
                CleanupGattOnly();
                return;
            }

            if (!_player.EnsureOpen(_log)) {
                _log("ATVV WaveOut CABLE Input open failed (install VB-CABLE for voice input)");
            }

            WriteTx(new byte[] { 0x0A, 0x01, 0x00, 0x00, 0x03, 0x03 });
            _ready = true;
            _log("ATVV ready (integrated voice engine active)");
        }

        private void OnConnectionStatusChanged(BluetoothLEDevice sender, object args) {
            if (sender.ConnectionStatus == BluetoothConnectionStatus.Disconnected) {
                _log("ATVV BLE disconnected -> waiting passively for remote wake");
                CleanupGattOnly();
            } else if (sender.ConnectionStatus == BluetoothConnectionStatus.Connected) {
                _log("ATVV BLE connected -> initializing voice service");
                _forceProbe = true;
                _reconnectSignal.Set();
            }
        }

        private void OnControlValueChanged(GattCharacteristic sender, GattValueChangedEventArgs args) {
            byte[] data = ReadBuffer(args.CharacteristicValue);
            if (data.Length == 0) return;
            byte op = data[0];
            if (op == 0x0B && data.Length >= 7) {
                ushort ver = (ushort)(data[1] | (data[2] << 8));
                ushort frame = (ushort)(data[5] | (data[6] << 8));
                _log(string.Format("ATVV capabilities: ver=0x{0:X4} frame={1}", ver, frame));
            } else if (op == 0x08) {
                _log("ATVV voice button pressed -> MicOpen + " + _cfg.VoiceHold.RawText);
                _adpcm.Reset();
                _player.EnsureOpen(_log);
                lock (_voiceLock) {
                    _voiceActive = true;
                    _lastAudioUtc = DateTime.UtcNow;
                }
                _onHoldKey(true);
                WriteTx(new byte[] { 0x0C, 0x00 });
            } else if (op == 0x04 && data.Length >= 4) {
                _sessionId = data[3];
                _adpcm.Reset();
                lock (_voiceLock) {
                    if (!_voiceActive) {
                        _voiceActive = true;
                        _onHoldKey(true);
                    }
                    _lastAudioUtc = DateTime.UtcNow;
                }
                _log("ATVV audio start session=" + _sessionId);
            } else if (op == 0x0A && data.Length >= 7) {
                short pred = (short)((data[4] << 8) | data[5]);
                byte stepIdx = data[6];
                _adpcm.Synchronize(pred, stepIdx);
                lock (_voiceLock) { _lastAudioUtc = DateTime.UtcNow; }
            } else if (op == 0x00 || op == 0x0C) {
                _log("ATVV audio stop (op=0x" + op.ToString("X2") + ")");
                EndVoiceSession();
            }
        }

        private void OnAudioValueChanged(GattCharacteristic sender, GattValueChangedEventArgs args) {
            byte[] data = ReadBuffer(args.CharacteristicValue);
            if (data.Length == 0) return;
            lock (_voiceLock) { _lastAudioUtc = DateTime.UtcNow; }
            short[] pcm = _adpcm.Decode(data, _cfg.MicGain);
            _player.WritePcm(pcm);
        }

        private void EndVoiceSession() {
            bool wasActive;
            lock (_voiceLock) {
                wasActive = _voiceActive;
                _voiceActive = false;
            }
            if (wasActive) _onHoldKey(false);
        }

        private void WriteTx(byte[] payload) {
            try {
                if (_txChar == null) return;
                var writer = new DataWriter();
                writer.WriteBytes(payload);
                WaitOp(_txChar.WriteValueAsync(writer.DetachBuffer(), GattWriteOption.WriteWithResponse), 3000);
            } catch (Exception ex) {
                _log("ATVV WriteTx error: " + ex.Message);
            }
        }

        private static byte[] ReadBuffer(IBuffer buf) {
            if (buf == null || buf.Length == 0) return new byte[0];
            byte[] bytes = new byte[buf.Length];
            using (var reader = DataReader.FromBuffer(buf)) { reader.ReadBytes(bytes); }
            return bytes;
        }

        private static T WaitOp<T>(IAsyncOperation<T> op, int timeoutMs) {
            var ev = new ManualResetEventSlim(false);
            op.Completed = (info, status) => ev.Set();
            if (!ev.Wait(timeoutMs)) return default(T);
            if (op.Status == AsyncStatus.Completed) return op.GetResults();
            return default(T);
        }

        private void CleanupGattOnly() {
            _ready = false;
            EndVoiceSession();
            try { if (_controlChar != null) _controlChar.ValueChanged -= OnControlValueChanged; } catch { }
            try { if (_audioChar != null) _audioChar.ValueChanged -= OnAudioValueChanged; } catch { }
            try { if (_service != null) _service.Dispose(); } catch { }
            _controlChar = null; _audioChar = null; _txChar = null; _service = null;
        }

        private void CleanupConnection() {
            CleanupGattOnly();
            try { if (_device != null) _device.ConnectionStatusChanged -= OnConnectionStatusChanged; } catch { }
            try { if (_device != null) _device.Dispose(); } catch { }
            _device = null;
        }

        public void Dispose() {
            _disposed = true;
            _reconnectSignal.Set();
            if (_watchdogTimer != null) { _watchdogTimer.Dispose(); _watchdogTimer = null; }
            CleanupConnection();
            _player.Dispose();
        }
    }

    // --- IMA ADPCM Decoder (ATVV v1.0, high nibble first) ---
    internal sealed class ImaAdpcmDecoder {
        private static readonly int[] StepTable = {
            7, 8, 9, 10, 11, 12, 13, 14, 16, 17, 19, 21, 23, 25, 28, 31, 34, 37, 41, 45, 50, 55, 60, 66,
            73, 80, 88, 97, 107, 118, 130, 143, 157, 173, 190, 209, 230, 253, 279, 307, 337, 371, 408, 449,
            494, 544, 598, 658, 724, 796, 876, 963, 1060, 1166, 1282, 1411, 1552, 1707, 1878, 2066, 2272,
            2499, 2749, 3024, 3327, 3660, 4026, 4428, 4871, 5358, 5894, 6484, 7132, 7845, 8630, 9493,
            10442, 11487, 12635, 13899, 15289, 16818, 18500, 20350, 22385, 24623, 27086, 29794, 32767
        };
        private static readonly int[] IndexTable = { -1, -1, -1, -1, 2, 4, 6, 8 };

        private int _predictor = 0;
        private int _stepIndex = 0;
        private readonly object _lock = new object();

        public void Reset() { lock (_lock) { _predictor = 0; _stepIndex = 0; } }

        public void Synchronize(short predictor, byte stepIndex) {
            lock (_lock) {
                _predictor = predictor;
                _stepIndex = stepIndex > 88 ? 88 : stepIndex;
            }
        }

        public short[] Decode(byte[] input, float gain) {
            short[] output = new short[input.Length * 2];
            lock (_lock) {
                int outIdx = 0;
                for (int i = 0; i < input.Length; i++) {
                    byte b = input[i];
                    output[outIdx++] = ApplyGain(DecodeNibble((b >> 4) & 0x0F), gain);
                    output[outIdx++] = ApplyGain(DecodeNibble(b & 0x0F), gain);
                }
            }
            return output;
        }

        private static short ApplyGain(short sample, float gain) {
            float v = sample * gain;
            if (v > 32767f) return 32767;
            if (v < -32768f) return -32768;
            return (short)v;
        }

        private short DecodeNibble(int nibble) {
            int step = StepTable[_stepIndex];
            int diff = step >> 3;
            if ((nibble & 4) != 0) diff += step;
            if ((nibble & 2) != 0) diff += step >> 1;
            if ((nibble & 1) != 0) diff += step >> 2;
            if ((nibble & 8) != 0) _predictor -= diff; else _predictor += diff;
            if (_predictor > 32767) _predictor = 32767;
            else if (_predictor < -32768) _predictor = -32768;
            _stepIndex += IndexTable[nibble & 7];
            if (_stepIndex < 0) _stepIndex = 0;
            else if (_stepIndex > 88) _stepIndex = 88;
            return (short)_predictor;
        }
    }

    // --- WinMM WaveOut Player to VB-CABLE Input (16kHz 16-bit Mono) ---
    internal sealed class WaveOutPlayer : IDisposable {
        private const uint WHDR_DONE = 0x00000001;

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct WAVEOUTCAPSW {
            public ushort wMid, wPid;
            public uint vDriverVersion;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string szPname;
            public uint dwFormats;
            public ushort wChannels, wReserved1;
            public uint dwSupport;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct WAVEFORMATEX {
            public ushort wFormatTag, nChannels;
            public uint nSamplesPerSec, nAvgBytesPerSec;
            public ushort nBlockAlign, wBitsPerSample, cbSize;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct WAVEHDR {
            public IntPtr lpData;
            public uint dwBufferLength, dwBytesRecorded;
            public IntPtr dwUser;
            public uint dwFlags, dwLoops;
            public IntPtr lpNext, reserved;
        }

        [DllImport("winmm.dll")] private static extern uint waveOutGetNumDevs();
        [DllImport("winmm.dll", CharSet = CharSet.Unicode)] private static extern uint waveOutGetDevCapsW(UIntPtr uDeviceID, out WAVEOUTCAPSW pwoc, uint cbwoc);
        [DllImport("winmm.dll")] private static extern uint waveOutOpen(out IntPtr phwo, uint uDeviceID, ref WAVEFORMATEX pwfx, IntPtr dwCallback, IntPtr dwInstance, uint fdwOpen);
        [DllImport("winmm.dll")] private static extern uint waveOutPrepareHeader(IntPtr hwo, IntPtr pwh, uint cbwh);
        [DllImport("winmm.dll")] private static extern uint waveOutUnprepareHeader(IntPtr hwo, IntPtr pwh, uint cbwh);
        [DllImport("winmm.dll")] private static extern uint waveOutWrite(IntPtr hwo, IntPtr pwh, uint cbwh);
        [DllImport("winmm.dll")] private static extern uint waveOutReset(IntPtr hwo);
        [DllImport("winmm.dll")] private static extern uint waveOutClose(IntPtr hwo);

        private IntPtr _hwo = IntPtr.Zero;
        private readonly object _lock = new object();
        private readonly Queue<IntPtr> _inflight = new Queue<IntPtr>();

        public static int FindCableInputDeviceId() {
            uint count = waveOutGetNumDevs();
            int fallback = -1;
            for (uint i = 0; i < count; i++) {
                WAVEOUTCAPSW caps;
                if (waveOutGetDevCapsW((UIntPtr)i, out caps, (uint)Marshal.SizeOf(typeof(WAVEOUTCAPSW))) == 0) {
                    string name = caps.szPname ?? "";
                    if (name.IndexOf("CABLE Input", StringComparison.OrdinalIgnoreCase) >= 0) return (int)i;
                    if (fallback < 0 && name.IndexOf("VB-Audio", StringComparison.OrdinalIgnoreCase) >= 0) fallback = (int)i;
                }
            }
            return fallback;
        }

        public bool EnsureOpen(Action<string> log) {
            lock (_lock) {
                if (_hwo != IntPtr.Zero) return true;
                int devId = FindCableInputDeviceId();
                if (devId < 0) return false;
                var fmt = new WAVEFORMATEX {
                    wFormatTag = 1, nChannels = 1, nSamplesPerSec = 16000,
                    wBitsPerSample = 16, nBlockAlign = 2, nAvgBytesPerSec = 32000, cbSize = 0
                };
                uint res = waveOutOpen(out _hwo, (uint)devId, ref fmt, IntPtr.Zero, IntPtr.Zero, 0);
                if (res != 0) {
                    _hwo = IntPtr.Zero;
                    if (log != null) log("waveOutOpen failed: " + res);
                    return false;
                }
                if (log != null) log("WaveOut opened CABLE Input deviceId=" + devId);
                return true;
            }
        }

        public void WritePcm(short[] samples) {
            if (samples == null || samples.Length == 0) return;
            lock (_lock) {
                if (_hwo == IntPtr.Zero) return;
                ReclaimDoneBuffers();
                int byteLen = samples.Length * 2;
                int hdrSize = Marshal.SizeOf(typeof(WAVEHDR));
                IntPtr mem = Marshal.AllocHGlobal(hdrSize + byteLen);
                IntPtr dataPtr = IntPtr.Add(mem, hdrSize);
                Marshal.Copy(samples, 0, dataPtr, samples.Length);
                var hdr = new WAVEHDR { lpData = dataPtr, dwBufferLength = (uint)byteLen };
                Marshal.StructureToPtr(hdr, mem, false);
                if (waveOutPrepareHeader(_hwo, mem, (uint)hdrSize) == 0 &&
                    waveOutWrite(_hwo, mem, (uint)hdrSize) == 0) {
                    _inflight.Enqueue(mem);
                } else {
                    Marshal.FreeHGlobal(mem);
                }
            }
        }

        private void ReclaimDoneBuffers() {
            int hdrSize = Marshal.SizeOf(typeof(WAVEHDR));
            while (_inflight.Count > 0) {
                IntPtr mem = _inflight.Peek();
                var hdr = (WAVEHDR)Marshal.PtrToStructure(mem, typeof(WAVEHDR));
                if ((hdr.dwFlags & WHDR_DONE) == 0) break;
                _inflight.Dequeue();
                waveOutUnprepareHeader(_hwo, mem, (uint)hdrSize);
                Marshal.FreeHGlobal(mem);
            }
        }

        public void Dispose() {
            lock (_lock) {
                if (_hwo != IntPtr.Zero) {
                    waveOutReset(_hwo);
                    ReclaimDoneBuffers();
                    while (_inflight.Count > 0) {
                        IntPtr mem = _inflight.Dequeue();
                        waveOutUnprepareHeader(_hwo, mem, (uint)Marshal.SizeOf(typeof(WAVEHDR)));
                        Marshal.FreeHGlobal(mem);
                    }
                    waveOutClose(_hwo);
                    _hwo = IntPtr.Zero;
                }
            }
        }
    }

    internal sealed class ModeToast : Form {
        private readonly Label _label;
        private readonly System.Windows.Forms.Timer _hideTimer;

        public ModeToast() {
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            TopMost = true;
            StartPosition = FormStartPosition.Manual;
            BackColor = Color.FromArgb(30, 32, 38);
            ForeColor = Color.White;
            Opacity = 0.92;
            Padding = new Padding(14, 10, 14, 10);
            AutoSize = true;
            AutoSizeMode = AutoSizeMode.GrowAndShrink;

            _label = new Label {
                AutoSize = true,
                Font = new Font("Microsoft YaHei UI", 10.5f, FontStyle.Bold),
                ForeColor = Color.White,
                BackColor = Color.Transparent
            };
            Controls.Add(_label);

            _hideTimer = new System.Windows.Forms.Timer { Interval = 1400 };
            _hideTimer.Tick += (s, e) => { _hideTimer.Stop(); Hide(); };
        }

        protected override bool ShowWithoutActivation { get { return true; } }

        protected override CreateParams CreateParams {
            get {
                var cp = base.CreateParams;
                cp.ExStyle |= 0x08000000 | 0x00000080 | 0x00000008;
                return cp;
            }
        }

        public void ShowMessage(string text) {
            _label.Text = text;
            PerformLayout();
            var wa = Screen.PrimaryScreen.WorkingArea;
            Location = new System.Drawing.Point(wa.Right - Width - 20, wa.Bottom - Height - 20);
            Show();
            _hideTimer.Stop();
            _hideTimer.Start();
        }
    }
}
