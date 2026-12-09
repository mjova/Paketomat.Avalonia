using System.Text.RegularExpressions;

namespace TopPos.Release
{
	/// <summary>
	/// Oznaka izdanja: ime foldera izdanja na Linux uređaju, red u spisku snimaka Agenta i verzija paketomata na serveru
	/// (install.sh i publish.sh proveravaju isto; doc/info/deploy-linux.md).
	/// </summary>
	public static partial class ReleaseLabel
	{
		/// <summary>Server prima najviše 32 znaka (ServiceAgent InventoryRules.MaxLockerVersionLength).</summary>
		public const int MaxLength = 32;

		[GeneratedRegex("^[A-Za-z0-9._-]+$")]
		private static partial Regex Allowed();

		public static bool IsValid(string label) => label.Length <= MaxLength && Allowed().IsMatch(label) && label is not "." and not "..";

		[GeneratedRegex("^[0-9][A-Za-z0-9.+~-]*$")]
		private static partial Regex DebianAllowed();

		/// <summary>
		/// Oznaka je i <c>Version</c> u <c>.deb</c>-u (deb-version): počinje cifrom, bez <c>_</c>; posle poslednje crtice je
		/// revizija, koja ne sme biti prazna. 4.0.3 i 4.0.0-proba jesu, dev-… i 4.0.0- nisu.
		/// </summary>
		public static bool IsDebianVersion(string label) => DebianAllowed().IsMatch(label) && !label.EndsWith('-');
	}
}