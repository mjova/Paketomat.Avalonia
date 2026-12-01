using System.Net;

namespace TopPos.DeviceDiscovery
{
	/// <summary>Šta mrežna detekcija pretražuje: podmreže mrežnih kartica (UDP otkrivanje i adrese), opsezi tehničara i radni port BU-a.</summary>
	public sealed record NetworkScan(IReadOnlyList<LocalSubnet> OwnSubnets, IReadOnlyList<IPAddress> GivenHosts, int TcpPort)
	{
		/// <summary>Kartice za UDP otkrivanje BU-a: sve, i link-local.</summary>
		public IReadOnlyList<LocalSubnet> UdpSubnets => OwnSubnets;

		/// <summary>Kartice čije se adrese pretražuju (web interfejs, radni port): bez link-local.</summary>
		public IReadOnlyList<LocalSubnet> ScannedSubnets => OwnSubnets.Where(subnet => !subnet.IsLinkLocal).ToList();

		/// <summary>Adrese za web interfejs i rezervnu proveru radnog porta: podmreže kartica (bez njih samih) i zadati opsezi.</summary>
		public IReadOnlyList<IPAddress> Hosts()
		{
			var own = OwnSubnets.Select(subnet => NetworkRanges.ToUInt(subnet.Address)).ToHashSet();
			return ScannedSubnets.SelectMany(NetworkRanges.Hosts)
							 .Concat(GivenHosts)
							 .DistinctBy(NetworkRanges.ToUInt)
							 .Where(host => !own.Contains(NetworkRanges.ToUInt(host)))
							 .ToList();
		}

		public string Describe()
		{
			var parts = ScannedSubnets.Select(subnet => subnet.ToString()).ToList();
			if (GivenHosts.Count > 0) {
				parts.Add($"zadato {GivenHosts.Count}");
			}
			return parts.Count == 0 ? "bez mrežnih kartica" : string.Join(", ", parts);
		}
	}
}