using Flatsoft.Common.UI;
using Microsoft.Extensions.Logging;
using TopPos.Platform.Linux;
using TopPos.Platform.Windows;

namespace TopPos.Platform
{
	/// <summary>Implementacije platformskog sloja za tekući OS. Jedino mesto koje proverava platformu.</summary>
	public static class PlatformServices
	{
		public static IProcessInfo ProcessInfo { get; } = CreateProcessInfo();

		public static IAppPaths AppPaths { get; } = CreateAppPaths();

		public static ISingleInstanceGuard SingleInstanceGuard { get; } = CreateSingleInstanceGuard();

		/// <summary>
		/// Zvuk (<see cref="VlcAudioPlayer"/>); ako LibVLC nije dostupan, kiosk radi bez zvuka, a greška ide u log.
		/// <paramref name="basePath"/> je folder prema kom se razrešavaju relativna imena fajlova.
		/// </summary>
		public static IAudioPlayer CreateAudioPlayer(string basePath, ILogger? logger)
		{
			try {
				if (OperatingSystem.IsLinux()) {
					LinuxLibVlc.RegisterResolver();     // libvlc.so.5 iz paketa libvlc5 (bez libvlc-dev)
				}
				return new VlcAudioPlayer(basePath, logger);
			}
			catch (Exception ex) {
				logger?.LogError(ex, "Zvuk: LibVLC nije dostupan; kiosk radi bez zvuka.");
				return new SilentAudioPlayer();
			}
		}

		/// <summary>
		/// Kanal ka Agentu kad ga config ne uključuje ni ne isključuje (<c>AgentCommunication.Enabled</c> nema): na Linuxu
		/// uključen — Linux Agent radi samo preko kanala (ServiceAgent 19.12.2026); na Windows-u isključen, kao u v2.
		/// </summary>
		public static bool AgentChannelEnabledByDefault => OperatingSystem.IsLinux();

		/// <summary>Adresa kanala koju ova platforma nudi Agentu u izjavi: <c>PipeName</c> (Windows) ili <c>SocketPath</c> (Linux).</summary>
		public static AgentChannelAddress SelectAgentChannelAddress(string pipeName, string socketPath)
		{
			if (OperatingSystem.IsWindows()) {
				return new AgentChannelAddress(pipeName, null);
			}
			if (OperatingSystem.IsLinux()) {
				return new AgentChannelAddress(null, socketPath);
			}
			throw Unsupported();
		}

		/// <summary>Transport kanala ka Agentu: named pipe (Windows) ili Unix socket (Linux).</summary>
		public static IAgentChannelTransport CreateAgentChannelTransport(AgentChannelTransportOptions options, ILogger? logger)
		{
			if (OperatingSystem.IsWindows()) {
				return new WindowsAgentPipeTransport(options, logger);
			}
			if (OperatingSystem.IsLinux()) {
				return new LinuxAgentSocketTransport(options, logger);
			}
			throw Unsupported();
		}

		/// <summary>Serijski portovi uređaja za detekciju (<c>--detect</c>); prazno kad ih nema.</summary>
		public static IReadOnlyList<SerialPortInfo> ListSerialPorts()
		{
			if (OperatingSystem.IsWindows()) {
				return WindowsSerialPorts.List();
			}
			if (OperatingSystem.IsLinux()) {
				return new LinuxSerialPorts().List();
			}
			throw Unsupported();
		}

		/// <summary>
		/// Novi sadržaj postojećeg fajla bez trenutka u kome je prazan ili polovičan; vlasnik, grupa i prava ostaju (Linux),
		/// simbolička veza se odbija (<see cref="IOException"/>).
		/// </summary>
		public static void ReplaceFileAtomically(string path, byte[] content)
		{
			if (OperatingSystem.IsLinux()) {
				LinuxAtomicFile.Replace(path, content);
				return;
			}
			if (OperatingSystem.IsWindows()) {
				WindowsAtomicFile.Replace(path, content);
				return;
			}
			throw Unsupported();
		}

		/// <summary>
		/// Režim bez UI-a piše u konzolu iz koje je pokrenut: na Windows-u se <c>WinExe</c> kači na nju (pre prvog pristupa
		/// <see cref="Console"/>-u); na Linuxu konzola već postoji.
		/// </summary>
		public static void AttachToParentConsole()
		{
			if (OperatingSystem.IsWindows()) {
				WindowsConsole.AttachToParent();
			}
		}

		private static IProcessInfo CreateProcessInfo()
		{
			if (OperatingSystem.IsWindows()) {
				return new WindowsProcessInfo();
			}
			if (OperatingSystem.IsLinux()) {
				return new LinuxProcessInfo();
			}
			throw Unsupported();
		}

		private static IAppPaths CreateAppPaths()
		{
			if (OperatingSystem.IsWindows()) {
				return new WindowsAppPaths();
			}
			if (OperatingSystem.IsLinux()) {
				return new LinuxAppPaths();
			}
			throw Unsupported();
		}

		private static ISingleInstanceGuard CreateSingleInstanceGuard()
		{
			if (OperatingSystem.IsWindows()) {
				return new WindowsSingleInstanceGuard();
			}
			if (OperatingSystem.IsLinux()) {
				return new LinuxSingleInstanceGuard();
			}
			throw Unsupported();
		}

		private static PlatformNotSupportedException Unsupported() => new("Kiosk radi na Windows-u i Linuxu.");

		private sealed class SilentAudioPlayer : IAudioPlayer
		{
			public void Play(string audioFileName) { }
			public void Reset() { }
		}
	}
}