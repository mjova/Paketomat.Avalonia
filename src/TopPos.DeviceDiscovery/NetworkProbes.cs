using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Microsoft.Extensions.Logging;
using TopPos.LockController;
using TopPos.LockController.NCU16L;
using TopPos.LockController.NCU24L;

namespace TopPos.DeviceDiscovery
{
	/// <summary>BU (ZLG ZNE) modul koji se javio na ZNetCom UDP upit: njegova IP adresa (može biti van podmreže) i MAC.</summary>
	public sealed record BuModule(IPAddress Address, string Mac);

	public enum ControllerIdentity
	{
		NCU24L,
		NCU16L,
		/// <summary>Veza na radni port je otvorena, ali nijedan upit stanja nije dobio ispravan odgovor.</summary>
		NoAnswer,
		/// <summary>Radni port odbija vezu (kiosk ili drugi klijent drži jedinu vezu BU-a, ili BU posle prekida ne prima veze).</summary>
		Refused,
		/// <summary>Bez odgovora na povezivanje u roku.</summary>
		Unreachable,
		/// <summary>Na radnom portu stižu podaci bez prestanka (nema tišine posle upita NCU24L); NCU16L upit se ne šalje.</summary>
		Chatter,
	}

	/// <summary>Mrežne probe (zamenljive u testovima).</summary>
	public interface INetworkProbes
	{
		Task<IReadOnlyList<BuModule>> DiscoverBuModulesAsync(IReadOnlyList<LocalSubnet> subnets, CancellationToken cancellationToken);

		Task<IReadOnlyList<IPAddress>> FindZlgWebInterfacesAsync(IReadOnlyList<IPAddress> hosts, CancellationToken cancellationToken);

		Task<IReadOnlyList<IPAddress>> FindOpenPortAsync(IReadOnlyList<IPAddress> hosts, int port, CancellationToken cancellationToken);

		Task<ControllerIdentity> IdentifyControllerAsync(IPAddress host, int port, CancellationToken cancellationToken);
	}

