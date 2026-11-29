namespace TopPos.Release.Deb
{
	/// <summary>
	/// Sadržaj jednog fajla u paketu: ili fajl sa diska, ili bajtovi u memoriji (kontrolni fajlovi i skripte održavanja).
	/// Čita se dva puta — za <c>md5sums</c> i za tar — pa se namerno ne drži ceo payload u memoriji (self-contained build).
	/// </summary>
	public sealed class DebContent
	{
		private readonly string? _sourcePath;
		private readonly byte[]? _bytes;

		private DebContent(string? sourcePath, byte[]? bytes, long length)
		{
			_sourcePath = sourcePath;
			_bytes = bytes;
			Length = length;
		}

		public long Length { get; }

		public static DebContent FromFile(string path) => new(path, null, new FileInfo(path).Length);

		public static DebContent FromBytes(byte[] bytes) => new(null, bytes, bytes.Length);

		public Stream Open() => _sourcePath is not null
			? File.OpenRead(_sourcePath)
			: new MemoryStream(_bytes!, writable: false);
	}

	/// <summary>
	/// Jedan fajl u paketu. <paramref name="TargetPath"/> je putanja na <b>ciljnom sistemu</b>, bez vodeće kose crte
	/// (<c>usr/lib/toppos-kiosk/paket/install.sh</c>) — vodeće <c>./</c> dodaje tar pisač.
	/// </summary>
	public sealed record DebFile(string TargetPath, DebContent Content, UnixFileMode Mode);

	/// <summary>Prava koja paket postavlja. NTFS ih ne nosi, pa se ovde zadaju eksplicitno.</summary>
	public static class DebModes
	{
		/// <summary>Izvršni fajl i skripta održavanja: <c>0755</c>.</summary>
		public const UnixFileMode Executable =
			UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
			UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
			UnixFileMode.OtherRead | UnixFileMode.OtherExecute;

		/// <summary>Običan fajl: <c>0644</c>.</summary>
		public const UnixFileMode Regular =
			UnixFileMode.UserRead | UnixFileMode.UserWrite |
			UnixFileMode.GroupRead |
			UnixFileMode.OtherRead;

		/// <summary>Direktorijum: <c>0755</c>.</summary>
		public const UnixFileMode Directory = Executable;
	}
}