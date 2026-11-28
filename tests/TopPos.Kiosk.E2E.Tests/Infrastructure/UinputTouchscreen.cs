using System.Buffers.Binary;
using System.Drawing;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace TopPos.E2E.Tests.Infrastructure
{
	/// <summary>
	/// v4, Linux: virtuelni touchscreen preko <c>/dev/uinput</c> za E2E sa pravim pritiskom (Home, dug pritisak) — dodir ide
	/// putem kao sa pravog ekrana (kernel → libinput → kompozitor → XWayland → Avalonia), ne preko AT-SPI-ja. Uređaj pokriva
	/// ceo ekran (jedan izlaz); tačka je u koordinatama ekrana (X11 root, skaliranje 1). Pristup uređaju daje
	/// <c>tools/install-e2e-touch.sh</c> (jednom, sudo). Jedan uređaj po procesu testova: kompozitoru treba trenutak da ga
	/// prihvati, a gasi ga kernel kad se proces završi.
	/// </summary>
	[SupportedOSPlatform("linux")]
	internal sealed class UinputTouchscreen
	{
		public const string DevicePath = "/dev/uinput";
		/// <summary>Veličina izlaza za dodir (<c>ŠIRINAxVISINA</c>) kad se razlikuje od X11 root prozora (XWayland ga zaokružuje).</summary>
		public const string ScreenVariable = "TOPPOS_E2E_TOUCH_SCREEN";

		private const int Range = 32767;
		private const int EventSize = 24;	// struct input_event na 64-bitnom Linuxu: timeval (16) + type + code + value

		// linux/input-event-codes.h
		private const ushort EvSyn = 0, EvKey = 1, EvAbs = 3;
		private const ushort SynReport = 0;
		private const ushort BtnTouch = 0x14a;
		private const ushort AbsX = 0x00, AbsY = 0x01, AbsMtSlot = 0x2f, AbsMtPositionX = 0x35, AbsMtPositionY = 0x36, AbsMtTrackingId = 0x39;
		private const int InputPropDirect = 0x01;
		private const ushort BusVirtual = 0x06;

		// linux/uinput.h: _IOW('U', nr, size) = 1 << 30 | size << 16 | 'U' << 8 | nr
		private const ulong UiSetEvBit = 0x40045564, UiSetKeyBit = 0x40045565, UiSetAbsBit = 0x40045567, UiSetPropBit = 0x4004556e;
		private const ulong UiDevSetup = 0x405c5503, UiAbsSetup = 0x401c5504, UiDevCreate = 0x5501;
		// fcntl.h (x86_64 i arm64): O_CLOEXEC — kiosk i simulatori (Process.Start) ne nasleđuju deskriptor uređaja
		private const int OWronly = 0x1, ONonblock = 0x800, OCloexec = 0x80000;
		private const int OpenFlags = OWronly | ONonblock | OCloexec;

		private static readonly Lazy<UinputTouchscreen> __shared = new(() => new UinputTouchscreen(), LazyThreadSafetyMode.ExecutionAndPublication);
		private static readonly SemaphoreSlim __gate = new(1, 1);	// jedan dodir u isto vreme

		private readonly int _fd;
		private readonly Size _screen;
		private int _trackingId;

		/// <summary>Zašto pravi dodir nije dostupan (null = dostupan): bez pristupa uređaju ili bez X11 ekrana.</summary>
		public static string? UnavailableReason {
			get {
				if (!OperatingSystem.IsLinux()) {
					return "virtuelni touchscreen postoji samo na Linuxu";
				}
				if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY")) && Environment.GetEnvironmentVariable(ScreenVariable) == null) {
					return "nema DISPLAY (XWayland) ni " + ScreenVariable + " za veličinu ekrana";
				}
				int fd = open(DevicePath, OpenFlags);
				if (fd < 0) {
					return $"{DevicePath} nije dostupan za upis (errno {Marshal.GetLastPInvokeError()}) — jednom na VM-u: sudo tools/install-e2e-touch.sh";
				}
				close(fd);
				return null;
			}
		}

		/// <summary>
		/// Uređaj procesa testova; prvi poziv ga pravi i čeka da ga kompozitor prihvati (~1,5 s). Treba ga uzeti pre vremenski
		/// osetljivog koraka (<see cref="AtSpiKioskUi.GetClickablePointAsync"/> to radi).
		/// </summary>
		public static UinputTouchscreen Shared => __shared.Value;

		private UinputTouchscreen()
		{
			_screen = ScreenSize();
			_fd = open(DevicePath, OpenFlags);
			if (_fd < 0) {
				throw new E2EException($"{DevicePath}: open nije uspeo (errno {Marshal.GetLastPInvokeError()}).");
			}
			try {
				CreateDevice();
			}
			catch {
				close(_fd);
				throw;
			}
			// Kompozitor (libinput) prihvata nov uređaj asinhrono; prvi dodir pre toga bi se izgubio.
			Thread.Sleep(TimeSpan.FromSeconds(1.5));
		}

		private void CreateDevice()
		{
			Ioctl(UiSetEvBit, EvKey);
			Ioctl(UiSetEvBit, EvAbs);
			Ioctl(UiSetKeyBit, BtnTouch);
			Ioctl(UiSetPropBit, InputPropDirect);
			foreach (var (code, maximum) in new[] { (AbsX, Range), (AbsY, Range), (AbsMtPositionX, Range), (AbsMtPositionY, Range),
													(AbsMtSlot, 9), (AbsMtTrackingId, ushort.MaxValue) }) {
				Ioctl(UiSetAbsBit, code);
				SetupAxis(code, maximum);
			}
			// struct uinput_setup: input_id (bustype, vendor, product, version) + name[80] + ff_effects_max
			var setup = new byte[92];
			BinaryPrimitives.WriteUInt16LittleEndian(setup, BusVirtual);
			BinaryPrimitives.WriteUInt16LittleEndian(setup.AsSpan(2), 0x1209);	// pid.codes, testni opseg
			BinaryPrimitives.WriteUInt16LittleEndian(setup.AsSpan(4), 0x0001);
			"TopPos E2E touchscreen"u8.CopyTo(setup.AsSpan(8));
			IoctlBuffer(UiDevSetup, setup);
			Ioctl(UiDevCreate, 0);
		}

		/// <summary>
		/// Dodir na tački ekrana, držan <paramref name="hold"/> (iznad LongPressThreshold je dug pritisak). Podržan je jedan izlaz
		/// sa početkom u (0, 0) — kompozitor preslikava uređaj na ceo izlaz; tačka van njega je greška, ne dodir na ivici.
		/// </summary>
		public async Task TapAsync(Point screenPoint, TimeSpan hold)
		{
			if (screenPoint.X < 0 || screenPoint.Y < 0 || screenPoint.X >= _screen.Width || screenPoint.Y >= _screen.Height) {
				throw new E2EException($"Tačka dodira ({screenPoint.X}, {screenPoint.Y}) je van ekrana {_screen.Width}x{_screen.Height} (jedan izlaz od (0, 0); {ScreenVariable}).");
			}
			int x = Scale(screenPoint.X, _screen.Width), y = Scale(screenPoint.Y, _screen.Height);
			await __gate.WaitAsync().ConfigureAwait(false);
			try {
				int id = Interlocked.Increment(ref _trackingId) & 0xffff;
				Write([(EvAbs, AbsMtSlot, 0), (EvAbs, AbsMtTrackingId, id), (EvAbs, AbsMtPositionX, x), (EvAbs, AbsMtPositionY, y),
					   (EvKey, BtnTouch, 1), (EvAbs, AbsX, x), (EvAbs, AbsY, y), (EvSyn, SynReport, 0)]);
				await Task.Delay(hold).ConfigureAwait(false);
				Write([(EvAbs, AbsMtSlot, 0), (EvAbs, AbsMtTrackingId, -1), (EvKey, BtnTouch, 0), (EvSyn, SynReport, 0)]);
			}
			finally {
				__gate.Release();
			}
		}

		public override string ToString() => $"virtuelni touchscreen {_screen.Width}x{_screen.Height}";

		private static int Scale(int pixel, int size)
			=> (int)Math.Clamp(Math.Round((pixel + 0.5) * (Range + 1) / size), 0, Range);

		/// <summary>Veličina ekrana: <see cref="ScreenVariable"/>, inače X11 root prozor (XWayland: logičke koordinate izlaza).</summary>
		private static Size ScreenSize()
		{
			if (Environment.GetEnvironmentVariable(ScreenVariable) is { Length: > 0 } value) {
				var parts = value.Split(['x', 'X', '*'], StringSplitOptions.TrimEntries);
				return parts is [var w, var h] && int.TryParse(w, CultureInfo.InvariantCulture, out var width) && int.TryParse(h, CultureInfo.InvariantCulture, out var height)
						&& width > 0 && height > 0
					? new Size(width, height)
					: throw new E2EException($"{ScreenVariable}=\"{value}\": očekuje se ŠIRINAxVISINA.");
			}
			var display = XOpenDisplay(IntPtr.Zero);
			if (display == IntPtr.Zero) {
				throw new E2EException($"X11 ekran ({Environment.GetEnvironmentVariable("DISPLAY")}) nije dostupan za veličinu ekrana; zadati {ScreenVariable}.");
			}
			try {
				int screen = XDefaultScreen(display);
				return new Size(XDisplayWidth(display, screen), XDisplayHeight(display, screen));
			}
			finally {
				XCloseDisplay(display);
			}
		}

		private void SetupAxis(ushort code, int maximum)
		{
			// struct uinput_abs_setup: code (u16, poravnanje 4) + input_absinfo (value, minimum, maximum, fuzz, flat, resolution)
			var setup = new byte[28];
			BinaryPrimitives.WriteUInt16LittleEndian(setup, code);
			BinaryPrimitives.WriteInt32LittleEndian(setup.AsSpan(12), maximum);
			IoctlBuffer(UiAbsSetup, setup);
		}

		private void Write(ReadOnlySpan<(ushort Type, ushort Code, int Value)> events)
		{
			var buffer = new byte[events.Length * EventSize];
			for (int i = 0; i < events.Length; i++) {
				var e = buffer.AsSpan(i * EventSize, EventSize);
				BinaryPrimitives.WriteUInt16LittleEndian(e[16..], events[i].Type);
				BinaryPrimitives.WriteUInt16LittleEndian(e[18..], events[i].Code);
				BinaryPrimitives.WriteInt32LittleEndian(e[20..], events[i].Value);
			}
			if (write(_fd, buffer, buffer.Length) != buffer.Length) {
				throw new E2EException($"{DevicePath}: upis događaja dodira nije uspeo (errno {Marshal.GetLastPInvokeError()}).");
			}
		}

		private void Ioctl(ulong request, int value)
		{
			if (ioctl(_fd, request, value) < 0) {
				throw new E2EException($"{DevicePath}: ioctl 0x{request:x} nije uspeo (errno {Marshal.GetLastPInvokeError()}).");
			}
		}

		private void IoctlBuffer(ulong request, byte[] buffer)
		{
			if (ioctl(_fd, request, buffer) < 0) {
				throw new E2EException($"{DevicePath}: ioctl 0x{request:x} nije uspeo (errno {Marshal.GetLastPInvokeError()}).");
			}
		}

		[DllImport("libc", SetLastError = true)]
		private static extern int open([MarshalAs(UnmanagedType.LPStr)] string path, int flags);

		[DllImport("libc", SetLastError = true)]
		private static extern int close(int fd);

		[DllImport("libc", SetLastError = true)]
		private static extern nint write(int fd, byte[] buffer, nint count);

		[DllImport("libc", SetLastError = true)]
		private static extern int ioctl(int fd, ulong request, int value);

		/// <summary>Struktura kao bajtovi (niz se prosleđuje kao pokazivač, prikovan za vreme poziva).</summary>
		[DllImport("libc", SetLastError = true)]
		private static extern int ioctl(int fd, ulong request, byte[] argument);

		[DllImport("libX11.so.6")]
		private static extern IntPtr XOpenDisplay(IntPtr name);

		[DllImport("libX11.so.6")]
		private static extern int XDefaultScreen(IntPtr display);

		[DllImport("libX11.so.6")]
		private static extern int XDisplayWidth(IntPtr display, int screen);

		[DllImport("libX11.so.6")]
		private static extern int XDisplayHeight(IntPtr display, int screen);

		[DllImport("libX11.so.6")]
		private static extern int XCloseDisplay(IntPtr display);
	}
}