	/// <summary>
	/// Mrežna detekcija NCU16L/NCU24L iza BU (ZLG) modula, od najnežnijeg: ZNetCom UDP upit (port 8800; BU javlja IP i MAC,
	/// i kad je van podmreže), web interfejs BU-a (port 80, zaglavlje <c>Server: … Zlgmcu …</c>; NCU.Tools BU.Inspect, teren
	/// 16.10.2026), pa tek onda radni port. Ni UDP ni HTTP ne zauzimaju jedinu TCP vezu BU-a. Na radnom portu jedna veza po
	/// adresi: upit stanja NCU24L, pa NCU16L (samo čitanje; bajtovi kao kod klijenata kiosk-a), zatvaranje tek kad linija utihne
	/// (prekid usred odgovora zaključa BU na minute; lessons, incident 16.10.2026).
	/// </summary>
	public sealed class NetworkProbes(ILogger? logger, int httpPort = 80, TimeSpan? maxQuietWait = null, TimeSpan? maxQuietWaitBeforeClose = null)
		: INetworkProbes
	{
		public const int ZNetComDiscoveryPort = 8800;

		/// <summary>ZNetCom upit otkrivanja (Wireshark, NCU.Tools <c>BUModuleUdpDiscovery</c>).</summary>
		public static readonly byte[] ZNetComDiscoveryRequest = [0xA1, 0x15, 0x02, 0x00, 0x00, 0xFF];

		/// <summary>Stanje NCU24L na adresi 0 (modul 1): STX ADDR LOCKNUM CMD(80) ASK DATALEN ETX SUM.</summary>
		public static readonly byte[] Ncu24LStateRequest = [0x02, 0x00, 0x00, 0x80, 0x00, 0x00, 0x03, 0x85];

		/// <summary>Stanje NCU16L na adresi 0 (modul 1): STX ADDR CMD(30) ETX SUM.</summary>
		public static readonly byte[] Ncu16LStateRequest = [0x02, 0x00, 0x30, 0x03, 0x35];

		private const int __parallelism = 64;
		private const int __connectAttempts = 4;
		private static readonly TimeSpan __udpWait = TimeSpan.FromSeconds(2);
		private static readonly TimeSpan __connectTimeout = TimeSpan.FromMilliseconds(700);
		private static readonly TimeSpan __httpReadTimeout = TimeSpan.FromMilliseconds(1500);
		private static readonly TimeSpan __workPortConnectTimeout = TimeSpan.FromSeconds(3);
		private static readonly TimeSpan __responseTimeout = TimeSpan.FromMilliseconds(1500);
		private static readonly TimeSpan __quietPeriod = TimeSpan.FromMilliseconds(300);
		/// <summary>Najduže čekanje tišine između dva upita (testovi ga skraćuju).</summary>
		private readonly TimeSpan _maxQuietWait = maxQuietWait ?? TimeSpan.FromSeconds(5);

		/// <summary>Pre zatvaranja veze: duže, da veza ne bude prekinuta usred odgovora (BU se tada zaključa na minute).</summary>
		private readonly TimeSpan _maxQuietWaitBeforeClose = maxQuietWaitBeforeClose ?? TimeSpan.FromSeconds(15);

		public async Task<IReadOnlyList<BuModule>> DiscoverBuModulesAsync(IReadOnlyList<LocalSubnet> subnets, CancellationToken cancellationToken)
		{
			var replies = await Task.WhenAll(subnets.Select(subnet => DiscoverOnSubnetAsync(subnet, cancellationToken)));
			return replies.SelectMany(r => r).DistinctBy(m => (m.Address, m.Mac)).ToList();
		}

		private async Task<IReadOnlyList<BuModule>> DiscoverOnSubnetAsync(LocalSubnet subnet, CancellationToken cancellationToken)
		{
			var modules = new List<BuModule>();
			try {
				using var udp = new UdpClient(new IPEndPoint(subnet.Address, 0)) { EnableBroadcast = true };
				await udp.SendAsync(ZNetComDiscoveryRequest, new IPEndPoint(subnet.Broadcast, ZNetComDiscoveryPort), cancellationToken);
				await udp.SendAsync(ZNetComDiscoveryRequest, new IPEndPoint(IPAddress.Broadcast, ZNetComDiscoveryPort), cancellationToken);
				using var wait = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
				wait.CancelAfter(__udpWait);
				while (true) {
					UdpReceiveResult reply;
					try {
						reply = await udp.ReceiveAsync(wait.Token);
					}
					catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) {
						break;
					}
					var module = ParseZNetComReply(reply.Buffer);
					logger?.LogInformation($"UDP {ZNetComDiscoveryPort} preko {subnet}: odgovor od {reply.RemoteEndPoint.Address} ({reply.Buffer.Length} B) — {(module != null ? $"BU {module.Address}, MAC {module.Mac}" : "nije ZNetCom")}");
					if (module != null) {
						modules.Add(module);
					}
				}
			}
			catch (SocketException ex) {
				logger?.LogWarning($"UDP {ZNetComDiscoveryPort} preko {subnet}: {ex.Message}");
			}
			return modules;
		}

		/// <summary>
		/// ZNetCom odgovor (NCU.Tools, Wireshark): 0–3 zaglavlje, 4–9 MAC, 10–11 kod uspeha <c>A1 FD</c>, 17–20 IP adresa,
		/// 21–22 port za podešavanje (nije radni port). <c>null</c> za sve drugo.
		/// </summary>
		internal static BuModule? ParseZNetComReply(byte[] reply)
		{
			if (reply.Length < 25 || reply[10] != 0xA1 || reply[11] != 0xFD) {
				return null;
			}
			byte[] ip = reply[17..21];
			byte[] mac = reply[4..10];
			// Adresa 0.0.0.0, broadcast ili multicast i MAC od samih 00/FF nisu adresa modula.
			if (ip.All(b => b == 0) || ip.All(b => b == 0xFF) || ip[0] >= 224 || mac.All(b => b == 0) || mac.All(b => b == 0xFF)) {
				return null;
			}
			return new BuModule(new IPAddress(ip), string.Join(":", mac.Select(b => b.ToString("X2"))));
		}

		public async Task<IReadOnlyList<IPAddress>> FindZlgWebInterfacesAsync(IReadOnlyList<IPAddress> hosts, CancellationToken cancellationToken)
		{
			var found = new List<IPAddress>();
			await Parallel.ForEachAsync(hosts, new ParallelOptions { MaxDegreeOfParallelism = __parallelism, CancellationToken = cancellationToken },
				async (host, ct) => {
					string? server = await ReadHttpServerHeaderAsync(host, ct);
					if (server != null && server.Contains("Zlgmcu", StringComparison.OrdinalIgnoreCase)) {
						logger?.LogInformation($"HTTP {host}:{httpPort}: {server}");
						lock (found) {
							found.Add(host);
						}
					}
				});
			return found.OrderBy(NetworkRanges.ToUInt).ToList();
		}

