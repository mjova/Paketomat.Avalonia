using System.Buffers.Binary;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace TopPos.DeviceDiscovery
{
	/// <summary>Podmreža mrežne kartice uređaja: adresa kartice i dužina prefiksa.</summary>
	public sealed record LocalSubnet(IPAddress Address, int PrefixLength)
	{
		public IPAddress Broadcast => NetworkRanges.ToAddress(NetworkRanges.ToUInt(Address) | ~NetworkRanges.Mask(PrefixLength));

		/// <summary>169.254/16 (bez DHCP-a): samo za UDP otkrivanje BU-a (npr. fabrički podešen), ne za pretragu adresa.</summary>
		public bool IsLinkLocal => Address.GetAddressBytes() is [169, 254, _, _];

		public bool Contains(IPAddress address)
			=> (NetworkRanges.ToUInt(address) & NetworkRanges.Mask(PrefixLength)) == (NetworkRanges.ToUInt(Address) & NetworkRanges.Mask(PrefixLength));

		public override string ToString() => $"{Address}/{PrefixLength}";
	}

	/// <summary>
	/// IPv4 opsezi za mrežnu detekciju kontrolera: podmreže mrežnih kartica (najviše /24 oko adrese kartice; veća podmreža bi
	/// značila hiljade adresa) i opsezi koje zada tehničar (<c>--range</c>, najviše /22 = 1024 adrese).
	/// </summary>
	public static class NetworkRanges
	{
		public const int SmallestOwnPrefix = 24;
		public const int SmallestGivenPrefix = 22;

		/// <summary>Aktivne IPv4 kartice (bez loopback-a i tunela; link-local 169.254/16 su označene, <see cref="LocalSubnet.IsLinkLocal"/>).</summary>
		public static IReadOnlyList<LocalSubnet> OwnSubnets()
		{
			var subnets = new List<LocalSubnet>();
			foreach (var adapter in NetworkInterface.GetAllNetworkInterfaces()) {
				if (adapter.OperationalStatus != OperationalStatus.Up
					|| adapter.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) {
					continue;
				}
				foreach (var unicast in adapter.GetIPProperties().UnicastAddresses) {
					var address = unicast.Address;
					if (address.AddressFamily != AddressFamily.InterNetwork || IPAddress.IsLoopback(address)) {
						continue;
					}
					subnets.Add(new LocalSubnet(address, unicast.PrefixLength));
				}
			}
			return subnets;
		}

		/// <summary>Adrese podmreže kartice bez nje same, mrežne i broadcast adrese; podmreža veća od /24 se svodi na /24 oko kartice.</summary>
		public static IEnumerable<IPAddress> Hosts(LocalSubnet subnet)
			=> Hosts(subnet.Address, Math.Max(subnet.PrefixLength, SmallestOwnPrefix)).Where(host => !host.Equals(subnet.Address));

		/// <summary>
		/// <c>192.168.0.0/24</c> ili jedna adresa (<c>192.168.0.178</c>). Neispravan zapis ili opseg veći od /22 baca
		/// <see cref="ArgumentException"/>.
		/// </summary>
		public static IReadOnlyList<IPAddress> ParseRange(string range)
		{
			string[] parts = range.Split('/');
			// IPAddress.TryParse prihvata i stare zapise (192.168.0 = 192.168.0.0): traže se sva četiri broja.
			if (parts.Length > 2 || parts[0].Split('.').Length != 4 || !IPAddress.TryParse(parts[0], out var address)
				|| address.AddressFamily != AddressFamily.InterNetwork) {
				throw new ArgumentException($"Neispravan opseg: {range} (očekivano npr. 192.168.0.0/24 ili 192.168.0.178).");
			}
			int prefix = 32;
			if (parts.Length == 2 && (!int.TryParse(parts[1], out prefix) || prefix is < SmallestGivenPrefix or > 32)) {
				throw new ArgumentException($"Neispravan opseg: {range} (prefiks {SmallestGivenPrefix}..32).");
			}
			return Hosts(address, prefix).ToList();
		}

		/// <summary>Adrese opsega; za prefiks do /30 bez mrežne i broadcast adrese.</summary>
		internal static IEnumerable<IPAddress> Hosts(IPAddress address, int prefix)
		{
			uint mask = Mask(prefix);
			uint network = ToUInt(address) & mask;
			uint broadcast = network | ~mask;
			if (prefix >= 31) {
				for (ulong host = network; host <= broadcast; host++) {
					yield return ToAddress((uint) host);
				}
				yield break;
			}
			for (uint host = network + 1; host < broadcast; host++) {
				yield return ToAddress(host);
			}
		}

		internal static uint Mask(int prefix) => prefix == 0 ? 0 : uint.MaxValue << (32 - prefix);

		internal static uint ToUInt(IPAddress address) => BinaryPrimitives.ReadUInt32BigEndian(address.GetAddressBytes());

		internal static IPAddress ToAddress(uint value)
		{
			var bytes = new byte[4];
			BinaryPrimitives.WriteUInt32BigEndian(bytes, value);
			return new IPAddress(bytes);
		}
	}
}