		/// <summary>Zaglavlje <c>Server</c> odgovora na <c>GET /</c>, ili <c>null</c> (nema web servera, istek, drugi odgovor).</summary>
		private async Task<string?> ReadHttpServerHeaderAsync(IPAddress host, CancellationToken cancellationToken)
		{
			try {
				using var client = new TcpClient();
				using (var connect = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken)) {
					connect.CancelAfter(__connectTimeout);
					await client.ConnectAsync(host, httpPort, connect.Token);
				}
				var stream = client.GetStream();
				byte[] request = Encoding.ASCII.GetBytes($"GET / HTTP/1.0\r\nHost: {host}\r\nConnection: close\r\n\r\n");
				using var read = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
				read.CancelAfter(__httpReadTimeout);
				await stream.WriteAsync(request, read.Token);
				var headers = new StringBuilder();
				var buffer = new byte[1024];
				while (headers.Length < 4096 && !headers.ToString().Contains("\r\n\r\n", StringComparison.Ordinal)) {
					int count = await stream.ReadAsync(buffer, read.Token);
					if (count == 0) {
						break;
					}
					headers.Append(Encoding.Latin1.GetString(buffer, 0, count));
				}
				return headers.ToString().Split("\r\n").FirstOrDefault(line => line.StartsWith("Server:", StringComparison.OrdinalIgnoreCase))?[7..].Trim();
			}
			catch (Exception ex) when (ex is SocketException or IOException or OperationCanceledException) {
				cancellationToken.ThrowIfCancellationRequested();
				return null;
			}
		}

		/// <summary>Rezerva kad BU nije nađen ni UDP-om ni preko web interfejsa: adrese čiji radni port prima vezu (veza se odmah zatvara, bez podataka).</summary>
		public async Task<IReadOnlyList<IPAddress>> FindOpenPortAsync(IReadOnlyList<IPAddress> hosts, int port, CancellationToken cancellationToken)
		{
			var open = new List<IPAddress>();
			await Parallel.ForEachAsync(hosts, new ParallelOptions { MaxDegreeOfParallelism = __parallelism, CancellationToken = cancellationToken },
				async (host, ct) => {
					try {
						using var client = new TcpClient();
						using var connect = CancellationTokenSource.CreateLinkedTokenSource(ct);
						connect.CancelAfter(__connectTimeout);
						await client.ConnectAsync(host, port, connect.Token);
						lock (open) {
							open.Add(host);
						}
					}
					catch (Exception ex) when (ex is SocketException or OperationCanceledException) {
						ct.ThrowIfCancellationRequested();
					}
				});
			return open.OrderBy(NetworkRanges.ToUInt).ToList();
		}

		/// <summary>
		/// <paramref name="cancellationToken"/> važi samo do uspostavljene veze: razmena koja je počela se završava (i čeka tišinu)
		/// i kad je detekcija prekinuta, jer bi prekid usred odgovora zaključao BU.
		/// </summary>
		public async Task<ControllerIdentity> IdentifyControllerAsync(IPAddress host, int port, CancellationToken cancellationToken)
		{
			TcpClient? connected = null;
			// BU posle zatvorene veze (npr. rezervna provera porta) prima novu tek posle pauze (teren ~1,5–2 s): do 4 pokušaja na
			// 1 s, svaki sa novim soketom (posle neuspelog povezivanja soket se ne koristi ponovo).
			for (int attempt = 1; connected == null; attempt++) {
				var client = new TcpClient();
				try {
					using var connect = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
					connect.CancelAfter(__workPortConnectTimeout);
					await client.ConnectAsync(host, port, connect.Token);
					connected = client;
				}
				catch (SocketException ex) when (ex.SocketErrorCode == SocketError.ConnectionRefused) {
					client.Dispose();
					if (attempt == __connectAttempts) {
						return ControllerIdentity.Refused;
					}
					await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken);
				}
				catch (Exception ex) when (ex is SocketException or OperationCanceledException) {
					client.Dispose();
					cancellationToken.ThrowIfCancellationRequested();
					return ControllerIdentity.Unreachable;
				}
			}

			using var _ = connected;
			var stream = connected.GetStream();
			try {
				if (await QueryAsync(stream, Ncu24LStateRequest, new NCU24LFrameBuffer(), IsNcu24LStateResponse)) {
					return ControllerIdentity.NCU24L;
				}
				// Zakasneli bajtovi (npr. NCU16L koji je odgovorio na tuđ okvir) ne smeju da se pročitaju kao odgovor; bez tišine
				// se drugi upit ne šalje.
				if (!await WaitForQuietAsync(stream, _maxQuietWait)) {
					return ControllerIdentity.Chatter;
				}
				if (await QueryAsync(stream, Ncu16LStateRequest, new NCU16LFrameBuffer(), IsNcu16LStateResponse)) {
					return ControllerIdentity.NCU16L;
				}
				return ControllerIdentity.NoAnswer;
			}
			catch (IOException ex) {
				logger?.LogWarning($"{host}:{port}: veza prekinuta ({ex.Message})");
				return ControllerIdentity.NoAnswer;
			}
			finally {
				try {
					if (!await WaitForQuietAsync(stream, _maxQuietWaitBeforeClose)) {
						logger?.LogWarning($"{host}:{port}: ni posle {_maxQuietWaitBeforeClose.TotalSeconds:0} s nema tišine; veza se zatvara.");
					}
				}
				catch (IOException) {
				}
			}
		}

		/// <summary>
		/// NCU24L ponavlja ADDR, LOCKNUM i CMD, ASK je uspeh (10) ili podrazumevani (00, kao kod kiosk-a), a podaci nose bar 3 bajta
		/// stanja brava; SUM proverava bafer. Bez uslova za podatke bi i odjek samog upita (DATALEN 0) prošao kao odgovor.
		/// </summary>
		internal static bool IsNcu24LStateResponse(byte[] frame)
			=> frame.Length >= NCU24LProtocol.MIN_PACKET_LENGTH + 3 && frame[5] >= 3
				&& frame[1] == 0x00 && frame[2] == 0x00 && frame[3] == (byte) NCU24LCommand.GetState
				&& frame[4] is (byte) NCU24LResponseCode.Default or (byte) NCU24LResponseCode.Success;

		/// <summary>NCU16L na stanje (30) odgovara sa 35 i svojom adresom; SUM proverava bafer.</summary>
		internal static bool IsNcu16LStateResponse(byte[] frame)
			=> frame.Length == 9 && frame[1] == 0x00 && frame[2] == (byte) NCU16LResponse.ReturnSingleData;

		private static async Task<bool> QueryAsync(NetworkStream stream, byte[] request, NcuFrameBuffer frames, Func<byte[], bool> isResponse)
		{
			await stream.WriteAsync(request);
			var buffer = new byte[256];
			var elapsed = Stopwatch.StartNew();
			while (elapsed.Elapsed < __responseTimeout) {
				using var read = new CancellationTokenSource(__responseTimeout - elapsed.Elapsed);
				int count;
				try {
					count = await stream.ReadAsync(buffer, read.Token);
				}
				catch (OperationCanceledException) {
					break;
				}
				if (count == 0) {
					return false;	// druga strana je zatvorila vezu
				}
				frames.Append(buffer, count);
				byte[]? frame;
				while ((frame = frames.TakeNextFrame()) != null) {
					if (isResponse(frame)) {
						return true;
					}
				}
			}
			return false;
		}

		/// <summary>
		/// Čeka da na vezi nema bajtova <c>__quietPeriod</c>; sve pročitano se odbacuje. <c>true</c> = tišina ili druga strana
		/// je zatvorila vezu, <c>false</c> = podaci su stizali ceo <paramref name="maxWait"/>.
		/// </summary>
		private static async Task<bool> WaitForQuietAsync(NetworkStream stream, TimeSpan maxWait)
		{
			var buffer = new byte[256];
			var total = Stopwatch.StartNew();
			while (total.Elapsed < maxWait) {
				using var quiet = new CancellationTokenSource(__quietPeriod);
				try {
					if (await stream.ReadAsync(buffer, quiet.Token) == 0) {
						return true;
					}
				}
				catch (OperationCanceledException) {
					return true;
				}
			}
			return false;
		}
	}
}